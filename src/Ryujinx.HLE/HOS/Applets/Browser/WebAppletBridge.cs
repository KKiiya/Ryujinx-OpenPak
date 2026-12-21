using Ryujinx.Common.Logging;
using Ryujinx.Common.Memory;
using Ryujinx.HLE.FileSystem;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.HLE.HOS.Applets.Browser
{
    /// <summary>
    /// Result returned by an OpenPak browser-applet page through its localhost callback.
    /// </summary>
    internal sealed class WebAppletPageResult
    {
        public string Result { get; init; } = "cancel";
        public string Service { get; init; } = string.Empty;
        public string Id { get; init; } = string.Empty;
        public string CallbackUrl { get; init; } = "https://localhost/share/result=cancel";
    }

    /// <summary>
    /// Small loopback HTTP server that hosts an OpenPak web-applet page in the host browser.
    /// The page keeps its normal same-origin API calls, which are forwarded to the OpenPak
    /// console server, while a small script shim supplies the window.nx functions the page
    /// expects from the Switch browser applet.
    /// </summary>
    internal sealed class WebAppletLocalServer : IDisposable
    {
        private const int MaxHeaderBytes = 64 * 1024;
        private const int MaxBodyBytes = 16 * 1024 * 1024;

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _acceptTask;
        private readonly TaskCompletionSource<WebAppletPageResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _closeLock = new();
        private CancellationTokenSource _pendingClose;
        private CancellationTokenSource _livenessWatchdog;
        private bool _pageAlive;

        private readonly string _shimKind;
        private readonly string _upstreamHost;
        private readonly string _upstreamPathAndQuery;
        private readonly string _localPagePath;
        private readonly byte[] _pageBytes;
        private readonly byte[] _screenshot;
        private readonly string _screenshotName;
        private readonly string _screenshotContentType;
        private readonly string _token;
        private readonly string _localBase;

        public int Port { get; }
        public string LocalUrl { get; }

        public WebAppletLocalServer(
            string shimKind,
            string upstreamHost,
            string upstreamPathAndQuery,
            string localPagePath,
            string localQuery,
            OpenPakResponse page,
            byte[] screenshot,
            string screenshotName,
            string screenshotContentType,
            string token)
        {
            _shimKind = shimKind;
            _upstreamHost = upstreamHost;
            _upstreamPathAndQuery = upstreamPathAndQuery;
            _localPagePath = localPagePath;
            _screenshot = screenshot;
            _screenshotName = string.IsNullOrEmpty(screenshotName) ? "screenshot.jpg" : screenshotName;
            _screenshotContentType = string.IsNullOrEmpty(screenshotContentType) ? "image/jpeg" : screenshotContentType;
            _token = token ?? string.Empty;

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _localBase = $"http://127.0.0.1:{Port}";
            LocalUrl = _localBase + localPagePath + localQuery;

            string html = Encoding.UTF8.GetString(page.BodyBytes);
            html = html.Replace("https://localhost", _localBase, StringComparison.Ordinal);
            if (_shimKind == "Shop")
            {
                html = html.Replace("eshop://success", _localBase + "/__applet/shop/closed", StringComparison.Ordinal);
            }

            html = InjectBridge(html);
            _pageBytes = Encoding.UTF8.GetBytes(html);

            _acceptTask = Task.Run(AcceptLoopAsync);

            // If the browser tab is closed before the injected script can report in,
            // the game would otherwise wait until the long bridge timeout.
            StartLivenessWatchdog(TimeSpan.FromSeconds(10));
        }

        public async Task<WebAppletPageResult> WaitForResultAsync(TimeSpan timeout)
        {
            Task completed = await Task.WhenAny(_result.Task, Task.Delay(timeout, _cancellation.Token));
            if (completed == _result.Task)
            {
                return await _result.Task;
            }

            return null;
        }

        public void RequestCancel()
        {
            _result.TrySetResult(CreateCancelResult());
        }

        private WebAppletPageResult CreateCancelResult()
        {
            return _shimKind switch
            {
                "Lobby" => new WebAppletPageResult
                {
                    Result = "cancel",
                    CallbackUrl = "https://localhost/lobby/",
                },
                _ => new WebAppletPageResult
                {
                    Result = "cancel",
                    CallbackUrl = "https://localhost/share/result=cancel",
                },
            };
        }

        private void CancelPendingClose()
        {
            lock (_closeLock)
            {
                _pendingClose?.Cancel();
                _pendingClose = null;
            }
        }

        private void StopLivenessWatchdog()
        {
            lock (_closeLock)
            {
                _livenessWatchdog?.Cancel();
                _livenessWatchdog = null;
            }
        }

        private void StartLivenessWatchdog(TimeSpan timeout)
        {
            CancellationTokenSource cts = new();

            lock (_closeLock)
            {
                if (_pageAlive)
                {
                    cts.Dispose();
                    return;
                }

                _livenessWatchdog?.Cancel();
                _livenessWatchdog = cts;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(timeout, cts.Token);

                    bool fire;

                    lock (_closeLock)
                    {
                        fire = ReferenceEquals(_livenessWatchdog, cts);
                        if (fire)
                        {
                            _livenessWatchdog = null;
                        }
                    }

                    if (fire)
                    {
                        Logger.Info?.Print(LogClass.ServiceAm,
                            $"[OpenPak][webapplet] bridge page never announced itself shim={_shimKind}; answering cancel");
                        _result.TrySetResult(CreateCancelResult());
                    }
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    cts.Dispose();
                }
            });
        }

        private void ScheduleClose()
        {
            CancellationTokenSource cts = new();

            lock (_closeLock)
            {
                _pendingClose?.Cancel();
                _pendingClose = cts;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);

                    bool fire;

                    lock (_closeLock)
                    {
                        fire = ReferenceEquals(_pendingClose, cts);
                        if (fire)
                        {
                            _pendingClose = null;
                        }
                    }

                    if (fire)
                    {
                        _result.TrySetResult(CreateCancelResult());
                    }
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    cts.Dispose();
                }
            });
        }

        private string InjectBridge(string html)
        {
            string config = JsonSerializer.Serialize(new
            {
                token = _token,
                screenshotName = _screenshotName,
                screenshotType = _screenshotContentType,
                baseUrl = _localBase,
            });

            string script = "<script>(function(){" +
                "var CFG=" + config + ";" +
                "function closeApplet(now){" +
                "var url=CFG.baseUrl+'/__applet/closed'+(now?'?now=1':'');" +
                "try{if(navigator.sendBeacon){navigator.sendBeacon(url,'1');return;}}" +
                "catch(e){}" +
                "try{fetch(url,{method:'POST',body:'1',keepalive:true}).catch(function(){});}" +
                "catch(e){}" +
                "}" +
                "window.addEventListener('pagehide',function(){closeApplet(false);});" +
                "try{fetch(CFG.baseUrl+'/__applet/alive',{method:'POST',body:'1',keepalive:true}).catch(function(){});}catch(e){}" +
                "function button(label,handler){" +
                "var b=document.createElement('button');b.type='button';b.textContent=label;" +
                "b.style.cssText='position:fixed;left:18px;bottom:18px;z-index:2147483647;padding:10px 20px;font:inherit;border-radius:10px;border:1px solid #888;background:#fff;color:#222;cursor:pointer;';" +
                "b.onclick=function(e){e.preventDefault();if(typeof handler==='function'){try{handler();}catch(_){}}};" +
                "document.body.appendChild(b);}" +
                "var nx=window.nx=window.nx||{};" +
                "nx.system=nx.system||{};" +
                "nx.system.setUploadFile=function(input){" +
                "if(!input){return;}" +
                "function load(){fetch(CFG.baseUrl+'/__applet/screenshot',{cache:'no-store'}).then(function(r){" +
                "if(!r.ok){throw new Error('screenshot '+r.status);}return r.blob();}).then(function(blob){" +
                "var file=new File([blob],CFG.screenshotName,{type:blob.type||CFG.screenshotType||'image/jpeg'});" +
                "var dt=new DataTransfer();dt.items.add(file);" +
                "try{input.files=dt.files;}catch(e){}" +
                "if(!input.files||!input.files.length){try{Object.defineProperty(input,'files',{value:dt.files,configurable:true});}catch(e){}}" +
                "input.dispatchEvent(new Event('change',{bubbles:true}));" +
                "}).catch(function(e){console.warn('OpenPak web applet screenshot load failed',e);setTimeout(load,500);});}" +
                "load();};" +
                "nx.system.setNsaIdTokenAvailableCallback=function(cb){" +
                "setTimeout(function(){if(CFG.token){cb(null,CFG.token);}else{cb('no_token',null);}},0);};" +
                "nx.system.showError=function(e){console.warn('OpenPak web applet error',e);};" +
                "nx.system.endApplet=function(){closeApplet(true);return true;};" +
                "nx.footer=nx.footer||{};" +
                "nx.footer.setAssign=function(id,label,handler){button(label||'Back',handler);};" +
                "nx.footer.unsetAssign=function(){};" +
                "nx.footer.setDefaultAssign=function(){};" +
                "nx.playSystemSe=function(){};" +
                (_shimKind == "Shop" ?
                    "nx.endApplet=function(){closeApplet(true);return true;};" +
                    "var shop=nx.shop=nx.shop||{};" +
                    "shop.setNsaIdTokenAvailableCallback=function(cb){setTimeout(function(){if(typeof cb==='function'){cb(CFG.token||'');}},0);};" +
                    "shop.requestNaIdToken=function(){var cb=arguments[arguments.length-1];if(typeof cb==='function'){setTimeout(function(){cb(CFG.token||'');},0);}return true;};" +
                    "shop.ensureNaIdToken=shop.requestNaIdToken;" +
                    "nx.setNsaIdTokenAvailableCallback=shop.setNsaIdTokenAvailableCallback;" +
                    "nx.requestNaIdToken=shop.requestNaIdToken;" +
                    "nx.ensureNaIdToken=shop.ensureNaIdToken;" +
                    "nx.ec=nx.ec||{};nx.account=nx.account||{};nx.lhub=nx.lhub||{};" +
                    ""
                    : "") +
                "})();</script>";

            int head = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            if (head >= 0)
            {
                return html.Insert(head + "<head>".Length, script);
            }

            return script + html;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                TcpClient client;

                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_cancellation.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    HttpRequest request = await ReadRequestAsync(stream, _cancellation.Token);
                    if (request == null)
                    {
                        return;
                    }

                    await HandleRequestAsync(stream, request);
                }
                catch (Exception ex)
                {
                    Logger.Debug?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] local request failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private static async Task<HttpRequest> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[MaxHeaderBytes];
            int total = 0;
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                if (total >= buffer.Length)
                {
                    return null;
                }

                int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
                if (read <= 0)
                {
                    return null;
                }

                total += read;
                headerEnd = FindHeaderEnd(buffer, total);
            }

            string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0)
            {
                return null;
            }

            string[] requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length < 2)
            {
                return null;
            }

            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }
            }

            int contentLength = 0;
            if (headers.TryGetValue("Content-Length", out string lengthText) &&
                (!int.TryParse(lengthText, out contentLength) || contentLength < 0 || contentLength > MaxBodyBytes))
            {
                contentLength = 0;
            }

            if (headers.TryGetValue("Expect", out string expect) &&
                expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
            {
                byte[] continueBytes = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                await stream.WriteAsync(continueBytes, cancellationToken);
            }

            int bodyStart = headerEnd + 4;
            byte[] body = new byte[contentLength];
            int bodyCopied = Math.Min(contentLength, total - bodyStart);
            if (bodyCopied > 0)
            {
                Buffer.BlockCopy(buffer, bodyStart, body, 0, bodyCopied);
            }

            int bodyRead = bodyCopied;
            while (bodyRead < contentLength)
            {
                int read = await stream.ReadAsync(body.AsMemory(bodyRead, contentLength - bodyRead), cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                bodyRead += read;
            }

            return new HttpRequest
            {
                Method = requestLine[0],
                Target = requestLine[1],
                Headers = headers,
                Body = bodyRead == contentLength ? body : body.AsSpan(0, bodyRead).ToArray(),
            };
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (int i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                {
                    return i;
                }
            }

            return -1;
        }

        private async Task HandleRequestAsync(NetworkStream stream, HttpRequest request)
        {
            string target = request.Target ?? "/";
            string path = target;
            string query = string.Empty;
            int question = target.IndexOf('?');
            if (question >= 0)
            {
                path = target[..question];
                query = target[question..];
            }

            if (path.Equals("/__applet/alive", StringComparison.OrdinalIgnoreCase))
            {
                lock (_closeLock)
                {
                    _pageAlive = true;
                }

                StopLivenessWatchdog();
                CancelPendingClose();
                await WriteResponseAsync(stream, 204, "text/plain", Array.Empty<byte>());
                return;
            }

            if (path.Equals("/__applet/closed", StringComparison.OrdinalIgnoreCase))
            {
                StopLivenessWatchdog();
                bool immediate = query.Contains("now=1", StringComparison.OrdinalIgnoreCase);
                if (immediate)
                {
                    CancelPendingClose();
                    RequestCancel();
                }
                else
                {
                    ScheduleClose();
                }

                await WriteResponseAsync(stream, 200, "text/plain", Encoding.UTF8.GetBytes("ok"));
                return;
            }

            CancelPendingClose();

            if (path.Equals(_localPagePath, StringComparison.OrdinalIgnoreCase))
            {
                // The inline script runs as soon as the page arrives; if the tab is
                // closed during loading it never announces itself.
                lock (_closeLock)
                {
                    _pageAlive = false;
                }

                StartLivenessWatchdog(TimeSpan.FromSeconds(4));
            }

            if (path.Equals("/__applet/screenshot", StringComparison.OrdinalIgnoreCase))
            {
                if (_screenshot == null)
                {
                    await WriteResponseAsync(stream, 404, "text/plain", Encoding.UTF8.GetBytes("screenshot not found"));
                }
                else
                {
                    await WriteResponseAsync(stream, 200, _screenshotContentType, _screenshot, _screenshotName);
                }

                return;
            }

            if (path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 204, "text/plain", Array.Empty<byte>());
                return;
            }

            if (_shimKind == "Share" && path.StartsWith("/share/", StringComparison.OrdinalIgnoreCase))
            {
                string callbackOriginal = "https://localhost" + target;
                WebAppletPageResult result = ParseShareResult(target, callbackOriginal);
                _result.TrySetResult(result);
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes("<!doctype html><html><body>You can close this tab and return to the game.</body></html>"));
                return;
            }

            if (_shimKind == "Lobby" && (path.Equals("/lobby/", StringComparison.OrdinalIgnoreCase) || path.Equals("/lobby", StringComparison.OrdinalIgnoreCase)))
            {
                _result.TrySetResult(new WebAppletPageResult
                {
                    Result = "cancel",
                    CallbackUrl = "https://localhost/lobby/",
                });
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes("<!doctype html><html><body>You can close this tab and return to the game.</body></html>"));
                return;
            }

            if (_shimKind == "Shop" && path.Equals("/__applet/shop/closed", StringComparison.OrdinalIgnoreCase))
            {
                _result.TrySetResult(new WebAppletPageResult
                {
                    Result = "success",
                    CallbackUrl = "eshop://success",
                });
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes("<!doctype html><html><body>You can close this tab and return to the game.</body></html>"));
                return;
            }

            if (path.Equals(_localPagePath, StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", _pageBytes);
                return;
            }

            if (path.StartsWith("/_openpak/", StringComparison.OrdinalIgnoreCase))
            {
                ProxyOpenPakRequest(stream, request, target, path);
                return;
            }

            // Forward other page assets/requests to the same OpenPak applet host.
            OpenPakResponse upstream = OpenPakHttp.Send(request.Method, _upstreamHost, target, GetHeader(request, "Content-Type"), request.Body, GetForwardHeaders(request));
            await WriteProxyResponseAsync(stream, upstream);
        }

        private void ProxyOpenPakRequest(NetworkStream stream, HttpRequest request, string target, string path)
        {
            string contentType = GetHeader(request, "Content-Type");
            List<KeyValuePair<string, string>> headers = GetForwardHeaders(request);
            OpenPakResponse upstream = OpenPakHttp.Send(request.Method, _upstreamHost, target, contentType, request.Body, headers);
            WriteProxyResponseAsync(stream, upstream).GetAwaiter().GetResult();
        }

        private static List<KeyValuePair<string, string>> GetForwardHeaders(HttpRequest request)
        {
            List<KeyValuePair<string, string>> result = [];

            foreach (string name in new[] { "Authorization", "Accept" })
            {
                if (request.Headers.TryGetValue(name, out string value))
                {
                    result.Add(new(name, value));
                }
            }

            return result;
        }

        private static string GetHeader(HttpRequest request, string name)
        {
            return request.Headers.TryGetValue(name, out string value) ? value : string.Empty;
        }

        private static async Task WriteProxyResponseAsync(NetworkStream stream, OpenPakResponse response)
        {
            if (response.Status == 0)
            {
                await WriteResponseAsync(stream, 502, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"upstream_unreachable\"}"));
                return;
            }

            string contentType = string.IsNullOrEmpty(response.ContentType) ? "application/json" : response.ContentType;
            await WriteResponseAsync(stream, response.Status, contentType, response.BodyBytes, null, response.Location);
        }

        private static async Task WriteResponseAsync(NetworkStream stream, int status, string contentType, byte[] body, string fileName = null, string location = null)
        {
            StringBuilder builder = new();
            builder.Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
            builder.Append("Content-Type: ").Append(contentType).Append("\r\n");
            builder.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            builder.Append("Cache-Control: no-store\r\n");
            builder.Append("Connection: close\r\n");
            if (!string.IsNullOrEmpty(location))
            {
                builder.Append("Location: ").Append(location).Append("\r\n");
            }

            if (!string.IsNullOrEmpty(fileName))
            {
                builder.Append("Content-Disposition: inline; filename=\"").Append(fileName.Replace("\"", string.Empty)).Append("\"\r\n");
            }

            builder.Append("\r\n");
            byte[] header = Encoding.ASCII.GetBytes(builder.ToString());
            await stream.WriteAsync(header);
            if (body.Length > 0)
            {
                await stream.WriteAsync(body);
            }

            await stream.FlushAsync();
        }

        private static string ReasonPhrase(int status)
        {
            return status switch
            {
                200 => "OK",
                204 => "No Content",
                301 => "Moved Permanently",
                302 => "Found",
                400 => "Bad Request",
                401 => "Unauthorized",
                403 => "Forbidden",
                404 => "Not Found",
                405 => "Method Not Allowed",
                500 => "Internal Server Error",
                502 => "Bad Gateway",
                _ => "OK",
            };
        }

        private static WebAppletPageResult ParseShareResult(string target, string callbackOriginal)
        {
            string query = target.StartsWith("/share/", StringComparison.OrdinalIgnoreCase) ? target["/share/".Length..] : target;
            Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);

            foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = part.IndexOf('=');
                if (equals < 0)
                {
                    continue;
                }

                string key = Uri.UnescapeDataString(part[..equals]);
                string value = Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' '));
                values[key] = value;
            }

            values.TryGetValue("result", out string result);
            values.TryGetValue("service", out string service);
            values.TryGetValue("id", out string id);

            return new WebAppletPageResult
            {
                Result = string.IsNullOrEmpty(result) ? "cancel" : result,
                Service = service ?? string.Empty,
                Id = id ?? string.Empty,
                CallbackUrl = callbackOriginal,
            };
        }

        public void Dispose()
        {
            CancelPendingClose();
            StopLivenessWatchdog();
            _cancellation.Cancel();
            _listener.Stop();
            _listener.Dispose();
            _cancellation.Dispose();
        }

        private sealed class HttpRequest
        {
            public string Method { get; init; }
            public string Target { get; init; }
            public Dictionary<string, string> Headers { get; init; }
            public byte[] Body { get; init; }
        }
    }
}
