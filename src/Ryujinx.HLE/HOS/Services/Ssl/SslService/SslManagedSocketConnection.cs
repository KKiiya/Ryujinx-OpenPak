using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Services.Sockets.Bsd;
using Ryujinx.OpenPak;
using Ryujinx.HLE.HOS.Services.Sockets.Bsd.Impl;
using Ryujinx.HLE.HOS.Services.Sockets.Bsd.Proxy;
using Ryujinx.HLE.HOS.Services.Ssl.Types;
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;

namespace Ryujinx.HLE.HOS.Services.Ssl.SslService
{
    class SslManagedSocketConnection : ISslConnectionBase
    {
        public int SocketFd { get; }

        public ISocket Socket { get; }

        private readonly BsdContext _bsdContext;
        private readonly SslVersion _sslVersion;
        private SslStream _stream;
        private bool _isBlockingSocket;
        private int _previousReadTimeout;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _ipv6PreferredHosts = new(StringComparer.Ordinal);

        public SslManagedSocketConnection(BsdContext bsdContext, SslVersion sslVersion, int socketFd, ISocket socket)
        {
            _bsdContext = bsdContext;
            _sslVersion = sslVersion;

            SocketFd = socketFd;
            Socket = socket;
        }

        private void StartSslOperation()
        {
            try
            {
                // Save blocking state
                _isBlockingSocket = Socket.Blocking;

                // Force blocking for SslStream
                Socket.Blocking = true;
            }
            catch
            {
                _isBlockingSocket = true;
            }
        }

        private void EndSslOperation()
        {
            try
            {
                // Restore blocking state
                Socket.Blocking = _isBlockingSocket;
            }
            catch
            {
            }
        }

        private void StartSslReadOperation()
        {
            StartSslOperation();

            if (!_isBlockingSocket && _stream != null)
            {
                try
                {
                    _previousReadTimeout = _stream.ReadTimeout;
                    _stream.ReadTimeout = 1;
                }
                catch
                {
                }
            }
        }

        private void EndSslReadOperation()
        {
            if (!_isBlockingSocket && _stream != null)
            {
                try
                {
                    _stream.ReadTimeout = _previousReadTimeout;
                }
                catch
                {
                }
            }

            EndSslOperation();
        }

        // NOTE: We silence warnings about TLS 1.0 and 1.1 as games will likely use it.
#pragma warning disable SYSLIB0039
        private SslProtocols TranslateSslVersion(SslVersion version)
        {
            return (version & SslVersion.VersionMask) switch
            {
                SslVersion.Auto => SslProtocols.Tls | SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
                SslVersion.TlsV10 => SslProtocols.Tls,
                SslVersion.TlsV11 => SslProtocols.Tls11,
                SslVersion.TlsV12 => SslProtocols.Tls12,
                SslVersion.TlsV13 => SslProtocols.Tls13,
                _ => throw new NotImplementedException(version.ToString()),
            };
        }
#pragma warning restore SYSLIB0039

        /// <summary>
        /// Retrieve the hostname of the current remote in case the provided hostname is null or empty.
        /// </summary>
        /// <param name="hostName">The current hostname</param>
        /// <returns>Either the resolved or provided hostname</returns>
        /// <remarks>
        /// This is done to avoid getting an <see cref="System.Security.Authentication.AuthenticationException"/>
        /// as the remote certificate will be rejected with <c>RemoteCertificateNameMismatch</c> due to an empty hostname.
        /// This is not what the switch does!
        /// It might just skip remote hostname verification if the hostname wasn't set with <see cref="ISslConnection.SetHostName"/> before.
        /// TODO: Remove this as soon as we know how the switch deals with empty hostnames
        /// </remarks>
        private string RetrieveHostName(string hostName)
        {
            if (!string.IsNullOrEmpty(hostName))
            {
                return hostName;
            }

            // [OpenPak] The game opened this TLS connection by IP without setting a
            // hostname (some games do this). Recover the original hostname we DNS-redirected to this
            // can't reach the right backend and drops the connection.
            try
            {
                string ip = ((System.Net.IPEndPoint)Socket.RemoteEndPoint).Address.ToString();
                if (Ryujinx.HLE.HOS.Services.Sockets.Sfdnsres.Proxy.DnsMitmResolver.LastHostForIp.TryGetValue(ip, out string original)
                    && !string.IsNullOrEmpty(original))
                {
                    Logger.Info?.PrintMsg(LogClass.ServiceSsl, $"SNI recovered from DNS redirect: {ip} -> {original}");
                    return original;
                }
            }
            catch { /* fall through to reverse-DNS */ }

            try
            {
                return Dns.GetHostEntry(Socket.RemoteEndPoint.Address).HostName;
            }
            catch (SocketException)
            {
                return hostName;
            }
        }

