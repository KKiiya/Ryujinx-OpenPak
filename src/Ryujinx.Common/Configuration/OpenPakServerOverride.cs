using Ryujinx.Common.Logging;
using System;
using System.IO;
using System.Net;
using System.Text.Json;

namespace Ryujinx.Common.Configuration
{
    /// <summary>
    ///
    ///
    ///
    /// </summary>
    public static class OpenPakServerOverride
    {
        private sealed class Settings
        {
            public bool Enabled { get; set; }
            public string ServerIp { get; set; } = "";
            public string NatIp { get; set; } = "";
        }

        private static string FilePath => Path.Combine(AppDataManager.BaseDirPath, "openpak_server_override.json");

        private static Settings _cache;
        private static bool _loaded;

        private static Settings CurrentSettings()
        {
            if (_loaded)
            {
                return _cache;
            }

            _loaded = true;
            _cache = new Settings();

            try
            {
                if (File.Exists(FilePath))
                {
                    _cache = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] could not read server override: {ex.Message}");
            }

            return _cache;
        }

        public static bool IsActive
        {
            get
            {
                Settings r = CurrentSettings();

                return r.Enabled && ParseAddress(r.ServerIp) is not null;
            }
        }

        public static IPAddress ServerAddress => IsActive ? ParseAddress(CurrentSettings().ServerIp) : null;

        /// <summary>
        /// </summary>
        public static IPAddress NatAddress => IsActive ? ParseAddress(CurrentSettings().NatIp) : null;

        public static bool Enabled => CurrentSettings().Enabled;
        public static string ServerIpText => CurrentSettings().ServerIp ?? "";
        public static string NatIpText => CurrentSettings().NatIp ?? "";

        /// <summary>
        ///
        /// </summary>
        public static bool IsCustomServer => CurrentSettings().Enabled;

        public static void Save(bool enabled, string serverIp, string natIp)
        {
            Settings r = new()
            {
                Enabled = enabled,
                ServerIp = (serverIp ?? "").Trim(),
                NatIp = (natIp ?? "").Trim(),
            };

            _cache = r;
            _loaded = true;

            try
            {
                File.WriteAllText(FilePath, JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true }));

                Logger.Info?.Print(LogClass.Application,
                    enabled
                        ? $"[OpenPak] network redirect ACTIVE: game -> {r.ServerIp}, NAT -> {(string.IsNullOrEmpty(r.NatIp) ? "(inchange)" : r.NatIp)}"
                        : "[OpenPak] network redirect disabled, returning to official servers");
            }
            catch (Exception ex)
            {
                Logger.Error?.Print(LogClass.Application, $"[OpenPak] server override could not be saved: {ex.Message}");
            }
        }

        /// <summary>
        /// </summary>
        private static IPAddress ParseAddress(string raw)
        {
            string s = (raw ?? "").Trim().Trim('"', '\'', '“', '”', '‘', '’');

            if (s.Length == 0)
            {
                return null;
            }

            return IPAddress.TryParse(s, out IPAddress ip) ? ip : null;
        }
    }
}
