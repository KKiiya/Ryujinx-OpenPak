using Avalonia.Threading;
using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Common.Configuration;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Common
{
    public static class OpenPakServiceCatalog
    {
        // Kept for the signed NPLN patch client that still uses the old service-catalog prefix.
        public const string Canonical = "https://openpak.org/service-catalog/v1";
        public const string DefaultTitlesUrl = "https://openpak.org/api/v1/titles";
        private const int MaxBytes = 2 * 1024 * 1024;
        private const string CacheFileName = "titles.cache.json";
        private static readonly object Sync = new();
        private static readonly SemaphoreSlim RefreshLock = new(1, 1);
        private static readonly HttpClient Http = CreateHttpClient();
        private static Dictionary<string, ServiceListing> _listings = new(StringComparer.OrdinalIgnoreCase);
        private static ApplicationLibrary _library;
        private static Timer _timer;
        private static Func<bool> _visible;
        private static DateTimeOffset _nextCounts, _manualAt;
        private static bool _loadedCache;

        public static string TitlesUrl
        {
            get
            {
                try
                {
                    return new Uri(new Uri(OpenPakNetworkProfile.Site()), "/api/v1/titles").ToString();
                }
                catch
                {
                    return DefaultTitlesUrl;
                }
            }
        }

        private static string CachePath => Path.Combine(AppDataManager.BaseDirPath ?? ".", "service-catalog-v1", CacheFileName);

        private static HttpClient CreateHttpClient()
        {
            HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Ryujinx-OpenPak");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            http.DefaultRequestHeaders.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
            return http;
        }

        public static void Start(ApplicationLibrary library, Func<bool> visible = null)
        {
            if (_timer != null)
                return;

            _library = library;
            _visible = visible ?? (() => true);
            LoadCache();
            _timer = new Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
        }

        private static void LoadCache()
        {
            if (_loadedCache)
                return;

            _loadedCache = true;
            try
            {
                string path = CachePath;
                if (!File.Exists(path) || new FileInfo(path).Length > MaxBytes)
                    return;

                if (TryParseTitles(File.ReadAllText(path), out Dictionary<string, ServiceListing> parsed))
                {
                    lock (Sync)
                    {
                        _listings = parsed;
                    }
                }
            }
            catch
            {
            }
        }

        private static void SaveCache(string json)
        {
            try
            {
                string path = CachePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, json);
            }
            catch
            {
            }
        }

        private static bool HasListings()
        {
            lock (Sync)
            {
                return _listings.Count > 0;
            }
        }

        public static Dictionary<string, ServiceListing> SnapshotListings()
        {
            lock (Sync)
            {
                return new Dictionary<string, ServiceListing>(_listings, StringComparer.OrdinalIgnoreCase);
            }
        }

        public static Task RefreshNowAsync() => RefreshAsync(true);

        public static async Task<ServiceLaunchDecision> EvaluateLaunchAsync(ApplicationData application)
        {
            if (application.IsOpenPakCompatible)
                return ServiceLaunchDecision.Unmanaged;
            if (!HasListings())
                await RefreshAsync();

            ServiceListing listing;
            lock (Sync)
            {
                _listings.TryGetValue(application.IdBaseString, out listing);
            }

            if (listing == null || !listing.Enabled)
                return ServiceLaunchDecision.Unmanaged;

            return ServiceLaunchPolicy.Evaluate(true, true, listing, application.Version);
        }

        public static async Task RefreshAsync(bool manual = false)
        {
            if (_library == null)
                return;
            if (manual)
                await RefreshLock.WaitAsync();
            else if (!await RefreshLock.WaitAsync(0))
                return;

            try
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (manual)
                {
                    if (now - _manualAt < TimeSpan.FromMinutes(1))
                        return;
                    _manualAt = now;
                }

                try
                {
                    using HttpResponseMessage response = await Http.GetAsync(TitlesUrl);
                    response.EnsureSuccessStatusCode();
                    string body = await response.Content.ReadAsStringAsync();
                    if (body.Length > MaxBytes)
                        throw new InvalidDataException("Title catalog too large.");
                    if (!TryParseTitles(body, out Dictionary<string, ServiceListing> parsed))
                        throw new InvalidDataException("Invalid title catalog.");

                    lock (Sync)
                    {
                        _listings = parsed;
                    }

                    SaveCache(body);
                }
                catch
                {
                    // Keep the last known catalogue when the public endpoint is unreachable.
                }

                Dictionary<string, ServiceListing> snapshot = SnapshotListings();
                bool valid = snapshot.Count > 0;

                bool needed = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!(_visible?.Invoke() ?? true))
                        return false;

                    foreach (ApplicationData app in _library.Applications.Items)
                    {
                        if (!app.IsOpenPakCompatible && snapshot.TryGetValue(app.IdBaseString, out ServiceListing listing) && listing?.Enabled == true)
                            return true;
                    }

                    return false;
                });

                if (needed && now >= _nextCounts)
                {
                    _nextCounts = now.AddSeconds(30);
                    await OpenPakOnlineCounts.RefreshAsync();
                }

                Dictionary<string, int> counts = OpenPakOnlineCounts.Snapshot();
                bool countsFresh = OpenPakOnlineCounts.LastUpdated != default &&
                    DateTimeOffset.UtcNow - OpenPakOnlineCounts.LastUpdated <= TimeSpan.FromSeconds(60);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (ApplicationData app in _library.Applications.Items)
                    {
                        if (app.IsOpenPakCompatible)
                            continue;

                        snapshot.TryGetValue(app.IdBaseString, out ServiceListing listing);
                        int? count = countsFresh && counts.TryGetValue(app.IdBaseString, out int n) ? n : null;
                        app.ApplyServiceAvailability(listing, count, valid);
                        app.ApplyServiceRequirements(valid);
                    }
                });
            }
            catch
            {
                // Optional metadata must never block startup.
            }
            finally
            {
                RefreshLock.Release();
            }
        }

        private static bool TryParseTitles(string json, out Dictionary<string, ServiceListing> result)
        {
            result = new Dictionary<string, ServiceListing>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("titles", out JsonElement titles) ||
                    titles.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                foreach (JsonElement title in titles.EnumerateArray())
                {
                    if (title.ValueKind != JsonValueKind.Object)
                        continue;
                    if (title.TryGetProperty("console", out JsonElement consoleElement) &&
                        consoleElement.ValueKind == JsonValueKind.String &&
                        !string.Equals(consoleElement.GetString(), "Switch", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!TryGetString(title, "status", out string status))
                        continue;

                    status = status.Trim().ToLowerInvariant();
                    bool available = status is "live" or "beta" or "alpha";

                    TryGetString(title, "backend", out string protocol);
                    ServiceListing listing = new(
                        Version: string.Empty,
                        Protocol: protocol ?? string.Empty,
                        Enabled: available,
                        Policy: "any",
                        Accepted: Array.Empty<string>(),
                        Capabilities: new[] { "versions.any.v1" });

                    if (title.TryGetProperty("title_id", out JsonElement single) && single.ValueKind == JsonValueKind.String)
                        AddTitleId(result, single.GetString(), listing);
                    if (title.TryGetProperty("title_ids", out JsonElement ids) && ids.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement id in ids.EnumerateArray())
                        {
                            if (id.ValueKind == JsonValueKind.String)
                                AddTitleId(result, id.GetString(), listing);
                        }
                    }
                }

                return result.Count > 0;
            }
            catch
            {
                result.Clear();
                return false;
            }
        }

        private static void AddTitleId(Dictionary<string, ServiceListing> result, string raw, ServiceListing listing)
        {
            string text = (raw ?? string.Empty).Trim();
            if (text.Length != 16 || !ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong id))
                return;

            string baseId = (id & ~0x1FFFUL).ToString("x16", CultureInfo.InvariantCulture);
            result[baseId] = listing;
        }

        private static bool TryGetString(JsonElement element, string name, out string value)
        {
            if (element.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String)
            {
                value = property.GetString() ?? string.Empty;
                return true;
            }

            value = string.Empty;
            return false;
        }
    }
}