        // [OpenPak] Parse an ALPN wire-format buffer (a sequence of [len][name] entries, exactly as
        // the game passes it to nn::ssl::Connection::SetNextAlpnProto) into a .NET protocol list.
        // Null/empty -> empty list, and the caller keeps its default policy.
        private static System.Collections.Generic.List<SslApplicationProtocol> ParseAlpnWire(byte[] wire)
        {
            var list = new System.Collections.Generic.List<SslApplicationProtocol>();

            if (wire == null)
            {
                return list;
            }

            int i = 0;
            while (i < wire.Length)
            {
                int len = wire[i++];
                if (len <= 0 || i + len > wire.Length)
                {
                    break;
                }

                string name = System.Text.Encoding.ASCII.GetString(wire, i, len);
                i += len;

                // Only the two protocols NPLN/NEX ever ask for. Unknown names are skipped on purpose:
                // we never request others, and this avoids depending on the SslApplicationProtocol(byte[])
                // constructor, which is missing from the packaged runtime (MissingMethodException at JIT
                // time, i.e. a crash the moment a game negotiates TLS).
                if (name == "h2")
                {
                    list.Add(SslApplicationProtocol.Http2);
                }
                else if (name == "http/1.1")
                {
                    list.Add(SslApplicationProtocol.Http11);
                }
            }

            return list;
        }

        public ResultCode Handshake(string hostName, byte[] alpnWire = null)
        {
            StartSslOperation();
            string origHost = hostName;
            hostName = RetrieveHostName(hostName);
            string expectedHost = !string.IsNullOrEmpty(hostName)
                ? OpenPakConfig.NormaliseHost(hostName)
                : (Socket.RemoteEndPoint is IPEndPoint endpoint ? endpoint.Address.ToString() : string.Empty);

            // [OpenPak] ALPN policy. DEFAULT = http/1.1 ONLY: NEX (MK8/Splatoon 2) is PRUDP over
            // WebSocket, which REQUIRES the HTTP/1.1 Upgrade handshake. When we advertised h2 globally,
            // an HTTP/2-capable server selected h2 (server-side preference wins), the WS upgrade could
            // never happen, and the console never reached the online hall (regression, 2026-07-11).
            // So http/1.1 stays the default for everyone.
            var appProtocols = new System.Collections.Generic.List<SslApplicationProtocol>
            {
                SslApplicationProtocol.Http11,
            };

            // [OpenPak] EXCEPTION, scoped by host: NPLN (Splatoon 3) is gRPC, which MANDATES HTTP/2.
            // On those hosts we HONOR the ALPN list the game itself requested through SetNextAlpnProto
            // (h2) instead of forcing http/1.1. Without it the front end reads our HTTP/2 preface as an
            // HTTP/1.1 request and answers 404.
            //
            // The match is a substring, on purpose, because the NPLN *session* transport is a second
            // gRPC endpoint that does NOT carry an "npln" host: after matchmaking the game connects
            // straight to the session address with SNI "gs.nintendo.net". That one fell outside an
            // exact-host test, so it got http/1.1 and the gRPC server never saw a single RPC. Symptom,
            // measured: the TLS handshake completed (certificate and Finished exchanged) then nothing
            // moved, the game rebuilt the connection every ~3 s, the private match died on
            // KeepUserSession (2321-4992) and the session server's log stayed completely empty.
            //
            // Scoped by host so NEX is never affected.
            bool isNplnHost = origHost != null &&
                (origHost.Contains("npln", StringComparison.OrdinalIgnoreCase) ||
                 origHost.Contains("gs.nintendo.net", StringComparison.OrdinalIgnoreCase));

            if (isNplnHost)
            {
                var requested = ParseAlpnWire(alpnWire);
                if (requested.Count > 0)
                {
                    appProtocols = requested;
                }
            }

            var sslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = string.IsNullOrEmpty(expectedHost) ? hostName : expectedHost,
                EnabledSslProtocols = TranslateSslVersion(_sslVersion),
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                ApplicationProtocols = appProtocols,
            };
            bool pinnedHost = OpenPakNetwork.IsPinnedCaTrustedFor(expectedHost);
            if (pinnedHost)
            {
                var clientCertificate = OpenPakHttp.LoadClientCertificate(OpenPakSession.ServerKey);
                if (clientCertificate != null)
                {
                    sslOptions.ClientCertificates = [clientCertificate];
                }
            }

