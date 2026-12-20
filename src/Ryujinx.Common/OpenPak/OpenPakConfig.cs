using Ryujinx.Common;
using Ryujinx.Common.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Ryujinx.OpenPak
{
    /// <summary>Files, client identity and the active firmware user for the OpenPak client.</summary>
    public static class OpenPakConfig
    {
        public const string DefaultSite = "https://openpak.org";
        public const string PlatformName = "switch";
        public const string ClientName = "ryujinx-openpak";

        private static readonly object _lock = new();
        private static Func<string> _profileSource;
        private static string _activeProfileOverride = string.Empty;

        public static string DataDir
        {
            get
            {
                string baseDir = AppDataManager.BaseDirPath ?? AppContext.BaseDirectory;
                return Path.Combine(baseDir, "openpak");
            }
        }

        public static string CacheDir
        {
            get
            {
                string baseDir = AppDataManager.BaseDirPath ?? AppContext.BaseDirectory;
                return Path.Combine(baseDir, "cache", "openpak");
            }
        }

        public static string ServerJsonPath => Path.Combine(DataDir, "server.json");
        public static string CaPath => Path.Combine(DataDir, "ca.pem");
        public static string NetworkProfilePath => Path.Combine(DataDir, "network-profile.json");
        public static string CeilingPath => Path.Combine(DataDir, "network-ceiling.json");
        public static string CeilingVersionPath => Path.Combine(DataDir, "network-ceiling-version");
        public static string AccountPath => Path.Combine(DataDir, "account.json");

        public static void SetProfileSource(Func<string> source)
        {
            lock (_lock)
            {
                _profileSource = source;
            }
        }

        public static void SetActiveProfile(string uid)
        {
            lock (_lock)
            {
                _activeProfileOverride = uid ?? string.Empty;
            }
        }

        public static string ProfileId()
        {
            Func<string> source;
            string active;
            lock (_lock)
            {
                source = _profileSource;
                active = _activeProfileOverride;
            }

            if (!string.IsNullOrEmpty(active))
            {
                return active;
            }

            try
            {
                return source?.Invoke() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public static string OsName()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return "windows";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return "macos";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return "linux";
            }

            return "unknown";
        }

        public static string ClientHeader()
        {
            string version;
            try
            {
                version = ReleaseInformation.Version;
            }
            catch
            {
                version = "unknown";
            }

            if (string.IsNullOrWhiteSpace(version))
            {
                version = "unknown";
            }

            return $"{ClientName}/{version} ({OsName()})";
        }

        public static void CreateParentDirs(string path)
        {
            string parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
        }

        public static string ReadFile(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public static byte[] ReadBytes(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();
            }
            catch
            {
                return Array.Empty<byte>();
            }
        }

        public static bool WriteFile(string path, string contents)
        {
            try
            {
                CreateParentDirs(path);
                File.WriteAllText(path, contents, new UTF8Encoding(false));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool WriteAtomically(string path, string contents)
        {
            try
            {
                CreateParentDirs(path);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, contents, new UTF8Encoding(false));
                RestrictFile(tmp);
                File.Move(tmp, path, overwrite: true);
                RestrictFile(path);
                return true;
            }
            catch
            {
                try
                {
                    File.Delete(path + ".tmp");
                }
                catch
                {
                }

                return false;
            }
        }

        public static bool WriteAtomically(string path, byte[] contents)
        {
            try
            {
                CreateParentDirs(path);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, contents);
                RestrictFile(tmp);
                File.Move(tmp, path, overwrite: true);
                RestrictFile(path);
                return true;
            }
            catch
            {
                try
                {
                    File.Delete(path + ".tmp");
                }
                catch
                {
                }

                return false;
            }
        }

        public static void RestrictFile(string path)
        {
            try
            {
                if (!OperatingSystem.IsWindows() && File.Exists(path))
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch
            {
            }
        }

        public static string NormaliseHost(string host)
        {
            if (host == null)
            {
                return string.Empty;
            }

            return host.Trim().TrimEnd('.').ToLowerInvariant();
        }

        public static string ServerKeyOf(string host, int port)
        {
            string key = $"{host}-{port}";
            StringBuilder builder = new(key.Length);
            foreach (char c in key)
            {
                builder.Append(c is ':' or '/' or '\\' ? '-' : c);
            }

            return builder.ToString();
        }

        public static string DevicePemPath(string serverKey) => Path.Combine(DataDir, $"device-{serverKey}.pem");
        public static string DeviceKeyPath(string serverKey) => Path.Combine(DataDir, $"device-{serverKey}.key");
        public static string DeviceAccountPath(string serverKey, string uid) => Path.Combine(DataDir, $"device-{serverKey}-{uid}.json");
        public static string PennePath(string serverKey, string uid) => Path.Combine(DataDir, $"penne-{serverKey}-{uid}.json");

        public static string ServerJsonWebsite()
        {
            string text = ReadFile(ServerJsonPath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("website", out JsonElement website) && website.ValueKind == JsonValueKind.String)
                {
                    return NormaliseSite(website.GetString());
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        public static string ServerJsonConsoleServer()
        {
            string text = ReadFile(ServerJsonPath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("console_server", out JsonElement server) && server.ValueKind == JsonValueKind.String)
                {
                    return (server.GetString() ?? string.Empty).Trim();
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        public static bool WriteServerJson(string website, string consoleServer)
        {
            string json = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["website"] = website,
                ["console_server"] = consoleServer ?? string.Empty,
            }, new JsonSerializerOptions { WriteIndented = true });
            return WriteAtomically(ServerJsonPath, json);
        }

        public static string NormaliseSite(string website)
        {
            string text = (website ?? string.Empty).Trim().Trim('"', '\'');
            while (text.EndsWith('/'))
            {
                text = text[..^1];
            }

            if (text.Length == 0)
            {
                return string.Empty;
            }

            if (!text.Contains("://", StringComparison.Ordinal))
            {
                text = "https://" + text;
            }

            if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            string authority = text["https://".Length..];
            if (authority.Length == 0 || authority.IndexOfAny(['/', '?', '#', '@', ' ']) >= 0)
            {
                return string.Empty;
            }

            return text;
        }
    }
}
