using Microsoft.IO;
using Ryujinx.Common;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.Common.Memory;
using Ryujinx.HLE.FileSystem;
using Ryujinx.HLE.HOS.Services.Account.Acc;
using Ryujinx.HLE.HOS.Services.Am.AppletAE;
using Ryujinx.HLE.HOS.Services.Caps.Types;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.HLE.HOS.Applets.Browser
{
    internal class BrowserApplet : IApplet
    {
        public event EventHandler AppletStateChanged;

        private AppletSession _normalSession;

        private CommonArguments _commonArguments;
        private List<BrowserArgument> _arguments;
        private ShimKind _shimKind;

        private readonly Horizon _system;
        private readonly object _bridgeLock = new();
        private Action _cancelPage;
        private bool _bridgePending;
        private bool _exitRequested;

        private readonly ulong _callerPid;

        public BrowserApplet(Horizon system, ulong callerPid = 0)
        {
            _system = system;
            _callerPid = callerPid;
        }

        public bool RequestExit()
        {
            Action cancelPage;

            lock (_bridgeLock)
            {
                if (!_bridgePending)
                {
                    return false;
                }

                _exitRequested = true;
                cancelPage = _cancelPage;
            }

            cancelPage?.Invoke();

            return true;
        }

        private void BeginPage()
        {
            lock (_bridgeLock)
            {
                _bridgePending = true;
                _exitRequested = false;
                _cancelPage = null;
            }
        }

        private void EndPage()
        {
            lock (_bridgeLock)
            {
                _bridgePending = false;
                _exitRequested = false;
                _cancelPage = null;
            }
        }

        // Registers what closes the current page, and closes it at once if the game already asked to.
        private void SetCancelPage(Action cancelPage)
        {
            bool exitRequested;

            lock (_bridgeLock)
            {
                _cancelPage = cancelPage;
                exitRequested = _exitRequested;
            }

            if (exitRequested)
            {
                cancelPage?.Invoke();
            }
        }

        private bool IsExitRequested()
        {
            lock (_bridgeLock)
            {
                return _exitRequested;
            }
        }

        public ResultCode Start(AppletSession normalSession, AppletSession interactiveSession)
        {
            _normalSession = normalSession;

            _commonArguments = IApplet.ReadStruct<CommonArguments>(_normalSession.Pop());

            ReadOnlySpan<byte> webArguments = _normalSession.Pop();

            (_shimKind, _arguments) = BrowserArgument.ParseArguments(webArguments);

            string initialUrl = _arguments.Find(a => a.Type == WebArgTLVType.InitialURL)?.GetValue() as string;
            string callbackUrl = _arguments.Find(a => a.Type == WebArgTLVType.CallbackUrl)?.GetValue() as string;
            string lobbyParameter = _arguments.Find(a => a.Type == WebArgTLVType.LobbyParameter)?.GetValue() as string;
            initialUrl = initialUrl?.Split('\0')[0];
            callbackUrl = callbackUrl?.Split('\0')[0];
            lobbyParameter = lobbyParameter?.Split('\0')[0];

            Logger.Info?.Print(LogClass.ServiceAm,
                $"[OpenPak][webapplet] created: title={_system.Device.Processes.ActiveApplication?.ProgramId:X16} version=0x{_commonArguments.AppletVersion:x8} shim={_shimKind} args={_arguments.Count} input=0x{webArguments.Length:X}");

            if (!string.IsNullOrEmpty(initialUrl))
            {
                Logger.Info?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] initialUrl={initialUrl}");
            }

            if (!string.IsNullOrEmpty(callbackUrl))
            {
                Logger.Info?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] callbackUrl={callbackUrl}");
            }

            if (!string.IsNullOrEmpty(lobbyParameter))
            {
                Logger.Info?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] lobbyParameter={lobbyParameter}");
            }

            foreach (BrowserArgument argument in _arguments)
            {
                string value;

                try
                {
                    value = argument.GetValue()?.ToString()?.TrimEnd('\0') ?? string.Empty;
                }
                catch (Exception ex)
                {
                    value = $"<unreadable: {ex.GetType().Name}>";
                }

                if (value.Length > 512)
                {
                    value = value[..512] + "...";
                }

                Logger.Info?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] arg {argument.Type} (0x{(ushort)argument.Type:X}): {value}");
            }
            if (_shimKind == ShimKind.Web && _commonArguments.AppletVersion >= 0x80000 &&
                IsPokemonTermsTitle(_system.Device.Processes.ActiveApplication?.ProgramId) &&
                IsPokemonTermsCallback(initialUrl, callbackUrl))
            {
                // Complete the terms applet with its requested callback so Battle Stadium,
                // competition entry and Ranked Battles work without an unavailable browser page.
                _normalSession.Push(BuildPokemonTermsResponse(callbackUrl));
                Logger.Info?.Print(LogClass.ServiceAm, "[Pokémon] Terms page web callback applied (terms acceptance=/agree).");
                AppletStateChanged?.Invoke(this, null);
                return ResultCode.Success;
            }

            // [OpenPak] Share and Lobby applets exist as pages on the OpenPak console server, the
            // same pages a real Switch browser applet would load. Show the page over the game
            // through a loopback bridge that supplies the window.nx helpers and proxies the
            // page's same-origin OpenPak requests.
            if (_shimKind is ShimKind.Share or ShimKind.Lobby)
            {
                StartBrowserAppletBridge(lobbyParameter);
                return ResultCode.Success;
            }

            // [OpenPak] The eShop button opens the OpenPak Shop page through the same bridge the
            // Share and Lobby applets use. An eshop_url.txt next to Ryujinx.exe still overrides
            // the page with another address. The game is answered once the shop is closed.
            if (_shimKind == ShimKind.Shop)
            {
                BeginPage();

                _ = Task.Run(async () =>
                {
                    await RunOpenPakShopAsync(_system, _callerPid, SetCancelPage);
                    PushExitButtonResponse();
                    EndPage();
                });

                return ResultCode.Success;
            }

            PushExitButtonResponse();

            return ResultCode.Success;
        }

        private void PushExitButtonResponse()
        {
            byte[] response;
            string responseDescription;

            if (_commonArguments.AppletVersion >= 0x80000 && _shimKind == ShimKind.Web)
            {
                List<BrowserOutput> result =
                [
                    new(BrowserOutputType.ExitReason, (uint)WebExitReason.ExitButton)
                ];

                response = BuildResponseNew(result);
                responseDescription = "new exit button";
            }
            else
            {
                WebCommonReturnValue result = new()
                {
                    ExitReason = WebExitReason.ExitButton,
                };

                response = BuildResponseOld(result);
                responseDescription = "old exit button";
            }

            Logger.Info?.Print(LogClass.ServiceAm,
                $"[OpenPak][webapplet] answering shim={_shimKind} result={responseDescription} response=0x{response.Length:X} bytes");

            _normalSession.Push(response);

            AppletStateChanged?.Invoke(this, null);
        }

        /// <summary>
        /// Shows a page in the browser of the console when the HOME Menu asks for it, otherwise in the web view
        /// of the emulator, or in the host browser when neither is available.
        /// </summary>
        /// <param name="callerPid">Process that asks for the page</param>
        /// <param name="view">Handle that closes the view, null when the host browser was used</param>
        /// <returns>True if the page was opened</returns>
        private static bool TryShowPage(Horizon system, ulong callerPid, string title, string url, Action onClosed, out IDisposable view)
        {
            view = system == null ? null : ConsoleBrowser.TryOpen(system.Device, callerPid, url, null, onClosed);

            return view != null || TryShowHostPage(system, title, url, onClosed, out view);
        }

        private static bool TryShowHostPage(Horizon system, string title, string url, Action onClosed, out IDisposable view)
        {
            view = null;

            try
            {
                view = system?.Device.UIHandler?.DisplayWebApplet(title, new Uri(url), onClosed);

                if (view != null)
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] web view failed: {ex.GetType().Name}: {ex.Message}");
            }

            Logger.Info?.Print(LogClass.ServiceAm, "[OpenPak][webapplet] no web view available, using the host browser");

            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] could not open host browser: {ex.Message}");

                return false;
            }
        }

        /// <summary>
        /// Shows the page of a bridge and waits for its result.
        /// </summary>
        /// <returns>The result of the page, or null if it couldn't be opened or timed out</returns>
        private static async Task<WebAppletPageResult> RunPageAsync(Horizon system, ulong callerPid, string title, WebAppletLocalServer server, IEnumerable<BrowserArgument> forwarded, TimeSpan browserTimeout)
        {
            // Set before the page can load, a browser tab needs to be watched and our own view doesn't.
            server.SetEmbedded(true);

            IDisposable view = null;

            if (system != null && ConsoleBrowser.IsAvailable(system.Device, callerPid))
            {
                server.UseConsoleAddress();
                view = ConsoleBrowser.TryOpen(system.Device, callerPid, server.LocalUrl, forwarded, server.RequestCancel);

                if (view == null)
                {
                    server.UseHostAddress();
                }
            }

            if (view == null && !TryShowHostPage(system, title, server.LocalUrl, server.RequestCancel, out view))
            {
                return null;
            }

            using (view)
            {
                if (view == null)
                {
                    server.SetEmbedded(false);
                }

                return await server.WaitForResultAsync(view != null ? Timeout.InfiniteTimeSpan : browserTimeout);
            }
        }

        private void StartBrowserAppletBridge(string lobbyParameter)
        {
            BeginPage();

            string titleId = (_system.Device.Processes.ActiveApplication?.ProgramId ?? 0).ToString("x16");
            string shimKind = _shimKind.ToString();
            string upstreamHost;
            string upstreamPathAndQuery;
            string localPagePath;
            string localQuery;
            byte[] screenshot = null;
            string screenshotName = null;
            string screenshotContentType = "image/jpeg";

            if (_shimKind == ShimKind.Share)
            {
                upstreamHost = "web-lp1.share.srv.nintendo.net";
                bool settings = GetUInt32Argument(WebArgTLVType.ShareStartPage) == 1;
                string path = settings ? "/settings/" : "/";
                string query = $"?app_id={titleId}&file_type=screenshot&file_count=1";
                upstreamPathAndQuery = path + query;
                localPagePath = path;
                localQuery = query;

                BrowserArgument albumEntry = _arguments.Find(a => a.Type == WebArgTLVType.ApplicationAlbumEntry);
                screenshot = FindAlbumScreenshot(albumEntry, out screenshotName, out screenshotContentType);
            }
            else
            {
                upstreamHost = "web-lp1.znc.srv.nintendo.net";
                string query = $"?app_id={titleId}";
                if (!string.IsNullOrEmpty(lobbyParameter))
                {
                    query += $"&param={Uri.EscapeDataString(lobbyParameter)}";
                }

                upstreamPathAndQuery = "/lobby/" + query;
                localPagePath = "/__applet/lobby";
                localQuery = query;
            }

            _ = Task.Run(() => RunBrowserAppletBridgeAsync(
                shimKind,
                upstreamHost,
                upstreamPathAndQuery,
                localPagePath,
                localQuery,
                screenshot,
                screenshotName,
                screenshotContentType));
        }

        private async Task RunBrowserAppletBridgeAsync(
            string shimKind,
            string upstreamHost,
            string upstreamPathAndQuery,
            string localPagePath,
            string localQuery,
            byte[] screenshot,
            string screenshotName,
            string screenshotContentType)
        {
            WebAppletPageResult result = null;
            WebAppletLocalServer server = null;

            try
            {
                string token = ResolveWebAppletToken();
                OpenPakResponse page = IsExitRequested() ? new OpenPakResponse() : OpenPakHttp.Get(upstreamHost, upstreamPathAndQuery);

                if (IsExitRequested())
                {
                    Logger.Info?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] bridge cancelled before opening shim={shimKind}");
                }
                else if (page.Status != 200 || page.BodyBytes.Length == 0)
                {
                    Logger.Warning?.Print(LogClass.ServiceAm,
                        $"[OpenPak][webapplet] bridge page {upstreamHost}{upstreamPathAndQuery} unavailable (status {page.Status}); falling back");
                }
                else
                {
                    server = new WebAppletLocalServer(
                        shimKind,
                        upstreamHost,
                        upstreamPathAndQuery,
                        localPagePath,
                        localQuery,
                        page,
                        screenshot,
                        screenshotName,
                        screenshotContentType,
                        token);

                    SetCancelPage(server.RequestCancel);

                    if (!IsExitRequested())
                    {
                        Logger.Info?.Print(LogClass.ServiceAm,
                            $"[OpenPak][webapplet] bridge opened {shimKind} page {upstreamHost}{upstreamPathAndQuery} at {server.LocalUrl} (screenshot={screenshot?.Length ?? 0} bytes)");

                        result = await RunPageAsync(_system, _callerPid, $"OpenPak {shimKind}", server, GetPageArguments(), TimeSpan.FromMinutes(10));

                        Logger.Info?.Print(LogClass.ServiceAm, result == null
                            ? $"[OpenPak][webapplet] bridge not opened or timed out shim={shimKind}"
                            : $"[OpenPak][webapplet] bridge result shim={shimKind} result={result.Result} service={result.Service} id={result.Id}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[OpenPak][webapplet] bridge failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                SetCancelPage(null);
                server?.Dispose();
            }

            byte[] response;
            if (shimKind == "Share")
            {
                response = BuildShareResponse(result);
            }
            else
            {
                // The SDK expects LobbyPageReturnValue (0x1010 bytes).
                response = new byte[0x1010];
            }

            Logger.Info?.Print(LogClass.ServiceAm,
                $"[OpenPak][webapplet] answering shim={shimKind} result=bridge response=0x{response.Length:X} bytes");

            _normalSession.Push(response);
            AppletStateChanged?.Invoke(this, null);

            EndPage();
        }

        private string ResolveWebAppletToken()
        {
            string uid = null;
            BrowserArgument userArg = _arguments.Find(a => a.Type == WebArgTLVType.UserID);

            if (userArg != null && userArg.Value.Length >= 16)
            {
                try
                {
                    uid = new UserId(userArg.Value).ToString();
                }
                catch
                {
                }
            }

            return ResolveWebAppletToken(uid);
        }

        private static string ResolveWebAppletToken(string uid)
        {
            if (string.IsNullOrEmpty(uid) || uid == "00000000000000000000000000000000")
            {
                uid = OpenPakAccount.ProfileUserId;
            }

            if (string.IsNullOrEmpty(uid))
            {
                return string.Empty;
            }

            string token = OpenPakSession.IdToken(uid);

            if (string.IsNullOrEmpty(token) && OpenPakNetwork.Enabled)
            {
                try
                {
                    OpenPakSession.Ensure(uid);
                    token = OpenPakSession.IdToken(uid);
                }
                catch
                {
                }
            }

            return token ?? string.Empty;
        }

        /// <summary>
        /// What the page information of the browser needs from the game: the user, and if the address is shown whole.
        /// </summary>
        private List<BrowserArgument> GetPageArguments()
        {
            return _arguments.FindAll(argument => argument.Type switch
            {
                WebArgTLVType.UserID => argument.Value.Length == 16 && argument.Value.AsSpan().ContainsAnyExcept((byte)0),
                WebArgTLVType.DisplayUrlKind => argument.Value.Length == 1,
                _ => false,
            });
        }

        private uint? GetUInt32Argument(WebArgTLVType type)
        {
            BrowserArgument argument = _arguments.Find(a => a.Type == type);
            if (argument != null && argument.Value.Length >= 4)
            {
                return BitConverter.ToUInt32(argument.Value, 0);
            }

            return null;
        }

        private static byte[] FindAlbumScreenshot(BrowserArgument albumEntry, out string fileName, out string contentType)
        {
            string root = Path.Combine(VirtualFileSystem.GetSdCardPath(), "Nintendo", "Album");
            string path = null;

            if (albumEntry != null && albumEntry.Value.Length >= 0x20)
            {
                ApplicationAlbumEntry entry = IApplet.ReadStruct<ApplicationAlbumEntry>(albumEntry.Value);
                AlbumFileDateTime dateTime = entry.AlbumFileDateTime;
                string hash = Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(entry.TitleId)))[..0x20];
                string candidate = Path.Combine(
                    root,
                    dateTime.Year.ToString("0000"),
                    dateTime.Month.ToString("00"),
                    dateTime.Day.ToString("00"),
                    $"{dateTime.Year:0000}{dateTime.Month:00}{dateTime.Day:00}{dateTime.Hour:00}{dateTime.Minute:00}{dateTime.Second:00}{dateTime.UniqueId:00}-{hash}.jpg");

                if (File.Exists(candidate))
                {
                    path = candidate;
                }
            }

            if (path == null && Directory.Exists(root))
            {
                try
                {
                    path = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                        .Where(file => file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                }
                catch
                {
                }
            }

            if (path == null)
            {
                fileName = null;
                contentType = "image/jpeg";
                return null;
            }

            fileName = Path.GetFileName(path);
            contentType = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";

            try
            {
                return File.ReadAllBytes(path);
            }
            catch
            {
                return null;
            }
        }

        private byte[] BuildShareResponse(WebAppletPageResult result)
        {
            bool success = result != null && string.Equals(result.Result, "success", StringComparison.OrdinalIgnoreCase);
            string callbackUrl = result?.CallbackUrl;

            if (string.IsNullOrEmpty(callbackUrl))
            {
                callbackUrl = success ? "https://localhost/share/result=success" : "https://localhost/share/result=cancel";
            }

            byte[] lastUrl = Encoding.UTF8.GetBytes(callbackUrl + "\0");
            string serviceName = success ? (string.IsNullOrEmpty(result.Service) ? "openverse" : result.Service) : string.Empty;
            string postId = success ? result.Id ?? string.Empty : string.Empty;
            byte[] serviceNameBytes = Encoding.UTF8.GetBytes(serviceName + "\0");
            byte[] postIdBytes = Encoding.UTF8.GetBytes(postId + "\0");

            List<BrowserOutput> output =
            [
                new(BrowserOutputType.ExitReason, (uint)(success ? WebExitReason.LastUrl : WebExitReason.ExitButton)),
                new(BrowserOutputType.LastUrl, lastUrl),
                new(BrowserOutputType.LastUrlSize, (ulong)lastUrl.Length),
                new(BrowserOutputType.SharePostResult, success ? 0u : 1u),
                new(BrowserOutputType.PostServiceName, serviceNameBytes),
                new(BrowserOutputType.PostServiceNameSize, (ulong)serviceNameBytes.Length),
                new(BrowserOutputType.PostId, postIdBytes),
                new(BrowserOutputType.PostIdSize, (ulong)postIdBytes.Length),
            ];

            return BuildResponseNew(ShimKind.Share, output);
        }

        /// <summary>
        /// [OpenPak] The eShop: the OpenPak Shop page (hac.lp1.savanna.srv.nintendo.net/top)
        /// shown over the game through the bridge, with the OpenPak account token handed to
        /// the page. "eshop_url.txt" next to Ryujinx.exe still opens another address instead.
        /// </summary>
        /// <returns>A task that ends when the shop is closed</returns>
        public static Task OpenOpenPakShop(Horizon system, ulong callerPid)
        {
            return Task.Run(() => RunOpenPakShopAsync(system, callerPid, _ => { }));
        }

        private static async Task RunOpenPakShopAsync(Horizon system, ulong callerPid, Action<Action> setCancelPage)
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
                string cfg = Path.Combine(exeDir, "eshop_url.txt");

                if (File.Exists(cfg) && File.ReadAllText(cfg).Trim() is { Length: > 0 } content)
                {
                    TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    setCancelPage(() => closed.TrySetResult());

                    if (TryShowPage(system, callerPid, "eShop", content, () => closed.TrySetResult(), out IDisposable view))
                    {
                        Logger.Info?.Print(LogClass.ServiceAm, $"[eShop redirect] opened {content}");

                        // Nothing tells when a tab of the host browser is closed, so don't wait for it.
                        if (view != null)
                        {
                            using (view)
                            {
                                await closed.Task;
                            }
                        }
                    }

                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[eShop redirect] config read failed: {ex.Message}");
            }

            await RunOpenPakShopBridgeAsync(system, callerPid, setCancelPage);
        }

        private static async Task RunOpenPakShopBridgeAsync(Horizon system, ulong callerPid, Action<Action> setCancelPage)
        {
            const string UpstreamHost = "hac.lp1.savanna.srv.nintendo.net";
            const string UpstreamPath = "/top";

            WebAppletLocalServer server = null;

            try
            {
                string uid = OpenPakAccount.ProfileUserId;
                if (string.IsNullOrEmpty(uid))
                {
                    uid = system?.AccountManager?.LastOpenedUser?.UserId.ToString();
                }

                string token = ResolveWebAppletToken(uid);
                OpenPakResponse page = OpenPakHttp.Get(UpstreamHost, UpstreamPath);

                if (page.Status != 200 || page.BodyBytes.Length == 0)
                {
                    Logger.Warning?.Print(LogClass.ServiceAm,
                        $"[OpenPak][webapplet] shop page {UpstreamHost}{UpstreamPath} unavailable (status {page.Status})");
                    return;
                }

                server = new WebAppletLocalServer(
                    "Shop",
                    UpstreamHost,
                    UpstreamPath,
                    "/top",
                    string.Empty,
                    page,
                    null,
                    null,
                    null,
                    token);

                Logger.Info?.Print(LogClass.ServiceAm,
                    $"[OpenPak][webapplet] opened Shop page {UpstreamHost}{UpstreamPath} at {server.LocalUrl} (token={(string.IsNullOrEmpty(token) ? "none" : "present")})");

                setCancelPage(server.RequestCancel);

                WebAppletPageResult result = await RunPageAsync(system, callerPid, "OpenPak Shop", server, null, TimeSpan.FromMinutes(60));

                Logger.Info?.Print(LogClass.ServiceAm,
                    result == null
                        ? "[OpenPak][webapplet] Shop not opened or timed out"
                        : $"[OpenPak][webapplet] Shop closed result={result.Result}");

                // Like the console: what was chosen in the shop is downloaded once the shop has closed.
                foreach ((string taskId, string titleId) in server.ShopDownloads)
                {
                    OpenPakShopDownloads.Start(taskId, titleId, token, system.Device.FileSystem.KeySet);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceAm,
                    $"[OpenPak][webapplet] Shop bridge failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                setCancelPage(null);
                server?.Dispose();
            }
        }

        private static byte[] BuildResponseOld(WebCommonReturnValue result)
        {
            using RecyclableMemoryStream stream = MemoryStreamManager.Shared.GetStream();
            using BinaryWriter writer = new(stream);
            writer.WriteStruct(result);

            return stream.ToArray();
        }
        // Scarlet, Violet and Legends: Z-A.
        internal static bool IsPokemonTermsTitle(ulong? programId) =>
            programId is 0x01008F6008C5E000 or 0x0100A3D008C5C000 or 0x0100F43008C44000;

        internal static bool IsPokemonTermsCallback(string initialUrl, string callbackUrl)
        {
            if (initialUrl == null || callbackUrl == null ||
                !initialUrl.StartsWith("https://battle-", StringComparison.Ordinal))
            {
                return false;
            }
            int pathStart = initialUrl.IndexOf('/', "https://".Length);
            if (pathStart < 0 ||
                !initialUrl[..pathStart].EndsWith(".pokemon-home.com", StringComparison.Ordinal) ||
                !(initialUrl[pathStart..].StartsWith("/scvi/", StringComparison.Ordinal) ||
                  initialUrl[pathStart..].StartsWith("/plza/", StringComparison.Ordinal)))
            {
                return false;
            }
            // Scarlet/Violet (/scvi/) use separate paths for Stadium and competition enrollment;
            // Legends: Z-A's Ranked Battles use /plza/.
            // Honor only a callback on the same origin and in the same page directory.
            string page = initialUrl.Split('?')[0];
            return callbackUrl == page[..page.LastIndexOf('/')] + "/callback";
        }

        internal static byte[] BuildPokemonTermsResponse(string callbackUrl)
        {
            // The callback argument is a URL prefix; accepting the real terms page navigates to /agree.
            if (callbackUrl.EndsWith("/terms/callback", StringComparison.Ordinal) ||
                callbackUrl.EndsWith("/scvi/battle-terms/callback", StringComparison.Ordinal) ||
                callbackUrl.EndsWith("/scvi/competition/callback", StringComparison.Ordinal))
            {
                callbackUrl += "/agree";
            }
            byte[] url = Encoding.UTF8.GetBytes(callbackUrl);
            // The web applet reports the URL length including its NUL terminator.
            byte[] terminatedUrl = new byte[url.Length + 1];
            url.CopyTo(terminatedUrl, 0);
            return BuildResponseNew(ShimKind.Web,
            [
                new(BrowserOutputType.ExitReason, (uint)WebExitReason.LastUrl),
                new(BrowserOutputType.LastUrl, terminatedUrl),
                new(BrowserOutputType.LastUrlSize, (ulong)terminatedUrl.Length),
            ]);
        }

        private byte[] BuildResponseNew(List<BrowserOutput> outputArguments) => BuildResponseNew(_shimKind, outputArguments);

        private static byte[] BuildResponseNew(ShimKind shimKind, List<BrowserOutput> outputArguments)
        {
            using RecyclableMemoryStream stream = MemoryStreamManager.Shared.GetStream();
            using BinaryWriter writer = new(stream);
            writer.WriteStruct(new WebArgHeader
            {
                Count = (ushort)outputArguments.Count,
                ShimKind = shimKind,
            });

            foreach (BrowserOutput output in outputArguments)
            {
                output.Write(writer);
            }

            writer.Write(new byte[0x2000 - writer.BaseStream.Position]);

            return stream.ToArray();
        }
    }
}