            if (!pinnedHost && !string.IsNullOrEmpty(expectedHost) && _ipv6PreferredHosts.ContainsKey(expectedHost))
            {
                ISocketImpl currentImpl = ((ManagedSocket)Socket).Socket;
                if (TrySwitchToIPv6(expectedHost, currentImpl, out _))
                {
                    Logger.Info?.Print(LogClass.ServiceSsl, $"[SSL] using IPv6 for {expectedHost}");
                }
            }

            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    bool certificateRejected = false;
                    ISocketImpl socketImpl = ((ManagedSocket)Socket).Socket;
                    Stream socketStream = socketImpl is DefaultSocket hostSocket
                        ? new NetworkStream(hostSocket.BaseSocket, false)
                        : new SocketImplStream(socketImpl);

                    _stream = new SslStream(socketStream, false,
                        (sender, certificate, chain, errors) =>
                        {
                            if (certificate == null)
                            {
                                certificateRejected = true;

                                return false;
                            }

                            System.Security.Cryptography.X509Certificates.X509Certificate2 cert2 =
                                certificate as System.Security.Cryptography.X509Certificates.X509Certificate2 ??
                                new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate);

                            bool accepted = OpenPakHttp.VerifyServerCertificate(expectedHost, cert2, chain, errors);
                            if (!accepted)
                            {
                                certificateRejected = true;
                            }

                            return accepted;
                        },
                        null);

                    try
                    {
                        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
                        _stream.AuthenticateAsClientAsync(sslOptions, timeout.Token).GetAwaiter().GetResult();

                        return ResultCode.Success;
                    }
                    catch (OperationCanceledException)
                    {
                        Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] handshake timed out for {expectedHost}");

