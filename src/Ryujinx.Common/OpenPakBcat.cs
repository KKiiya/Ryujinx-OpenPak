using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace Ryujinx.Common
{
    /// <summary>Downloads BCAT delivery-cache files from the OpenPak emulator API.</summary>
    public static class OpenPakBcat
    {
        private const long MaximumTotalBytes = 64L * 1024 * 1024;

        private sealed class ManifestFile
        {
            public string Directory { get; init; } = string.Empty;
            public string Name { get; init; } = string.Empty;
            public string Url { get; init; } = string.Empty;
            public string Sha256 { get; init; } = string.Empty;
            public long Size { get; init; }
        }

        private static HttpClient Client()
        {
            HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
            return http;
        }

        public static bool ValidName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 31 || name == "." || name == "..")
            {
                return false;
            }

            foreach (char c in name)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-' && c != '.')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryParsePath(string path, out string directory, out string name)
        {
            directory = string.Empty;
            name = string.Empty;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string[] parts = path.Split('/');
            if (parts.Length != 2 || !ValidName(parts[0]) || !ValidName(parts[1]))
            {
                return false;
            }

            directory = parts[0];
            name = parts[1];
            return true;
        }

        private static bool InWindow(string validFrom, string validUntil)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(validFrom) &&
                DateTimeOffset.TryParse(validFrom, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset from) &&
                now < from)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(validUntil) &&
                DateTimeOffset.TryParse(validUntil, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset until) &&
                now >= until)
            {
                return false;
            }

            return true;
        }

        private static string ResolveUrl(string site, string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return string.Empty;
            }

            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            return site.TrimEnd('/') + (url.StartsWith('/') ? url : "/" + url);
        }

        private static bool AlreadyCurrent(string target, List<ManifestFile> files)
        {
            try
            {
                if (!Directory.Exists(target))
                {
                    return false;
                }

                foreach (ManifestFile file in files)
                {
                    string path = Path.Combine(target, file.Directory, file.Name);
                    if (!File.Exists(path))
                    {
                        return false;
                    }

                    using FileStream stream = File.OpenRead(path);
                    string hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                    if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void Clear(string target)
        {
            try
            {
                if (Directory.Exists(target))
                {
                    Directory.Delete(target, recursive: true);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Fetches the OpenPak BCAT manifest for a title and installs its files under
        /// <paramref name="seedRoot"/>/<paramref name="titleId"/>. Returns true when the local data changed.
        /// </summary>
        public static async Task<bool> SyncAsync(ulong titleId, string seedRoot, bool force = false)
        {
            string site = OpenPakEndpoint.BaseUrl();
            string title = titleId.ToString("x16");
            string target = Path.Combine(seedRoot, title);
            string manifestUrl = $"{site}/api/emulator/v1/bcat/titles/{title}";

            try
            {
                using HttpClient http = Client();
                using HttpResponseMessage response = await http.GetAsync(manifestUrl, HttpCompletionOption.ResponseContentRead);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    Clear(target);
                    return false;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return false;
                }

                string json = await response.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (!InWindow(
                    root.TryGetProperty("valid_from", out JsonElement fromElement) && fromElement.ValueKind == JsonValueKind.String ? fromElement.GetString() : string.Empty,
                    root.TryGetProperty("valid_until", out JsonElement untilElement) && untilElement.ValueKind == JsonValueKind.String ? untilElement.GetString() : string.Empty))
                {
                    Clear(target);
                    return false;
                }

                List<ManifestFile> files = [];
                if (root.TryGetProperty("files", out JsonElement fileList) && fileList.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in fileList.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string path = item.TryGetProperty("path", out JsonElement pathElement) && pathElement.ValueKind == JsonValueKind.String ? pathElement.GetString() : string.Empty;
                        if (!TryParsePath(path, out string directory, out string name))
                        {
                            Logger.Warning?.Print(LogClass.ServiceBcat, $"[OpenPak] BCAT {title}: invalid path '{path}' ignored");
                            continue;
                        }

                        string sha = item.TryGetProperty("sha256", out JsonElement shaElement) && shaElement.ValueKind == JsonValueKind.String ? shaElement.GetString() ?? string.Empty : string.Empty;
                        string url = item.TryGetProperty("url", out JsonElement urlElement) && urlElement.ValueKind == JsonValueKind.String ? urlElement.GetString() ?? string.Empty : string.Empty;
                        long size = item.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.TryGetInt64(out long value) ? value : 0;
                        if (sha.Length != 64 || string.IsNullOrEmpty(url))
                        {
                            continue;
                        }

                        files.Add(new ManifestFile
                        {
                            Directory = directory,
                            Name = name,
                            Url = ResolveUrl(site, url),
                            Sha256 = sha.ToLowerInvariant(),
                            Size = size,
                        });
                    }
                }

                bool hasMarker = File.Exists(Path.Combine(target, ".openpak"));
                if (files.Count == 0)
                {
                    if (hasMarker)
                    {
                        Clear(target);
                    }

                    return false;
                }

                if (!force && AlreadyCurrent(target, files))
                {
                    return false;
                }

                string stage = target + ".stage-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(stage);
                long total = 0;
                try
                {
                    foreach (ManifestFile file in files)
                    {
                        byte[] data;
                        Uri uri = new(file.Url);
                        using HttpClient downloadClient = Client();
                        data = await downloadClient.GetByteArrayAsync(uri);

                        total += data.Length;
                        if (total > MaximumTotalBytes)
                        {
                            throw new InvalidDataException("BCAT delivery exceeds the size limit");
                        }

                        if (file.Size > 0 && data.Length != file.Size)
                        {
                            throw new InvalidDataException($"BCAT file size mismatch for {file.Directory}/{file.Name}");
                        }

                        string hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                        if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException($"BCAT hash mismatch for {file.Directory}/{file.Name}");
                        }

                        string directory = Path.Combine(stage, file.Directory);
                        Directory.CreateDirectory(directory);
                        await File.WriteAllBytesAsync(Path.Combine(directory, file.Name), data);
                    }

                    File.WriteAllText(Path.Combine(stage, ".openpak"), title);

                    string backup = target + ".old-" + Guid.NewGuid().ToString("N");
                    bool moved = false;
                    try
                    {
                        if (Directory.Exists(target))
                        {
                            Directory.Move(target, backup);
                            moved = true;
                        }

                        Directory.Move(stage, target);
                        if (moved)
                        {
                            Directory.Delete(backup, recursive: true);
                        }
                    }
                    catch
                    {
                        if (!Directory.Exists(target) && moved && Directory.Exists(backup))
                        {
                            Directory.Move(backup, target);
                        }

                        throw;
                    }
                }
                finally
                {
                    if (Directory.Exists(stage))
                    {
                        try
                        {
                            Directory.Delete(stage, recursive: true);
                        }
                        catch
                        {
                        }
                    }
                }

                Logger.Info?.Print(LogClass.ServiceBcat, $"[OpenPak] BCAT {title}: {files.Count} file(s) delivered");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceBcat, $"[OpenPak] BCAT {title}: {ex.Message}");
                return false;
            }
        }
    }
}
