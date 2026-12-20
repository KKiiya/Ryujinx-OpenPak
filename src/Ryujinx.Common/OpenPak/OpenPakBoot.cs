using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace Ryujinx.OpenPak
{
    public enum OpenPakBootResultSource
    {
        Fetched,
        Cached,
        BuiltIn,
    }

    public sealed class OpenPakBootResult
    {
        public bool Enabled { get; init; }
        public bool Online { get; init; }
        public string Website { get; init; } = string.Empty;
        public string ConsoleServer { get; init; } = string.Empty;
        public string ProfileSource { get; init; } = "built-in";
        public long ProfileVersion { get; init; }
        public string CeilingSource { get; init; } = "built-in";
        public long CeilingVersion { get; init; }
        public string Error { get; init; } = string.Empty;
    }

    public static class OpenPakBoot
    {
        private static readonly object _lock = new();
        private static bool _ran;
        private static OpenPakBootResult _result = new();
        private static string _website = string.Empty;
        private static string _savedConsoleServer = string.Empty;
        private static byte[] _caPemBytes = Array.Empty<byte>();
        private static byte[] _caDer = Array.Empty<byte>();

        public static OpenPakBootResult Run()
        {
            lock (_lock)
            {
                if (_ran)
                {
                    return _result;
                }

                _ran = true;
                OpenPakBootResult result;
                try
                {
                    result = RunCore();
                }
                catch (Exception ex)
                {
                    result = new OpenPakBootResult
                    {
                        Enabled = false,
                        Error = ex.Message,
                    };
                    Logger.Error?.Print(LogClass.Application, $"[OpenPak] Boot connection failed: {ex.Message}");
                }

                _result = result;
                return result;
            }
        }

        private static OpenPakBootResult RunCore()
        {
            string savedWebsite = OpenPakConfig.ServerJsonWebsite();
            _savedConsoleServer = OpenPakConfig.ServerJsonConsoleServer();

            string website = OpenPakConfig.NormaliseSite(Environment.GetEnvironmentVariable("OPENPAK_WEBSITE"));
            if (string.IsNullOrEmpty(website))
            {
                website = savedWebsite;
            }

            bool firstConnect = string.IsNullOrEmpty(website);
            if (firstConnect)
            {
                website = OpenPakConfig.DefaultSite;
            }

            _website = website;
            OpenPakNetworkProfile.SetSite(website);

            var start = System.Diagnostics.Stopwatch.StartNew();
            OpenPakNetworkProfileResult fetched = OpenPakNetworkProfile.Fetch(OpenPakConfig.PlatformName);
            start.Stop();
            OpenPakCeilingData ceiling = OpenPakCeiling.Current;

            string consoleServer = Environment.GetEnvironmentVariable("OPENPAK_SERVER")?.Trim();
            if (string.IsNullOrEmpty(consoleServer))
            {
                consoleServer = !string.IsNullOrEmpty(fetched.Profile.ServerAddress)
                    ? fetched.Profile.ServerAddress
                    : _savedConsoleServer;
            }

            byte[] pemBytes = OpenPakConfig.ReadBytes(OpenPakConfig.CaPath);
            bool pinned = fetched.Source != OpenPakProfileSource.BuiltIn &&
                          !string.IsNullOrEmpty(fetched.Profile.CaSha256) &&
                          OpenPakNetworkProfile.CaMatchesPin(Encoding.UTF8.GetString(pemBytes), fetched.Profile.CaSha256);

            bool enabled = false;
            string error = fetched.Error;
            if (fetched.Source == OpenPakProfileSource.BuiltIn || !pinned)
            {
                error = string.IsNullOrEmpty(error)
                    ? $"{website} handed out no certificate authority this build could check"
                    : error;
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Not connected to {website}: {error}; the console stays offline");
            }
            else if (string.IsNullOrEmpty(consoleServer))
            {
                error = "no console server address";
                Logger.Warning?.Print(LogClass.Application, "[OpenPak] Not connected: no console server address");
            }
            else
            {
                enabled = true;
                _caPemBytes = pemBytes;
                _caDer = PemToDer(Encoding.UTF8.GetString(pemBytes)) ?? Array.Empty<byte>();
                if (firstConnect || _savedConsoleServer != consoleServer || savedWebsite != website)
                {
                    if (!OpenPakConfig.WriteServerJson(website, consoleServer))
                    {
                        Logger.Warning?.Print(LogClass.Application, "[OpenPak] Could not write server.json");
                    }
                }

                OpenPakSession.Configure(consoleServer, fetched.Profile.HttpsPort, OpenPakConfig.CaPath);
                OpenPakSession.StartHeartbeat();
            }

            OpenPakNetworkProfile.StartWatching(OpenPakConfig.PlatformName);

            OpenPakBootResult boot = new()
            {
                Enabled = enabled,
                Online = fetched.Confirmed,
                Website = website,
                ConsoleServer = consoleServer ?? string.Empty,
                ProfileSource = OpenPakNetworkProfile.SourceName(fetched.Source),
                ProfileVersion = fetched.Profile.Version,
                CeilingSource = OpenPakCeiling.SourceName(ceiling.Version == 0 ? OpenPakCeilingSource.BuiltIn : OpenPakCeilingSource.Cached),
                CeilingVersion = ceiling.Version,
                Error = error ?? string.Empty,
            };

            Logger.Info?.Print(LogClass.Application,
                $"[OpenPak] Boot connection: {(enabled ? "on" : "off")} ({(boot.Online ? "online" : "offline")}, {start.ElapsedMilliseconds} ms), " +
                $"profile {boot.ProfileSource} v{boot.ProfileVersion}, ceiling {boot.CeilingSource} v{boot.CeilingVersion}, " +
                $"console server {(string.IsNullOrEmpty(consoleServer) ? "none" : consoleServer)}");
            return boot;
        }

        public static OpenPakBootResult Last
        {
            get
            {
                lock (_lock)
                {
                    return _result;
                }
            }
        }

        public static void Stop()
        {
            if (Last.Enabled)
            {
                OpenPakSession.GoOffline();
            }
        }

        public static byte[] PemToDer(string pem)
        {
            if (string.IsNullOrEmpty(pem))
            {
                return null;
            }

            try
            {
                using X509Certificate2 collection = X509Certificate2.CreateFromPem(pem);
                return collection.RawData;
            }
            catch
            {
                return null;
            }
        }
    }

    public static class OpenPakNetwork
    {
        public static bool Enabled => OpenPakBoot.Last.Enabled;

        public static string ConsoleServer()
        {
            OpenPakBootResult last = OpenPakBoot.Last;
            return last.Enabled ? last.ConsoleServer : string.Empty;
        }

        public static OpenPakGuestName ResolveGuestName(string host)
        {
            return OpenPakNetworkProfile.ClassifyGuestName(host, OpenPakConfig.PlatformName, ConsoleServer());
        }

        public static string RedirectFor(string host)
        {
            return OpenPakNetworkProfile.RedirectFor(host, ConsoleServer());
        }

        public static string CaPath => OpenPakConfig.CaPath;

        public static byte[] CaPemBytes
        {
            get
            {
                OpenPakBootResult last = OpenPakBoot.Last;
                return last.Enabled ? _BootCaPem() : Array.Empty<byte>();
            }
        }

        private static byte[] _BootCaPem()
        {
            // Boot keeps the verified PEM loaded in its closure; read the pinned file as fallback.
            byte[] bytes = OpenPakConfig.ReadBytes(OpenPakConfig.CaPath);
            return bytes;
        }

        public static string CaPem => Encoding.UTF8.GetString(CaPemBytes);

        public static byte[] CaDer
        {
            get
            {
                if (!Enabled)
                {
                    return Array.Empty<byte>();
                }

                OpenPakBootResult saved = OpenPakBoot.Last;
                byte[] fromDisk = OpenPakBoot.PemToDer(CaPem);
                return fromDisk ?? Array.Empty<byte>();
            }
        }

        public static bool IsPinnedCaTrustedFor(string name)
        {
            if (!Enabled)
            {
                return false;
            }

            string host = OpenPakConfig.NormaliseHost(name);
            string server = OpenPakConfig.NormaliseHost(ConsoleServer());
            if (!string.IsNullOrEmpty(server) && host == server)
            {
                return true;
            }

            OpenPakGuestName decision = ResolveGuestName(host);
            return decision.Kind == OpenPakGuestNameKind.Redirect;
        }
    }
}
