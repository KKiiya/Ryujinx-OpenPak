using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Ryujinx.OpenPak
{
    public sealed class OpenPakService
    {
        public string Id { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
    }

    public readonly record struct OpenPakOverride(string Name, string Address);

    public sealed class OpenPakNetworkProfileData
    {
        public long Version { get; set; }
        public long GeneratedAt { get; set; }
        public string Platform { get; set; } = string.Empty;
        public string ServerAddress { get; set; } = string.Empty;
        public int HttpsPort { get; set; } = 443;
        public int HttpPort { get; set; } = 80;
        public string CaUrl { get; set; } = string.Empty;
        public string CaSha256 { get; set; } = string.Empty;
        public long CaNotAfter { get; set; }
        public List<string> Suffixes { get; set; } = [];
        public List<string> Exact { get; set; } = [];
        public List<string> Never { get; set; } = [];
        public List<OpenPakOverride> Overrides { get; set; } = [];
        public List<OpenPakService> Services { get; set; } = [];
        public long RecheckAfter { get; set; } = 21600;
    }

    public enum OpenPakProfileSource
    {
        Fetched,
        Cached,
        BuiltIn,
    }

    public sealed class OpenPakNetworkProfileResult
    {
        public bool Ok { get; init; } = true;
        public OpenPakProfileSource Source { get; init; } = OpenPakProfileSource.BuiltIn;
        public bool Confirmed { get; init; }
        public OpenPakNetworkProfileData Profile { get; init; } = new();
        public string Error { get; init; } = string.Empty;
    }

    public enum OpenPakGuestNameKind
    {
        Direct,
        Redirect,
        Blocked,
    }

    public readonly record struct OpenPakGuestName(OpenPakGuestNameKind Kind, string Address);

    public static class OpenPakNetworkProfile
    {
        private static readonly object _appliedMutex = new();
        private static OpenPakNetworkProfileResult _applied;
        private static readonly object _siteMutex = new();
        private static string _site = OpenPakConfig.DefaultSite;

        private static readonly object _watchMutex = new();
        private static bool _watching;
        private static string _watchPlatform = string.Empty;
        private static Timer _recheckTimer;
        private static Action _notifier;
        private static string _digestInUse = string.Empty;
        private static string _announced = string.Empty;

        public static string Site()
        {
            lock (_siteMutex)
            {
                return _site;
            }
        }

        public static void SetSite(string site)
        {
            lock (_siteMutex)
            {
                _site = string.IsNullOrWhiteSpace(site) ? OpenPakConfig.DefaultSite : site;
            }
        }

        public static void StartWatching(string platform)
        {
            lock (_watchMutex)
            {
                _watchPlatform = platform;
                if (_watching)
                {
                    return;
                }

                _watching = true;
                ScheduleRecheck(GetInitialDelaySeconds());
            }
        }

        public static void RecheckSoon()
        {
            lock (_watchMutex)
            {
                if (!_watching)
                {
                    return;
                }

                _recheckTimer?.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            }
        }

        public static void SetChangeNotifier(Action notifier)
        {
            lock (_watchMutex)
            {
                _notifier = notifier;
            }
        }

        private static int GetInitialDelaySeconds()
        {
            long jitter = Random.Shared.NextInt64(-10, 11);
            return (int)Math.Clamp(21600 + jitter * 216, 60, 86400);
        }

        private static void ScheduleRecheck(int seconds)
        {
            _recheckTimer ??= new Timer(_ => OnRecheck(), null, Timeout.Infinite, Timeout.Infinite);
            _recheckTimer.Change(TimeSpan.FromSeconds(Math.Max(1, seconds)), Timeout.InfiniteTimeSpan);
        }

        private static void OnRecheck()
        {
            string platform;
            lock (_watchMutex)
            {
                platform = _watchPlatform;
            }

            try
            {
                OpenPakCeiling.Refresh();
                OpenPakNetworkProfileResult fresh = Fetch(platform, apply: false);
                string digest = OpenPakCeiling.EffectiveDigest(fresh.Profile);

                bool announce = false;
                Action notifier = null;
                lock (_watchMutex)
                {
                    if (!string.IsNullOrEmpty(digest) && digest != _digestInUse && digest != _announced)
                    {
                        _announced = digest;
                        announce = true;
                        notifier = _notifier;
                    }
                }

                if (announce)
                {
                    Logger.Info?.Print(LogClass.Application, $"[OpenPak] network profile: the redirects for {platform} changed; a restart applies them");
                    notifier?.Invoke();
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] network profile re-check failed: {ex.Message}");
            }

            lock (_watchMutex)
            {
                if (_watching)
                {
                    ScheduleRecheck(GetInitialDelaySeconds());
                }
            }
        }

        private static bool IsLiteralAddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return false;
            }

            return System.Net.IPAddress.TryParse(address, out System.Net.IPAddress parsed) &&
                   (parsed.AddressFamily == AddressFamily.InterNetwork || parsed.AddressFamily == AddressFamily.InterNetworkV6);
        }

        private static bool IsLoopbackOrLinkLocal(string address)
        {
            if (!System.Net.IPAddress.TryParse(address, out System.Net.IPAddress parsed))
            {
                return true;
            }

            if (parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] bytes = parsed.GetAddressBytes();
                return bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254) || bytes[0] == 0 || bytes.All(b => b == 255);
            }

            if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] bytes = parsed.GetAddressBytes();
                bool zeroPrefix = bytes.Take(15).All(b => b == 0);
                if (zeroPrefix && (bytes[15] == 0 || bytes[15] == 1))
                {
                    return true;
                }

                return bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80;
            }

            return true;
        }

        private static string Lower(string value) => (value ?? string.Empty).ToLowerInvariant();

        private static bool Matches(string host, string pattern)
        {
            string h = Lower(OpenPakConfig.NormaliseHost(host));
            string p = Lower(pattern);
            if (p.Length == 0)
            {
                return false;
            }

            if (p[0] == '.')
            {
                return h.Length > p.Length && h.EndsWith(p, StringComparison.Ordinal);
            }

            return h == p;
        }

        private static bool TrySplitHttpsUrl(string url, out string origin, out string path)
        {
            origin = string.Empty;
            path = string.Empty;
            if (string.IsNullOrEmpty(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int slash = url.IndexOf('/', 8);
            origin = slash < 0 ? url : url[..slash];
            path = slash < 0 ? "/" : url[slash..];
            return origin.Length > 8;
        }

        public static OpenPakNetworkProfileData Parse(string json, out string error)
        {
            error = string.Empty;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = "profile is not an object";
                    return null;
                }

                OpenPakNetworkProfileData profile = new()
                {
                    Platform = GetString(root, "platform"),
                    Version = GetLong(root, "version", 0),
                    GeneratedAt = GetLong(root, "generated_at", 0),
                };

                if (root.TryGetProperty("server", out JsonElement server) && server.ValueKind == JsonValueKind.Object)
                {
                    profile.ServerAddress = GetString(server, "address");
                    profile.HttpsPort = (int)GetLong(server, "https_port", 443);
                    profile.HttpPort = (int)GetLong(server, "http_port", 80);
                }

                if (root.TryGetProperty("ca", out JsonElement ca) && ca.ValueKind == JsonValueKind.Object)
                {
                    profile.CaUrl = GetString(ca, "url");
                    profile.CaSha256 = Lower(GetString(ca, "sha256"));
                    profile.CaNotAfter = GetLong(ca, "not_after", 0);
                }

                if (root.TryGetProperty("redirect", out JsonElement redirect) && redirect.ValueKind == JsonValueKind.Object)
                {
                    if (redirect.TryGetProperty("suffixes", out JsonElement suffixes) && suffixes.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in suffixes.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                profile.Suffixes.Add(item.GetString());
                            }
                        }
                    }

                    if (redirect.TryGetProperty("exact", out JsonElement exact) && exact.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in exact.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                profile.Exact.Add(item.GetString());
                            }
                        }
                    }

                    if (redirect.TryGetProperty("never", out JsonElement never) && never.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in never.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                profile.Never.Add(item.GetString());
                            }
                        }
                    }

                    if (redirect.TryGetProperty("overrides", out JsonElement overrides) && overrides.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty item in overrides.EnumerateObject())
                        {
                            if (item.Value.ValueKind == JsonValueKind.String)
                            {
                                profile.Overrides.Add(new OpenPakOverride(item.Name, item.Value.GetString()));
                            }
                        }
                    }
                }

                if (root.TryGetProperty("services", out JsonElement services) && services.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in services.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            profile.Services.Add(new OpenPakService
                            {
                                Id = GetString(item, "id"),
                                Url = GetString(item, "url"),
                            });
                        }
                    }
                }

                profile.RecheckAfter = GetLong(root, "recheck_after", 21600);
                return profile;
            }
            catch (Exception ex)
            {
                error = $"unparseable profile body: {ex.Message}";
                return null;
            }
        }

        private static string GetString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;
        }

        private static long GetLong(JsonElement element, string name, long fallback)
        {
            return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number)
                ? number
                : fallback;
        }

        public static string Validate(OpenPakNetworkProfileData profile, string expectedPlatform)
        {
            if (!string.IsNullOrEmpty(expectedPlatform) && !string.IsNullOrEmpty(profile.Platform) && profile.Platform != expectedPlatform)
            {
                return $"profile is for platform {profile.Platform}, not {expectedPlatform}";
            }

            if (!IsLiteralAddress(profile.ServerAddress))
            {
                return "server.address is not a literal IP address";
            }

            if (IsLoopbackOrLinkLocal(profile.ServerAddress))
            {
                return "server.address is a loopback or link-local address";
            }

            foreach (OpenPakOverride entry in profile.Overrides)
            {
                if (!IsLiteralAddress(entry.Address) || IsLoopbackOrLinkLocal(entry.Address))
                {
                    return $"override {entry.Name} does not name a usable literal address";
                }
            }

            if (!string.IsNullOrEmpty(profile.CaUrl))
            {
                if (!TrySplitHttpsUrl(profile.CaUrl, out _, out _))
                {
                    return "ca.url is not an https:// address";
                }

                if (profile.CaSha256.Length != 64 || profile.CaSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                {
                    return "ca.sha256 is not a SHA-256 digest";
                }
            }

            return null;
        }

        public static string SourceName(OpenPakProfileSource source)
        {
            return source switch
            {
                OpenPakProfileSource.Fetched => "fetched",
                OpenPakProfileSource.Cached => "cached",
                _ => "built-in",
            };
        }

        public static OpenPakNetworkProfileData BuiltIn(string platform)
        {
            OpenPakNetworkProfileData profile = new() { Platform = platform };
            if (platform == "switch")
            {
                profile.Suffixes = [".nintendo.net", ".nintendo.com", ".nintendo.co.jp", ".nintendowifi.net", ".nintendo-europe.com"];
                profile.Overrides.Add(new OpenPakOverride("nncs2-lp1.n.n.srv.nintendo.net", "145.241.228.207"));
            }
            else
            {
                profile.Suffixes = [".nintendowifi.net", ".gamespy.com", ".nintendo.net", ".openpak.org"];
            }

            OpenPakCeiling.FilterToCeiling(profile, OpenPakCeiling.Current.FamiliesFor(platform), log: false);
            return profile;
        }

        private static bool ReadStored(out string body, out string etag)
        {
            body = null;
            etag = string.Empty;
            string text = OpenPakConfig.ReadFile(OpenPakConfig.NetworkProfilePath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("profile", out JsonElement profile) ||
                    profile.ValueKind != JsonValueKind.Object)
                {
                    Logger.Warning?.Print(LogClass.Application, "[OpenPak] network profile: the stored copy is unreadable");
                    return false;
                }

                body = profile.GetRawText();
                etag = doc.RootElement.TryGetProperty("etag", out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : string.Empty;
                return true;
            }
            catch
            {
                Logger.Warning?.Print(LogClass.Application, "[OpenPak] network profile: the stored copy is unreadable");
                return false;
            }
        }

        public static OpenPakNetworkProfileData LoadStored(string platform, out string etag)
        {
            etag = string.Empty;
            if (!ReadStored(out string body, out etag))
            {
                return null;
            }

            OpenPakNetworkProfileData parsed = Parse(body, out string error);
            if (parsed == null)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] network profile: stored copy unreadable: {error}");
                return null;
            }

            string invalid = Validate(parsed, platform);
            if (invalid != null)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] network profile: stored copy rejected: {invalid}");
                return null;
            }

            OpenPakCeiling.FilterToCeiling(parsed, OpenPakCeiling.Current.FamiliesFor(platform));
            return parsed;
        }

        public static bool StoreRaw(string body, string etag)
        {
            try
            {
                using JsonDocument parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                string json = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["etag"] = etag ?? string.Empty,
                    ["profile"] = parsed.RootElement.Clone(),
                }, new JsonSerializerOptions { WriteIndented = true });
                if (!OpenPakConfig.WriteAtomically(OpenPakConfig.NetworkProfilePath, json))
                {
                    Logger.Warning?.Print(LogClass.Application, "[OpenPak] network profile: could not store the profile");
                    return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool CaMatchesPin(string pem, string sha256Hex)
        {
            if (string.IsNullOrEmpty(pem))
            {
                return false;
            }

            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pem))).ToLowerInvariant();
            return digest == Lower(sha256Hex);
        }

        public static bool EnsureCA(OpenPakNetworkProfileData profile)
        {
            if (string.IsNullOrEmpty(profile.CaUrl))
            {
                return true;
            }

            byte[] existing = OpenPakConfig.ReadBytes(OpenPakConfig.CaPath);
            if (existing.Length > 0 && CaMatchesPin(Encoding.UTF8.GetString(existing), profile.CaSha256))
            {
                return true;
            }

            if (!TrySplitHttpsUrl(profile.CaUrl, out string origin, out string path))
            {
                Logger.Warning?.Print(LogClass.Application, "[OpenPak] network profile: the CA address is not https");
                return false;
            }

            try
            {
                using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(5) };
                using HttpRequestMessage request = new(HttpMethod.Get, origin + path);
                request.Headers.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
                using HttpResponseMessage response = client.Send(request);
                if (!response.IsSuccessStatusCode)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] network profile: could not download the CA from {profile.CaUrl}");
                    return false;
                }

                byte[] bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                string pem = Encoding.UTF8.GetString(bytes);
                if (!CaMatchesPin(pem, profile.CaSha256))
                {
                    string digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    Logger.Warning?.Print(LogClass.Application,
                        $"[OpenPak] network profile {profile.Version}: CA digest mismatch ({digest} != {profile.CaSha256}); not trusted");
                    return false;
                }

                if (!OpenPakConfig.WriteAtomically(OpenPakConfig.CaPath, bytes))
                {
                    Logger.Warning?.Print(LogClass.Application, "[OpenPak] network profile: could not write ca.pem");
                    return false;
                }

                Logger.Info?.Print(LogClass.Application, $"[OpenPak] Pinned the console-facing CA from network profile {profile.Version}");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] network profile: CA download failed: {ex.Message}");
                return false;
            }
        }

        private readonly record struct FetchReply(int Status, string Body, string ETag);

        private static FetchReply GetProfile(string platform, string etag)
        {
            try
            {
                using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(2) };
                using HttpRequestMessage request = new(HttpMethod.Get, $"{Site()}/api/v1/network/profile?platform={platform}");
                request.Headers.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
                if (!string.IsNullOrEmpty(etag))
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }

                using HttpResponseMessage response = client.Send(request);
                string body = response.IsSuccessStatusCode ? response.Content.ReadAsStringAsync().GetAwaiter().GetResult() : string.Empty;
                string replyEtag = response.Headers.TryGetValues("ETag", out IEnumerable<string> etags) ? etags.FirstOrDefault() ?? string.Empty : string.Empty;
                return new FetchReply((int)response.StatusCode, body, replyEtag);
            }
            catch
            {
                return new FetchReply(0, string.Empty, string.Empty);
            }
        }

        private static OpenPakNetworkProfileData Accept(string platform, FetchReply fetch, string etagSent, out string error)
        {
            error = string.Empty;
            OpenPakNetworkProfileData fetched = Parse(fetch.Body, out error);
            if (fetched == null)
            {
                return null;
            }

            string invalid = Validate(fetched, platform);
            if (invalid != null)
            {
                error = invalid;
                return null;
            }

            if (!EnsureCA(fetched))
            {
                error = "the CA did not match the digest the profile published";
                return null;
            }

            StoreRaw(fetch.Body, string.IsNullOrEmpty(fetch.ETag) ? etagSent : fetch.ETag);
            return fetched;
        }

        public static OpenPakNetworkProfileResult DecideFetched(string platform, int status, string body, string etag, string etagSent)
        {
            return Finish(platform, new FetchReply(status, body, etag), etagSent);
        }

        private static OpenPakNetworkProfileResult Finish(string platform, FetchReply fetch, string etagSent)
        {
            OpenPakNetworkProfileData stored = LoadStored(platform, out _);
            OpenPakNetworkProfileResult output = new()
            {
                Ok = true,
                Profile = stored ?? BuiltIn(platform),
                Source = stored != null ? OpenPakProfileSource.Cached : OpenPakProfileSource.BuiltIn,
            };

            if (fetch.Status == 0)
            {
                return new OpenPakNetworkProfileResult
                {
                    Ok = true,
                    Profile = output.Profile,
                    Source = output.Source,
                    Error = $"no answer from {Site()}",
                };
            }

            if (fetch.Status == 304)
            {
                return new OpenPakNetworkProfileResult
                {
                    Ok = true,
                    Profile = output.Profile,
                    Source = output.Source,
                    Confirmed = stored != null,
                    Error = stored == null ? "server says the profile is unchanged, but nothing is stored" : string.Empty,
                };
            }

            if (fetch.Status != 200)
            {
                return new OpenPakNetworkProfileResult
                {
                    Ok = true,
                    Profile = output.Profile,
                    Source = output.Source,
                    Error = $"HTTP {fetch.Status}",
                };
            }

            OpenPakNetworkProfileData fetched = Accept(platform, fetch, etagSent, out string error);
            if (fetched == null)
            {
                return new OpenPakNetworkProfileResult
                {
                    Ok = true,
                    Profile = output.Profile,
                    Source = output.Source,
                    Error = error,
                };
            }

            OpenPakCeiling.FilterToCeiling(fetched, OpenPakCeiling.Current.FamiliesFor(platform));
            return new OpenPakNetworkProfileResult
            {
                Ok = true,
                Profile = fetched,
                Source = OpenPakProfileSource.Fetched,
                Confirmed = true,
            };
        }

        public static OpenPakNetworkProfileResult Fetch(string platform, bool apply = true)
        {
            return FetchWithCeiling(platform, conditional: true, apply);
        }

        public static OpenPakNetworkProfileResult Refresh(string platform, bool apply = true)
        {
            return FetchWithCeiling(platform, conditional: false, apply);
        }

        private static OpenPakNetworkProfileResult FetchWithCeiling(string platform, bool conditional, bool apply)
        {
            string fetchedEnvelope = OpenPakCeiling.FetchEnvelope();
            OpenPakCeiling.Load(fetchedEnvelope);

            string etag = string.Empty;
            if (conditional && ReadStored(out string storedBody, out string storedEtag))
            {
                OpenPakNetworkProfileData parsed = Parse(storedBody, out _);
                if (parsed != null && Validate(parsed, platform) == null)
                {
                    etag = storedEtag;
                }
            }

            FetchReply fetch = GetProfile(platform, etag);
            OpenPakNetworkProfileResult result = Finish(platform, fetch, etag);
            if (apply)
            {
                Apply(result);
            }

            Logger.Info?.Print(LogClass.Application,
                $"[OpenPak] network profile: fetched platform {platform} -> {SourceName(result.Source)} source, version {result.Profile.Version}" +
                (fetch.Status == 304 && result.Confirmed ? " (unchanged, 304)" : string.Empty) +
                (string.IsNullOrEmpty(result.Error) ? string.Empty : $" ({result.Error})"));
            return result;
        }

        public static void Apply(OpenPakNetworkProfileResult applied)
        {
            lock (_appliedMutex)
            {
                _applied = applied;
            }

            string digest = OpenPakCeiling.EffectiveDigest(applied.Profile);
            lock (_watchMutex)
            {
                _digestInUse = digest;
            }
        }

        public static bool Loaded
        {
            get
            {
                lock (_appliedMutex)
                {
                    return _applied != null && _applied.Source != OpenPakProfileSource.BuiltIn;
                }
            }
        }

        public static string DigestInUse
        {
            get
            {
                lock (_watchMutex)
                {
                    return _digestInUse;
                }
            }
        }

        public static void SetDigestInUse(string digest)
        {
            lock (_watchMutex)
            {
                _digestInUse = digest ?? string.Empty;
            }
        }

        public static string RedirectFor(string host, string serverAddress)
        {
            OpenPakNetworkProfileResult applied;
            lock (_appliedMutex)
            {
                applied = _applied;
            }

            if (applied == null)
            {
                return null;
            }

            string name = OpenPakConfig.NormaliseHost(host);
            foreach (string never in applied.Profile.Never)
            {
                if (Matches(name, never))
                {
                    return null;
                }
            }

            foreach (OpenPakOverride entry in applied.Profile.Overrides)
            {
                if (Matches(name, entry.Name))
                {
                    return entry.Address;
                }
            }

            string server = string.IsNullOrEmpty(applied.Profile.ServerAddress) ? serverAddress : applied.Profile.ServerAddress;
            foreach (string exact in applied.Profile.Exact)
            {
                if (Matches(name, exact))
                {
                    return server;
                }
            }

            foreach (string suffix in applied.Profile.Suffixes)
            {
                if (Matches(name, suffix))
                {
                    return server;
                }
            }

            return null;
        }

        public static bool IsNever(string host)
        {
            OpenPakNetworkProfileResult applied;
            lock (_appliedMutex)
            {
                applied = _applied;
            }

            if (applied == null)
            {
                return false;
            }

            string name = OpenPakConfig.NormaliseHost(host);
            return applied.Profile.Never.Any(never => Matches(name, never));
        }

        public static OpenPakGuestName ClassifyGuestName(string host, string platform, string serverAddress)
        {
            string name = OpenPakConfig.NormaliseHost(host);
            if (IsNever(name))
            {
                return new OpenPakGuestName(OpenPakGuestNameKind.Direct, string.Empty);
            }

            string address = RedirectFor(name, serverAddress);
            if (address != null)
            {
                return string.IsNullOrEmpty(address)
                    ? new OpenPakGuestName(OpenPakGuestNameKind.Blocked, string.Empty)
                    : new OpenPakGuestName(OpenPakGuestNameKind.Redirect, address);
            }

            if (OpenPakCeiling.NameAllowed(name, platform))
            {
                return new OpenPakGuestName(OpenPakGuestNameKind.Blocked, string.Empty);
            }

            return new OpenPakGuestName(OpenPakGuestNameKind.Direct, string.Empty);
        }
    }
}