                        return ResultCode.Timeout;
                    }
                    catch (AuthenticationException exception)
                    {
                        string fallbackError = null;

                        if (attempt == 0 && certificateRejected && !pinnedHost &&
                            TrySwitchToIPv6(expectedHost, socketImpl, out fallbackError))
                        {
                            _ipv6PreferredHosts.TryAdd(expectedHost, 0);
                            Logger.Info?.Print(LogClass.ServiceSsl, $"[SSL] IPv4 certificate rejected for {expectedHost}; retrying over IPv6");

                            continue;
                        }

                        if (attempt == 0 && certificateRejected && !pinnedHost && !string.IsNullOrEmpty(fallbackError))
                        {
                            Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] IPv6 fallback failed for {expectedHost}: {fallbackError}");
                        }

                        Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] handshake failed for {expectedHost}: {exception.Message}");

                        return ResultCode.ConnectionAbort;
                    }
                    catch (IOException exception)
                    {
                        if (exception.InnerException is SocketException socketException &&
                            TryTranslateWinSockError(_isBlockingSocket, (WsaError)socketException.SocketErrorCode, out ResultCode result))
                        {
                            return result;
                        }

                        Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] handshake I/O failed for {expectedHost}: {exception.Message}");

                        return ResultCode.ConnectionReset;
                    }
                    catch (SocketException exception)
                    {
                        if (TryTranslateWinSockError(_isBlockingSocket, (WsaError)exception.SocketErrorCode, out ResultCode result))
                        {
                            return result;
                        }

                        Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] handshake socket failed for {expectedHost}: {exception.Message}");

                        return ResultCode.ConnectionReset;
                    }
                    catch (Exception exception)
                    {
                        Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] handshake failed for {expectedHost}: {exception.GetType().Name}: {exception.Message}");

                        return ResultCode.ConnectionAbort;
                    }
                }

                return ResultCode.ConnectionAbort;
            }
            finally
            {
                EndSslOperation();
            }
        }

        private bool TrySwitchToIPv6(string host, ISocketImpl currentImpl, out string error)
        {
            error = string.Empty;

            if (currentImpl is not DefaultSocket hostSocket || hostSocket.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            if (string.IsNullOrEmpty(host) || IPAddress.TryParse(host, out _))
            {
                return false;
            }

            if (Socket.RemoteEndPoint is not IPEndPoint remote || remote.Port <= 0)
            {
                error = "no remote port";

                return false;
            }

            IPAddress[] addresses;
            try
            {
                addresses = Dns.GetHostAddresses(host);
            }
            catch (Exception exception)
            {
                error = exception.Message;

                return false;
            }

            foreach (IPAddress address in addresses)
            {
                if (address.AddressFamily != AddressFamily.InterNetworkV6 ||
                    address.IsIPv4MappedToIPv6 ||
                    address.IsIPv6LinkLocal ||
                    address.IsIPv6SiteLocal ||
                    address.IsIPv6Multicast ||
                    IPAddress.IsLoopback(address))
                {
                    continue;
                }

                Socket candidate = null;

                try
                {
                    candidate = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                        Blocking = true,
                    };

                    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
                    candidate.ConnectAsync(new IPEndPoint(address, remote.Port), timeout.Token).AsTask().GetAwaiter().GetResult();

                    DefaultSocket replacement = new(candidate, hostSocket.LanInterfaceId)
                    {
                        Blocking = true,
                    };

                    candidate = null;

                    try
                    {
                        _stream?.Dispose();
                    }
                    catch
                    {
                    }

                    _stream = null;
                    ((ManagedSocket)Socket).ReplaceSocket(replacement);

                    return true;
                }
                catch (Exception exception)
                {
                    error = exception.Message;
                    candidate?.Dispose();
                }
            }

            return false;
        }

        public ResultCode Peek(out int peekCount, Memory<byte> buffer)
        {
            // NOTE: We cannot support that on .NET SSL API.
            // As Nintendo's curl implementation detail check if a connection is alive via Peek, we just return that it would block to let it know that it's alive.
            peekCount = -1;

            return ResultCode.WouldBlock;
        }

        // [OpenPak] Data the TLS layer already took off the socket and decrypted: the socket
        // itself has nothing more to read, yet a read returns it at once. Asked through the
        // stream's own buffer (no public way to know it).
        private static readonly System.Reflection.FieldInfo _bufferField =
            typeof(SslStream).GetField("_buffer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private int Buffered()
        {
            try
            {
                object buffer = _bufferField?.GetValue(_stream);

                if (buffer is null)
                {
                    return 0;
                }

                System.Type type = buffer.GetType();
                int decrypted = (int)(type.GetProperty("DecryptedLength")?.GetValue(buffer) ?? 0);
                int encrypted = (int)(type.GetProperty("EncryptedLength")?.GetValue(buffer) ?? 0);

                return decrypted > 0 ? decrypted : encrypted > 0 ? 1 : 0;
            }
            catch
            {
                return 0;
            }
        }

        public int Pending()
        {
            return _stream is null ? 0 : Buffered();
        }

        private bool TryTranslateWinSockError(bool isBlocking, WsaError error, out ResultCode resultCode)
        {
            switch (error)
            {
                case WsaError.WSAETIMEDOUT:
                    resultCode = isBlocking ? ResultCode.Timeout : ResultCode.WouldBlock;
                    return true;
                case WsaError.WSAECONNABORTED:
                    resultCode = ResultCode.ConnectionAbort;
                    return true;
                case WsaError.WSAECONNRESET:
                    resultCode = ResultCode.ConnectionReset;
                    return true;
                default:
                    resultCode = ResultCode.Success;
                    return false;
            }
        }

        public ResultCode Read(out int readCount, Memory<byte> buffer)
        {
            try
            {
                if (Buffered() == 0 && !Socket.Poll(0, SelectMode.SelectRead))
                {
                    readCount = -1;

                    return ResultCode.WouldBlock;
                }
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                readCount = -1;

                return exception is SocketException socket && TryTranslateWinSockError(_isBlockingSocket, (WsaError)socket.SocketErrorCode, out ResultCode result)
                    ? result
                    : ResultCode.ConnectionReset;
            }

            if (_stream == null)
            {
                readCount = -1;

                return ResultCode.ConnectionAbort;
            }

            StartSslReadOperation();

            try
            {
                readCount = _stream.Read(buffer.Span);
            }
            catch (IOException exception)
            {
                readCount = -1;

                if (exception.InnerException is SocketException socketException)
                {
                    WsaError socketErrorCode = (WsaError)socketException.SocketErrorCode;

                    if (TryTranslateWinSockError(_isBlockingSocket, socketErrorCode, out ResultCode result))
                    {
                        return result;
                    }
                }

                return ResultCode.ConnectionReset;
            }
            catch (Exception exception) when (exception is AuthenticationException or ObjectDisposedException or InvalidOperationException or SocketException)
            {
                readCount = -1;

                return exception is SocketException socket && TryTranslateWinSockError(_isBlockingSocket, (WsaError)socket.SocketErrorCode, out ResultCode result)
                    ? result
                    : ResultCode.ConnectionReset;
            }
            finally
            {
                EndSslReadOperation();
            }

            return ResultCode.Success;
        }

        public ResultCode Write(out int writtenCount, ReadOnlyMemory<byte> buffer)
        {
            try
            {
                if (!Socket.Poll(0, SelectMode.SelectWrite))
                {
                    writtenCount = 0;

                    return ResultCode.WouldBlock;
                }
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                writtenCount = -1;

                return exception is SocketException socket && TryTranslateWinSockError(_isBlockingSocket, (WsaError)socket.SocketErrorCode, out ResultCode result)
                    ? result
                    : ResultCode.ConnectionReset;
            }

            if (_stream == null)
            {
                writtenCount = -1;

                return ResultCode.ConnectionAbort;
            }

            StartSslOperation();

            try
            {
                _stream.Write(buffer.Span);
            }
            catch (IOException exception)
            {
                writtenCount = -1;

                if (exception.InnerException is SocketException socketException)
                {
                    WsaError socketErrorCode = (WsaError)socketException.SocketErrorCode;

                    if (TryTranslateWinSockError(_isBlockingSocket, socketErrorCode, out ResultCode result))
                    {
                        return result;
                    }
                }

                return ResultCode.ConnectionReset;
            }
            catch (Exception exception) when (exception is AuthenticationException or ObjectDisposedException or InvalidOperationException or SocketException)
            {
                writtenCount = -1;

                return exception is SocketException socket && TryTranslateWinSockError(_isBlockingSocket, (WsaError)socket.SocketErrorCode, out ResultCode result)
                    ? result
                    : ResultCode.ConnectionReset;
            }
            finally
            {
                EndSslOperation();
            }

            // .NET API doesn't provide the size written, assume all written.
            writtenCount = buffer.Length;

            return ResultCode.Success;
        }

        public ResultCode GetServerCertificate(string hostname, Span<byte> certificates, out uint storageSize, out uint certificateCount)
        {
            storageSize = 0;
            certificateCount = 0;

            if (_stream?.RemoteCertificate == null)
            {
                return ResultCode.ConnectionAbort;
            }

            byte[] rawCertData = _stream.RemoteCertificate.GetRawCertData();

            storageSize = (uint)rawCertData.Length;
            certificateCount = 1;

            if (rawCertData.Length > certificates.Length)
            {
                return ResultCode.CertBufferTooSmall;
            }

            rawCertData.CopyTo(certificates);

            return ResultCode.Success;
        }

        public void Dispose()
        {
            try
            {
                _stream?.Dispose();
            }
            catch
            {
            }

            try
            {
                _bsdContext.CloseFileDescriptor(SocketFd);
            }
            catch
            {
            }
        }
    }
}
