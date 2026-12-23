using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Ava.Systems.Configuration;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.FileSystem;
using Ryujinx.HLE.HOS;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// [OpenPak] Reads the public OpenPak title catalogue once per session to identify supported
    /// NPLN titles. Cached signed patches stay available to NplnPatchCatalog in HLE; the retired
    /// service-catalog NPLN endpoints are not queried.
    /// </summary>
    public static class NplnPatchCatalogClient
    {
        private static readonly HttpClient _http = CreateClient();
        private static readonly object _lock = new();
        private static readonly Dictionary<ulong, bool> _titles = new();
        private static ulong _indexRevision;
        private static string _indexTag = "";
        private static Task _indexCheck;
        private static DateTime _indexDeadline;

        private static string CacheDirectory => Path.Combine(AppDataManager.BaseDirPath, "service-catalog-v1", "npln-patches");

        private static HttpClient CreateClient()
        {
            HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Ryujinx-OpenPak");

            return client;
        }

        /// <summary>Starts the title index check once per session (call at startup).</summary>
        public static void Start()
        {
            lock (_lock)
            {
                if (_indexCheck != null)
                {
                    return;
                }

                NplnPatchCatalog.CacheDirectory = CacheDirectory;
                _indexDeadline = DateTime.UtcNow.AddSeconds(12);
                _indexCheck = Task.Run(RefreshTitleIndexAsync);
            }
        }

        /// <summary>
        /// Keeps the game launch path unobstructed; cached verified patches apply from HLE.
        /// </summary>
        public static Task PrepareForGameAsync(ApplicationData application, VirtualFileSystem virtualFileSystem)
        {
            Start();
            return Task.CompletedTask;
        }

        private static async Task RefreshTitleIndexAsync()
        {
            try
            {
                LoadTitleIndexCache();

                using HttpRequestMessage request = new(HttpMethod.Get, OpenPakServiceCatalog.TitlesUrl);
                request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");

                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                string body = await SignedServiceCache.ReadBoundedAsync(response);
                Dictionary<ulong, bool> titles = ParseCatalogueTitles(body);
                if (titles == null)
                {
                    throw new FormatException("Invalid OpenPak title catalogue.");
                }

                lock (_lock)
                {
                    _titles.Clear();
                    foreach ((ulong title, bool enabled) in titles)
                    {
                        _titles[title] = enabled;
                    }
                }

                int enabledCount = titles.Count(entry => entry.Value);
                Logger.Info?.Print(LogClass.Application, $"[OpenPak] NPLN title support loaded from the catalogue: {enabledCount} title(s)");
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] NPLN title catalogue check failed; retaining cached titles: {ex.Message}");
            }
        }

        private static Dictionary<ulong, bool> ParseCatalogueTitles(string json)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("titles", out JsonElement entries) ||
                    entries.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                Dictionary<ulong, bool> titles = new();
                foreach (JsonElement entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (entry.TryGetProperty("console", out JsonElement console) &&
                        console.ValueKind == JsonValueKind.String &&
                        !string.Equals(console.GetString(), "Switch", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!entry.TryGetProperty("backend", out JsonElement backend) ||
                        backend.ValueKind != JsonValueKind.String ||
                        (backend.GetString() ?? string.Empty).IndexOf("NPLN", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    bool enabled = false;
                    if (entry.TryGetProperty("status", out JsonElement status) && status.ValueKind == JsonValueKind.String)
                    {
                        string value = (status.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                        enabled = value is "live" or "beta" or "alpha";
                    }

                    AddCatalogueTitles(titles, entry, enabled);
                }

                return titles;
            }
            catch
            {
                return null;
            }
        }

        private static void AddCatalogueTitles(Dictionary<ulong, bool> titles, JsonElement entry, bool enabled)
        {
            if (entry.TryGetProperty("title_id", out JsonElement single) && single.ValueKind == JsonValueKind.String)
            {
                AddCatalogueTitle(titles, single.GetString(), enabled);
            }

            if (entry.TryGetProperty("title_ids", out JsonElement ids) && ids.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement id in ids.EnumerateArray())
                {
                    if (id.ValueKind == JsonValueKind.String)
                    {
                        AddCatalogueTitle(titles, id.GetString(), enabled);
                    }
                }
            }
        }

        private static void AddCatalogueTitle(Dictionary<ulong, bool> titles, string raw, bool enabled)
        {
            string text = (raw ?? string.Empty).Trim();
            if (text.Length != 16 || !ulong.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong id))
            {
                return;
            }

            titles[id & ~0x1FFFUL] = enabled;
        }

        // Replays signed index history in revision order, so a partial list never forgets known titles.
        private static void LoadTitleIndexCache()
        {
            string directory = Path.Combine(CacheDirectory, "title-index");
            if (!Directory.Exists(directory))
            {
                return;
            }

            List<NplnTitleIndex> indexes = new();
            foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
            {
                try
                {
                    if (new FileInfo(file).Length <= NplnPatchCatalog.MaxDocumentBytes)
                    {
                        indexes.Add(NplnPatchCatalog.VerifyTitleIndex(File.ReadAllText(file), DateTimeOffset.UtcNow, allowExpired: true));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] NPLN title index cache rejected: {ex.Message}");
                }
            }

            foreach (NplnTitleIndex index in indexes.OrderBy(i => i.Revision))
            {
                RememberTitleIndex(index);
            }
        }

        private static void RememberTitleIndex(NplnTitleIndex index)
        {
            lock (_lock)
            {
                if (index.Revision < _indexRevision || (index.Revision == _indexRevision && index.ETag != _indexTag))
                {
                    throw new FormatException("Title index revision rollback or conflict rejected.");
                }

                foreach ((ulong title, bool enabled) in index.Titles)
                {
                    _titles[title] = enabled;
                }

                _indexRevision = index.Revision;
                _indexTag = index.ETag;
            }
        }

    }
}
