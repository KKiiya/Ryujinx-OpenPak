using Avalonia.Threading;
using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Common.Logging;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// Live "N players online" per game, read from the public OpenPak status endpoint.
    /// Best-effort: a failed poll keeps the previous counts instead of zeroing the UI.
    /// </summary>
    public static class OpenPakOnlineCounts
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
        private static readonly object Sync = new();
        private static readonly SemaphoreSlim RefreshGate = new(1, 1);
        private static Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);
        private static DateTimeOffset _updatedAt;
        private static Timer _timer;
        private static ApplicationLibrary _library;

        /// <summary>Players currently online for a title id, or 0 when unknown.</summary>
        public static int For(string titleIdString) => TryGetCount(titleIdString, out int count) ? count : 0;

        public static bool TryGetCount(string titleIdString, out int count)
        {
            count = 0;
            if (string.IsNullOrEmpty(titleIdString))
            {
                return false;
            }

            lock (Sync)
            {
                return _counts.TryGetValue(titleIdString.ToLowerInvariant(), out count);
            }
        }

        public static Dictionary<string, int> Snapshot()
        {
            lock (Sync)
            {
                return new Dictionary<string, int>(_counts, StringComparer.OrdinalIgnoreCase);
            }
        }

        public static DateTimeOffset LastUpdated
        {
            get
            {
                lock (Sync)
                {
                    return _updatedAt;
                }
            }
        }

        public static void Start(ApplicationLibrary library)
        {
            lock (Sync)
            {
                _library = library;
                if (_timer != null)
                {
                    return;
                }

                _timer = new Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromSeconds(1), PollInterval);
            }
        }

        public static async Task RefreshAsync()
        {
            if (!await RefreshGate.WaitAsync(0))
            {
                return;
            }

            try
            {
                using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
                http.DefaultRequestHeaders.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());

                Uri statusUri = new(new Uri(OpenPakNetworkProfile.Site()), "/api/v1/status");
                using HttpResponseMessage response = await http.GetAsync(statusUri);
                if (!response.IsSuccessStatusCode)
                {
                    return;
                }

                string json = await response.Content.ReadAsStringAsync();
                if (!TryParse(json, out Dictionary<string, int> parsed))
                {
                    return;
                }

                lock (Sync)
                {
                    _counts = parsed;
                    _updatedAt = DateTimeOffset.UtcNow;
                }

                Publish();
            }
            catch
            {
                // Offline or server down: keep the last known numbers.
            }
            finally
            {
                RefreshGate.Release();
            }
        }

        public static bool TryParse(string json, out Dictionary<string, int> counts)
        {
            counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("titles", out JsonElement titles) ||
                    titles.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                foreach (JsonElement title in titles.EnumerateArray())
                {
                    if (title.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string ns = string.Empty;
                    if (title.TryGetProperty("namespace", out JsonElement namespaceElement) &&
                        namespaceElement.ValueKind == JsonValueKind.String)
                    {
                        ns = namespaceElement.GetString() ?? string.Empty;
                    }

                    if (!string.IsNullOrEmpty(ns) &&
                        !string.Equals(ns, "switch", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!title.TryGetProperty("title_id", out JsonElement idElement) ||
                        idElement.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string id = (idElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                    if (id.Length != 16 ||
                        !ulong.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
                    {
                        continue;
                    }

                    if (!title.TryGetProperty("players", out JsonElement playersElement) ||
                        playersElement.ValueKind != JsonValueKind.Number ||
                        !playersElement.TryGetInt32(out int players) ||
                        players < 0)
                    {
                        continue;
                    }

                    counts[id] = players;
                }

                return true;
            }
            catch
            {
                counts.Clear();
                return false;
            }
        }

        private static void Publish()
        {
            ApplicationLibrary library;
            lock (Sync)
            {
                library = _library;
            }

            if (library == null)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    foreach (ApplicationData app in library.Applications.Items)
                    {
                        int count = 0;
                        if (!TryGetCount(app.IdString, out count) &&
                            !TryGetCount(app.IdBaseString, out count))
                        {
                            count = 0;
                        }

                        app.OpenPakPlayersOnline = count;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] online-count publish failed: {ex.Message}");
                }
            });
        }
    }
}
