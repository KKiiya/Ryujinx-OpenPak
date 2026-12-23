using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.OpenPak
{
    public static class OpenPakSession
    {
        public const string DauthHost = "dauth-lp1.ndas.srv.nintendo.net";
        public const string AauthHost = "aauth-lp1.ndas.srv.nintendo.net";
        public const string BaasHost = OpenPakBaas.BaasHost;
        public const string AtumHost = "atum.hac.lp1.d4c.nintendo.net";
        public const string FiveHost = OpenPakBaas.FiveHost;
        private const string BaasClientId = "8f849b5d34778d8e";
        private const string NewsEdgeHost = "bcat-topics-lp1.cdn.nintendo.net";

        public sealed class Invitation
        {
            public string Id { get; init; } = string.Empty;
            public string SenderId { get; init; } = string.Empty;
            public string SenderName { get; set; } = string.Empty;
            public string TitleId { get; init; } = string.Empty;
            public byte[] AppParam { get; init; } = Array.Empty<byte>();
            public long CreatedAt { get; init; }
            public long ExpiresAt { get; set; }
            public Dictionary<string, string> Messages { get; init; } = new(StringComparer.Ordinal);
        }

        private sealed class Identity
        {
            public readonly object LoginLock = new();
            public bool Loaded;
            public string DeviceId = string.Empty;
            public string DevicePassword = string.Empty;
            public string IdToken = string.Empty;
            public DateTime IdTokenExpiry = DateTime.MinValue;
            public string IdTokenApplication = string.Empty;
            public string ApplicationToken = string.Empty;
            public string UserId = string.Empty;
            public ulong NsaId;
            public string Nickname = string.Empty;
            public string ThumbnailUrl = string.Empty;
            public string FriendCode = string.Empty;
            public bool Linked;
            public ulong NintendoAccountId;
            public string Birthday = string.Empty;
            public string Country = string.Empty;
            public bool SocialRefused;
            public string AauthRefusal = string.Empty;
        }

        private sealed class SessionState
        {
            public readonly object Mutex = new();
            public readonly Dictionary<string, Identity> Identities = new(StringComparer.OrdinalIgnoreCase);
            public string ServerHost = string.Empty;
            public int ServerPort = 443;
            public string CaPath = string.Empty;
            public string Active = string.Empty;
            public string ApplicationId = string.Empty;
            public string ApplicationVersion = string.Empty;
            public readonly List<Invitation> Invitations = [];
            public readonly Dictionary<string, string> SenderNames = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> Dismissed = [];

            public Action<Invitation> OnArrival;
            public Action OnInvitationsChanged;
            public Func<string> CurrentTitleId;

            public Thread Heartbeat;
            public readonly object HeartbeatMutex = new();
            public bool HeartbeatRunning;
            public bool PresenceDirty;
            public bool SignedInPending;
            public readonly object PresenceMutex = new();
            public string PublishedPresence = string.Empty;
            public bool HostSetsApplication;
        }

        private static readonly SessionState S = new();
        private static readonly RandomNumberGenerator Rng = RandomNumberGenerator.Create();
        public static readonly string ConsoleSession = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        public static string ServerHost
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.ServerHost;
                }
            }
        }

        public static int ServerPort
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.ServerPort;
                }
            }
        }

        public static string ServerKey => OpenPakConfig.ServerKeyOf(ServerHost, ServerPort);

        public static bool Enabled
        {
            get
            {
                lock (S.Mutex)
                {
                    return !string.IsNullOrEmpty(S.ServerHost);
                }
            }
        }

        public static void Configure(string serverHost, int port, string caPath)
        {
            lock (S.Mutex)
            {
                if (S.ServerHost != serverHost || S.ServerPort != port)
                {
                    S.Identities.Clear();
                }

                S.ServerHost = serverHost ?? string.Empty;
                S.ServerPort = port <= 0 ? 443 : port;
                S.CaPath = string.IsNullOrEmpty(caPath) ? OpenPakConfig.CaPath : caPath;
            }
        }

        public static void SetApplication(string applicationId, string applicationVersion)
        {
            lock (S.Mutex)
            {
                S.ApplicationId = applicationId ?? string.Empty;
                S.ApplicationVersion = applicationVersion ?? string.Empty;
            }
        }

        public static void BeginApplication()
        {
            // Each boot of a guest title gets its own console login. Reusing the previous
            // title session's id token made online services work only on the first launch
            // of a title (the next launch found an apparently fresh cached token that the
            // server no longer accepted).
            lock (S.Mutex)
            {
                foreach (Identity identity in S.Identities.Values)
                {
                    identity.IdToken = string.Empty;
                    identity.IdTokenExpiry = DateTime.MinValue;
                    identity.IdTokenApplication = string.Empty;
                    identity.ApplicationToken = string.Empty;
                    identity.SocialRefused = false;
                }
            }
        }

        private static string Resolve(string uid)
        {
            return string.IsNullOrEmpty(uid) ? OpenPakConfig.ProfileId() : uid;
        }

        private static Identity IdentityOfLocked(string uid)
        {
            if (!S.Identities.TryGetValue(uid, out Identity identity))
            {
                identity = new Identity();
                S.Identities[uid] = identity;
            }

            return identity;
        }

        private static Identity IdentityOf(string uid)
        {
            lock (S.Mutex)
            {
                return IdentityOfLocked(Resolve(uid));
            }
        }

        private static Identity ActiveIdentityLocked()
        {
            if (string.IsNullOrEmpty(S.Active))
            {
                return null;
            }

            return S.Identities.TryGetValue(S.Active, out Identity identity) ? identity : null;
        }

        private static bool FreshLocked(Identity identity)
        {
            return !string.IsNullOrEmpty(identity.IdToken) &&
                   identity.IdTokenApplication == S.ApplicationId &&
                   DateTime.UtcNow < identity.IdTokenExpiry - TimeSpan.FromMinutes(5);
        }

        private static bool SocialAllowedLocked(Identity identity)
        {
            return identity != null && identity.Linked && !identity.SocialRefused;
        }

        private static void RefuseSocial(Identity identity)
        {
            bool first;
            lock (S.Mutex)
            {
                first = !identity.SocialRefused;
                identity.SocialRefused = true;
            }

            if (first)
            {
                Logger.Info?.Print(LogClass.Application, "[OpenPak] The friends surface refused the active user (401): treated as not linked until the next sign-in");
            }
        }

        private static byte[] RandomBytes(int length)
        {
            byte[] buffer = new byte[length];
            lock (Rng)
            {
                Rng.GetBytes(buffer);
            }

            return buffer;
        }

        private static void SaveDeviceAccount(string serverKey, string uid, string id, string password)
        {
            string json = JsonSerializer.Serialize(new Dictionary<string, string> { ["id"] = id, ["password"] = password });
            OpenPakConfig.WriteAtomically(OpenPakConfig.DeviceAccountPath(serverKey, uid), json);
        }

        private static void LoadDeviceAccount(string serverKey, string uid, out string id, out string password, out bool unreadable)
        {
            id = string.Empty;
            password = string.Empty;
            unreadable = false;
            string path = OpenPakConfig.DeviceAccountPath(serverKey, uid);
            if (!System.IO.File.Exists(path))
            {
                return;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    unreadable = true;
                    return;
                }

                if (doc.RootElement.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind == JsonValueKind.String)
                {
                    id = idElement.GetString() ?? string.Empty;
                }

                if (doc.RootElement.TryGetProperty("password", out JsonElement passwordElement) && passwordElement.ValueKind == JsonValueKind.String)
                {
                    password = passwordElement.GetString() ?? string.Empty;
                }
            }
            catch
            {
                unreadable = true;
            }
        }

        private static string Base64(byte[] data) => Convert.ToBase64String(data);

        private static string UrlEncode(string value) => Uri.EscapeDataString(value ?? string.Empty);

        private static (OpenPakResponse Response, JsonDocument Doc) JsonResponse(OpenPakResponse response, string what)
        {
            if (response.Status == 0)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] {what} did not reach the server");
                return (response, null);
            }

            if (response.Status < 200 || response.Status >= 300)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] {what} returned {response.Status} ({response.BodyBytes.Length} bytes)");
                return (response, null);
            }

            try
            {
                return (response, JsonDocument.Parse(response.Body));
            }
            catch
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] {what} answered with something that is not JSON");
                return (response, null);
            }
        }

        private static string JsonText(JsonElement element, string key)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;
        }

        private sealed class LoginData
        {
            public string DeviceId = string.Empty;
            public string DevicePassword = string.Empty;
            public string IdToken = string.Empty;
            public DateTime IdTokenExpiry = DateTime.MinValue;
            public string IdTokenApplication = string.Empty;
            public string ApplicationToken = string.Empty;
            public string UserId = string.Empty;
            public ulong NsaId;
            public string Nickname = string.Empty;
            public string ThumbnailUrl = string.Empty;
            public string FriendCode = string.Empty;
            public bool Linked;
            public ulong NintendoAccountId;
            public string Birthday = string.Empty;
            public string Country = string.Empty;
            public string AauthRefusal = string.Empty;
        }

        private static bool RunChain(string serverHost, int port, string serverKey, string uid, string applicationId, string applicationVersion,
            string accountIdToken, LoginData login, out string error)
        {
            error = string.Empty;
            if (!OpenPakHttp.EnsureClientCertificate(serverKey))
            {
                error = "could not create this install's device certificate";
                return false;
            }

            OpenPakResponse challengeResponse = OpenPakHttp.Post(DauthHost, "/v8/challenge", string.Empty, string.Empty);
            (OpenPakResponse _, JsonDocument challengeDoc) = JsonResponse(challengeResponse, "dauth challenge");
            if (challengeDoc == null)
            {
                error = "the console server did not answer";
                return false;
            }

            string challenge;
            using (challengeDoc)
            {
                challenge = JsonText(challengeDoc.RootElement, "challenge");
            }

            Dictionary<string, object> deviceRequest = new()
            {
                ["system_version"] = "22.2.0-0.0",
                ["fw_revision"] = "0",
                ["key_generation"] = 11,
                ["challenge"] = challenge,
                ["mac"] = Base64(RandomBytes(32)),
                ["ist"] = false,
                ["token_requests"] = new[] { new Dictionary<string, object> { ["client_id"] = BaasClientId } },
            };

            OpenPakResponse deviceResponse = OpenPakHttp.Post(DauthHost, "/v8/device_auth_tokens", JsonSerializer.Serialize(deviceRequest), "application/json");
            if (deviceResponse.Status == 409 && deviceResponse.Body.Contains("device_id_in_use", StringComparison.Ordinal))
            {
                error = "another console is live with this console's device id";
                return false;
            }

            (OpenPakResponse _, JsonDocument deviceDoc) = JsonResponse(deviceResponse, "device auth tokens");
            if (deviceDoc == null)
            {
                error = "the console server refused this device";
                return false;
            }

            string deviceToken;
            using (deviceDoc)
            {
                if (!deviceDoc.RootElement.TryGetProperty("results", out JsonElement results) ||
                    results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
                {
                    error = "the console server refused this device";
                    return false;
                }

                deviceToken = JsonText(results[0], "device_auth_token");
            }

            string applicationAuthToken = string.Empty;
            if (!string.IsNullOrEmpty(applicationId))
            {
                OpenPakResponse aauthResponse = OpenPakHttp.Send("POST", AauthHost, "/v5/application_auth_token",
                    "application/x-www-form-urlencoded",
                    Encoding.UTF8.GetBytes($"application_id={UrlEncode(applicationId)}&application_version={UrlEncode(applicationVersion)}"),
                    [new("Authorization", "Bearer " + deviceToken)]);
                string refusal = AauthErrorCode(aauthResponse.Status, aauthResponse.Body);
                if (!string.IsNullOrEmpty(refusal) && AauthRefusalDescription(refusal) != null)
                {
                    login.AauthRefusal = refusal;
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] aauth refused the title (code {refusal})");
                }

                (OpenPakResponse _, JsonDocument aauthDoc) = JsonResponse(aauthResponse, "application auth token");
                if (aauthDoc != null)
                {
                    using (aauthDoc)
                    {
                        applicationAuthToken = JsonText(aauthDoc.RootElement, "application_auth_token");
                    }
                }
            }

            OpenPakResponse appResponse = OpenPakHttp.Post(BaasHost, "/1.0.0/application/token",
                $"assertion={UrlEncode(deviceToken)}&grant_type={UrlEncode("urn:ietf:params:oauth:grant-type:token-exchange")}",
                "application/x-www-form-urlencoded");
            (OpenPakResponse _, JsonDocument appDoc) = JsonResponse(appResponse, "application token");
            if (appDoc == null)
            {
                error = "no application token";
                return false;
            }

            string applicationToken;
            using (appDoc)
            {
                applicationToken = JsonText(appDoc.RootElement, "accessToken");
            }

            login.ApplicationToken = applicationToken;
            if (string.IsNullOrEmpty(login.DeviceId))
            {
                (OpenPakResponse createdResponse, JsonDocument createdDoc) = JsonResponse(
                    OpenPakHttp.Post(BaasHost, "/1.0.0/users", "{}", "application/json", applicationToken),
                    "device account");
                if (createdDoc == null)
                {
                    error = "no device account";
                    return false;
                }

                using (createdDoc)
                {
                    if (!createdDoc.RootElement.TryGetProperty("deviceAccounts", out JsonElement accounts) ||
                        accounts.ValueKind != JsonValueKind.Array || accounts.GetArrayLength() == 0)
                    {
                        error = "no device account";
                        return false;
                    }

                    login.DeviceId = JsonText(accounts[0], "id");
                    login.DevicePassword = JsonText(accounts[0], "password");
                    SaveDeviceAccount(serverKey, uid, login.DeviceId, login.DevicePassword);
                }
            }

            string form = $"id={UrlEncode(login.DeviceId)}&password={UrlEncode(login.DevicePassword)}";
            if (!string.IsNullOrEmpty(accountIdToken))
            {
                form += $"&idToken={UrlEncode(accountIdToken)}";
            }

            if (!string.IsNullOrEmpty(applicationAuthToken))
            {
                form += $"&appAuthNToken={UrlEncode(applicationAuthToken)}";
            }

            string path = string.IsNullOrEmpty(accountIdToken) ? "/1.0.0/login" : "/1.0.0/federation";
            (OpenPakResponse _, JsonDocument loginDoc) = JsonResponse(
                OpenPakHttp.Post(BaasHost, path, form, "application/x-www-form-urlencoded", applicationToken),
                "login");
            if (loginDoc == null)
            {
                error = string.IsNullOrEmpty(accountIdToken) ? "the device was not signed in" : "the account was not linked";
                return false;
            }

            using (loginDoc)
            {
                JsonElement root = loginDoc.RootElement;
                login.IdToken = JsonText(root, "idToken");
                login.IdTokenApplication = applicationId;
                int seconds = root.TryGetProperty("expiresIn", out JsonElement expires) && expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out int sec) ? sec : 3600;
                login.IdTokenExpiry = DateTime.UtcNow.AddSeconds(seconds);
                if (root.TryGetProperty("user", out JsonElement user) && user.ValueKind == JsonValueKind.Object)
                {
                    login.UserId = JsonText(user, "id");
                    login.Nickname = JsonText(user, "nickname");
                    login.ThumbnailUrl = JsonText(user, "thumbnailUrl");
                    login.Birthday = JsonText(user, "birthday");
                    login.Country = JsonText(user, "country");
                    if (user.TryGetProperty("links", out JsonElement links) && links.ValueKind == JsonValueKind.Object)
                    {
                        if (links.TryGetProperty("friendCode", out JsonElement fc))
                        {
                            login.FriendCode = JsonText(fc, "id");
                        }

                        if (links.TryGetProperty("nintendoAccount", out JsonElement na))
                        {
                            string naId = JsonText(na, "id");
                            if (!string.IsNullOrEmpty(naId) && ulong.TryParse(naId, System.Globalization.NumberStyles.HexNumber, null, out ulong parsedNa))
                            {
                                login.NintendoAccountId = parsedNa;
                            }
                        }
                    }

                    login.Linked = !string.IsNullOrEmpty(login.Nickname) || login.NintendoAccountId != 0;
                    if (ulong.TryParse(login.UserId, System.Globalization.NumberStyles.HexNumber, null, out ulong nsa))
                    {
                        login.NsaId = nsa;
                    }
                }

                if (!string.IsNullOrEmpty(accountIdToken))
                {
                    login.Linked = true;
                }

                string userToken = JsonText(root, "accessToken");
                if (!string.IsNullOrEmpty(userToken))
                {
                    login.ApplicationToken = userToken;
                }
            }

            return !string.IsNullOrEmpty(login.IdToken);
        }

        private static bool SignIn(string uid, string accountIdToken, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(uid))
            {
                error = "no firmware user is open";
                return false;
            }

            Identity identity = IdentityOf(uid);
            lock (identity.LoginLock)
            {
                string serverHost;
                int port;
                string serverKey;
                string applicationId;
                string applicationVersion;
                LoginData login = new();
                bool loaded;
                lock (S.Mutex)
                {
                    if (string.IsNullOrEmpty(S.ServerHost))
                    {
                        error = "no console server is configured";
                        return false;
                    }

                    if (string.IsNullOrEmpty(accountIdToken) && FreshLocked(identity))
                    {
                        return true;
                    }

                    serverHost = S.ServerHost;
                    port = S.ServerPort;
                    serverKey = OpenPakConfig.ServerKeyOf(serverHost, port);
                    applicationId = S.ApplicationId;
                    applicationVersion = S.ApplicationVersion;
                    login.DeviceId = identity.DeviceId;
                    login.DevicePassword = identity.DevicePassword;
                    loaded = identity.Loaded;
                }

                if (!loaded)
                {
                    LoadDeviceAccount(serverKey, uid, out string deviceId, out string devicePassword, out bool unreadable);
                    if (unreadable)
                    {
                        error = "the stored device account could not be read";
                        return false;
                    }

                    login.DeviceId = deviceId;
                    login.DevicePassword = devicePassword;
                }

                bool ok = RunChain(serverHost, port, serverKey, uid, applicationId, applicationVersion, accountIdToken, login, out error);

                bool active;
                lock (S.Mutex)
                {
                    identity.AauthRefusal = login.AauthRefusal;
                    identity.Loaded = true;
                    identity.DeviceId = login.DeviceId;
                    identity.DevicePassword = login.DevicePassword;
                    if (ok)
                    {
                        identity.IdToken = login.IdToken;
                        identity.IdTokenExpiry = login.IdTokenExpiry;
                        identity.IdTokenApplication = login.IdTokenApplication;
                        identity.ApplicationToken = login.ApplicationToken;
                        identity.UserId = login.UserId;
                        identity.NsaId = login.NsaId;
                        identity.Nickname = login.Nickname;
                        identity.ThumbnailUrl = login.ThumbnailUrl;
                        identity.FriendCode = login.FriendCode;
                        identity.Linked = login.Linked;
                        identity.SocialRefused = false;
                        identity.NintendoAccountId = login.NintendoAccountId;
                        identity.Birthday = login.Birthday;
                        identity.Country = login.Country;
                    }

                    active = uid == S.Active;
                }

                if (!ok)
                {
                    return false;
                }

                if (active && !string.IsNullOrEmpty(login.UserId))
                {
                    OpenPakBaas.Attach(login.UserId);
                    OpenPakBaas.RememberUser(new OpenPakBaasUser
                    {
                        Id = login.NsaId,
                        Nickname = login.Nickname,
                        ThumbnailUrl = login.ThumbnailUrl,
                    });
                    lock (S.HeartbeatMutex)
                    {
                        S.SignedInPending = true;
                        Monitor.PulseAll(S.HeartbeatMutex);
                    }
                }

                Ryujinx.Common.Configuration.OpenPakAccount.RefreshMetadataForProfile(uid);

                Logger.Info?.Print(LogClass.Application, $"[OpenPak] A firmware user signed in on the console server (linked: {login.Linked})");
                return true;
            }
        }

        private static bool FollowProfile()
        {
            string profile = OpenPakConfig.ProfileId();
            bool changed = false;
            string userId = string.Empty;
            ulong nsa = 0;
            string nickname = string.Empty;
            string thumbnail = string.Empty;
            lock (S.Mutex)
            {
                if (profile == S.Active)
                {
                    return false;
                }

                changed = true;
            }

            PublishInactive();
            lock (S.Mutex)
            {
                if (profile == S.Active)
                {
                    return false;
                }

                S.Active = profile;
                S.Invitations.Clear();
                S.SenderNames.Clear();
                S.Dismissed.Clear();
                if (S.Identities.TryGetValue(profile, out Identity identity))
                {
                    userId = identity.UserId;
                    nsa = identity.NsaId;
                    nickname = identity.Nickname;
                    thumbnail = identity.ThumbnailUrl;
                }
            }

            OpenPakBaas.Detach();
            if (!string.IsNullOrEmpty(userId))
            {
                OpenPakBaas.Attach(userId);
                OpenPakBaas.RememberUser(new OpenPakBaasUser { Id = nsa, Nickname = nickname, ThumbnailUrl = thumbnail });
                lock (S.HeartbeatMutex)
                {
                    S.SignedInPending = true;
                    Monitor.PulseAll(S.HeartbeatMutex);
                }
            }

            if (changed)
            {
                Logger.Info?.Print(LogClass.Application, "[OpenPak] The active firmware user changed");
            }

            return changed;
        }

        public static bool Ensure(string uid)
        {
            if (!Enabled)
            {
                return false;
            }

            FollowProfile();
            string who = Resolve(uid);
            if (string.IsNullOrEmpty(who))
            {
                return false;
            }

            lock (S.Mutex)
            {
                Identity identity = IdentityOfLocked(who);
                if (FreshLocked(identity))
                {
                    return true;
                }
            }

            if (!SignIn(who, string.Empty, out string error))
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Sign-in failed: {error}");
                return false;
            }

            return true;
        }

        public static Task<bool> EnsureAsync(string uid)
        {
            string who = Resolve(uid);
            return Task.Run(() => Ensure(who));
        }

        public static string Link(string uid, string accountIdToken)
        {
            if (!Enabled)
            {
                return "no console server is configured";
            }

            FollowProfile();
            if (!SignIn(Resolve(uid), accountIdToken ?? string.Empty, out string error))
            {
                return error;
            }

            return string.Empty;
        }

        public static Task<string> LinkAsync(string uid, string accountIdToken)
        {
            string who = Resolve(uid);
            return Task.Run(() => Link(who, accountIdToken));
        }

        private static T Read<T>(string uid, Func<Identity, T> field, T fallback = default)
        {
            string who = Resolve(uid);
            lock (S.Mutex)
            {
                return S.Identities.TryGetValue(who, out Identity identity) ? field(identity) : fallback;
            }
        }

        public static string IdToken(string uid) => Read(uid, i => i.IdToken, string.Empty);

        public static string AccessToken(string uid) => Read(uid, i => i.ApplicationToken, string.Empty);

        public static ulong NetworkServiceAccountId(string uid) => Read(uid, i => i.NsaId, 0UL);

        public static string UserId(string uid) => Read(uid, i => i.UserId, string.Empty);

        public static string Nickname(string uid) => Read(uid, i => i.Nickname, string.Empty);

        public static string FriendCode(string uid) => Read(uid, i => i.FriendCode, string.Empty);

        public static bool Linked(string uid) => Read(uid, i => i.Linked, false);

        public static ulong NintendoAccountId(string uid) => Read(uid, i => i.NintendoAccountId, 0UL);

        public static string Birthday(string uid) => Read(uid, i => i.Birthday, string.Empty);

        public static string Country(string uid) => Read(uid, i => i.Country, string.Empty);

        public static string ThumbnailUrl(string uid) => Read(uid, i => i.ThumbnailUrl, string.Empty);

        public static string AauthRefusal(string uid) => Read(uid, i => i.AauthRefusal, string.Empty);

        public static string AauthErrorCode(int status, string body)
        {
            if (status < 100 || status > 599 || status is >= 200 and < 300)
            {
                return string.Empty;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("errors", out JsonElement errors) &&
                    errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                {
                    return JsonText(errors[0], "code");
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        public static uint? AauthRefusalDescription(string code)
        {
            if (code == "0111")
            {
                return 3001;
            }

            foreach (string listed in new[] { "0105", "0106", "0107", "0108", "0109", "0110", "0113", "0121" })
            {
                if (code == listed)
                {
                    return (uint)(4500 + int.Parse(code));
                }
            }

            return null;
        }

        public static OpenPakResponse SendAsUser(string uid, string method, string host, string pathAndQuery, string contentType, string body,
            IEnumerable<KeyValuePair<string, string>> headers = null)
        {
            try
            {
                Ensure(uid);
                Identity identity = IdentityOf(uid);
                string token;
                lock (S.Mutex)
                {
                    token = identity.ApplicationToken;
                }

                if (string.IsNullOrEmpty(token))
                {
                    return new OpenPakResponse();
                }

                List<KeyValuePair<string, string>> allHeaders = [new("Authorization", "Bearer " + token)];
                if (headers != null)
                {
                    allHeaders.AddRange(headers);
                }

                return OpenPakHttp.Send(method, host, pathAndQuery,
                    string.IsNullOrEmpty(contentType) ? string.Empty : contentType + "; charset=utf-8",
                    string.IsNullOrEmpty(contentType) ? null : Encoding.UTF8.GetBytes(body ?? string.Empty),
                    allHeaders);
            }
            catch (Exception ex)
            {
                Logger.Debug?.Print(LogClass.Application, $"[OpenPak] {method} {host} failed: {ex.Message}");
                return new OpenPakResponse();
            }
        }

        public static OpenPakResponse SendAs(string method, string host, string pathAndQuery, string contentType, string body)
        {
            return SendAsUser(string.Empty, method, host, pathAndQuery, contentType, body);
        }

        public static OpenPakResponse Send(string method, string host, string pathAndQuery,
            IEnumerable<KeyValuePair<string, string>> headers, string contentType, string body)
        {
            if (!Enabled)
            {
                return new OpenPakResponse();
            }

            return OpenPakHttp.Send(method, host, pathAndQuery, contentType,
                string.IsNullOrEmpty(contentType) ? null : Encoding.UTF8.GetBytes(body ?? string.Empty),
                headers);
        }

        public static OpenPakResponse Send(string method, string host, string pathAndQuery, string contentType, string body)
        {
            return Send(method, host, pathAndQuery, null, contentType, body);
        }

        public static async Task<bool> UploadProfileImageAsync(string uid, byte[] jpeg)
        {
            return await Task.Run(() =>
            {
                if (!Enabled || jpeg == null || jpeg.Length == 0)
                {
                    return false;
                }

                Ensure(uid);
                Identity identity = IdentityOf(uid);
                string token, userId;
                lock (S.Mutex)
                {
                    if (!identity.Linked || string.IsNullOrEmpty(identity.ApplicationToken) || string.IsNullOrEmpty(identity.UserId))
                    {
                        return false;
                    }

                    token = identity.ApplicationToken;
                    userId = identity.UserId;
                }

                string body = JsonSerializer.Serialize(new Dictionary<string, string> { ["rawContent"] = Convert.ToBase64String(jpeg) });
                OpenPakResponse reply = OpenPakHttp.Post(BaasHost, "/1.0.0/image_upload", body, "application/json", token);
                if (reply.Status is < 200 or >= 300)
                {
                    return false;
                }

                try
                {
                    using JsonDocument doc = JsonDocument.Parse(reply.Body);
                    if (doc.RootElement.TryGetProperty("content", out JsonElement content))
                    {
                        string url = JsonText(content, "url");
                        if (!string.IsNullOrEmpty(url))
                        {
                            lock (S.Mutex)
                            {
                                identity.ThumbnailUrl = url;
                            }
                        }
                    }
                }
                catch
                {
                }

                Logger.Info?.Print(LogClass.Application, $"[OpenPak] Profile picture sent ({jpeg.Length} bytes)");
                return true;
            });
        }

        public static async Task<bool> UpdateNicknameAsync(string uid, string nickname)
        {
            return await Task.Run(() =>
            {
                if (!Enabled || string.IsNullOrEmpty(nickname))
                {
                    return false;
                }

                Ensure(uid);
                Identity identity = IdentityOf(uid);
                string token, userId;
                lock (S.Mutex)
                {
                    if (!identity.Linked || string.IsNullOrEmpty(identity.ApplicationToken) || string.IsNullOrEmpty(identity.UserId))
                    {
                        return false;
                    }

                    token = identity.ApplicationToken;
                    userId = identity.UserId;
                }

                string body = JsonSerializer.Serialize(new[]
                {
                    new Dictionary<string, object> { ["op"] = "replace", ["path"] = "/nickname", ["value"] = nickname },
                });
                OpenPakResponse reply = OpenPakHttp.Patch(BaasHost, $"/1.0.0/users/{userId}", body, "application/json-patch+json", token);
                if (reply.Status is < 200 or >= 300)
                {
                    return false;
                }

                lock (S.Mutex)
                {
                    identity.Nickname = nickname;
                }

                Logger.Info?.Print(LogClass.Application, "[OpenPak] Nickname sent");
                return true;
            });
        }

        public static string DauthToken(string clientId, string vendor)
        {
            if (!Enabled || string.IsNullOrEmpty(clientId))
            {
                return string.Empty;
            }

            (OpenPakResponse _, JsonDocument challengeDoc) = JsonResponse(OpenPakHttp.Post(DauthHost, "/v8/challenge", string.Empty, string.Empty), "dauth challenge");
            if (challengeDoc == null)
            {
                return string.Empty;
            }

            string challenge;
            using (challengeDoc)
            {
                challenge = JsonText(challengeDoc.RootElement, "challenge");
            }

            Dictionary<string, object> tokenRequest = new() { ["client_id"] = clientId };
            if (!string.IsNullOrEmpty(vendor))
            {
                tokenRequest["vendor_id"] = vendor;
            }

            Dictionary<string, object> request = new()
            {
                ["system_version"] = "22.2.0-0.0",
                ["fw_revision"] = "0",
                ["key_generation"] = 11,
                ["challenge"] = challenge,
                ["mac"] = Base64(RandomBytes(32)),
                ["ist"] = false,
                ["token_requests"] = new[] { tokenRequest },
            };

            string path = string.IsNullOrEmpty(vendor) ? "/v8/device_auth_tokens" : "/v8/edge_tokens";
            OpenPakResponse reply = OpenPakHttp.Post(DauthHost, path, JsonSerializer.Serialize(request), "application/json");
            if (reply.Status == 409 && reply.Body.Contains("device_id_in_use", StringComparison.Ordinal))
            {
                return string.Empty;
            }

            (OpenPakResponse _, JsonDocument tokensDoc) = JsonResponse(reply, string.IsNullOrEmpty(vendor) ? "device auth token" : "edge token");
            if (tokensDoc == null)
            {
                return string.Empty;
            }

            using (tokensDoc)
            {
                if (!tokensDoc.RootElement.TryGetProperty("results", out JsonElement results) ||
                    results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
                {
                    return string.Empty;
                }

                return JsonText(results[0], string.IsNullOrEmpty(vendor) ? "device_auth_token" : "dtoken");
            }
        }

        public static string ApplicationAuthToken(string applicationId)
        {
            if (!Enabled || string.IsNullOrEmpty(applicationId))
            {
                return string.Empty;
            }

            string version;
            lock (S.Mutex)
            {
                version = S.ApplicationVersion;
            }

            (OpenPakResponse _, JsonDocument challengeDoc) = JsonResponse(OpenPakHttp.Post(DauthHost, "/v8/challenge", string.Empty, string.Empty), "dauth challenge");
            if (challengeDoc == null)
            {
                return string.Empty;
            }

            string challenge;
            using (challengeDoc)
            {
                challenge = JsonText(challengeDoc.RootElement, "challenge");
            }

            Dictionary<string, object> request = new()
            {
                ["system_version"] = "22.2.0-0.0",
                ["fw_revision"] = "0",
                ["key_generation"] = 11,
                ["challenge"] = challenge,
                ["mac"] = Base64(RandomBytes(32)),
                ["ist"] = false,
                ["token_requests"] = new[] { new Dictionary<string, object> { ["client_id"] = BaasClientId } },
            };
            OpenPakResponse deviceReply = OpenPakHttp.Post(DauthHost, "/v8/device_auth_tokens", JsonSerializer.Serialize(request), "application/json");
            (OpenPakResponse _, JsonDocument deviceDoc) = JsonResponse(deviceReply, "device auth tokens");
            if (deviceDoc == null)
            {
                return string.Empty;
            }

            string deviceToken;
            using (deviceDoc)
            {
                if (!deviceDoc.RootElement.TryGetProperty("results", out JsonElement results) ||
                    results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
                {
                    return string.Empty;
                }

                deviceToken = JsonText(results[0], "device_auth_token");
            }

            OpenPakResponse reply = OpenPakHttp.Send("POST", AauthHost, "/v5/application_auth_token",
                "application/x-www-form-urlencoded",
                Encoding.UTF8.GetBytes($"application_id={UrlEncode(applicationId)}&application_version={UrlEncode(version)}"),
                [new("Authorization", "Bearer " + deviceToken)]);
            (OpenPakResponse _, JsonDocument answerDoc) = JsonResponse(reply, "application auth token");
            if (answerDoc == null)
            {
                return string.Empty;
            }

            using (answerDoc)
            {
                return JsonText(answerDoc.RootElement, "application_auth_token");
            }
        }

        public static byte[] FetchAtumControl(string titleIdHex)
        {
            if (!Enabled || titleIdHex == null || titleIdHex.Length != 16)
            {
                return Array.Empty<byte>();
            }

            string token = DauthToken("93af0acb26258de9", "akamai");
            if (string.IsNullOrEmpty(token))
            {
                return Array.Empty<byte>();
            }

            OpenPakResponse reply = OpenPakHttp.Send("GET", AtumHost, $"/c1/a/d/{titleIdHex}", string.Empty, null,
                [new("X-Nintendo-DenebEdgeToken", token)]);
            if (reply.Status != 200 || reply.BodyBytes.Length < 0x4000 || reply.BodyBytes.Length > (4 << 20))
            {
                return Array.Empty<byte>();
            }

            return reply.BodyBytes;
        }

        public static List<Invitation> Invitations
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.Invitations.ToList();
                }
            }
        }

        private static string SenderName(string senderId, string token)
        {
            lock (S.Mutex)
            {
                if (S.SenderNames.TryGetValue(senderId, out string known))
                {
                    return known;
                }
            }

            OpenPakResponse reply = OpenPakHttp.Get(BaasHost, $"/1.0.0/users?filter.id.$in={senderId}", null);
            if (reply.Status == 200)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(reply.Body);
                    if (doc.RootElement.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement user in items.EnumerateArray())
                        {
                            string nickname = JsonText(user, "nickname");
                            if (!string.IsNullOrEmpty(nickname))
                            {
                                lock (S.Mutex)
                                {
                                    S.SenderNames[senderId] = nickname;
                                }

                                return nickname;
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            return string.Empty;
        }

        public static bool RefreshInvitations()
        {
            Identity identity;
            string userId, token;
            List<string> dismissed;
            List<Invitation> previous;
            lock (S.Mutex)
            {
                identity = ActiveIdentityLocked();
                if (!SocialAllowedLocked(identity))
                {
                    return false;
                }

                userId = identity.UserId;
                token = identity.ApplicationToken;
                dismissed = S.Dismissed.ToList();
                previous = S.Invitations.ToList();
            }

            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(token))
            {
                return false;
            }

            OpenPakResponse reply = OpenPakHttp.Get(FiveHost, $"/v2/users/{userId}/invitations/inbox?invitation_types=friend",
                [new("Authorization", "Bearer " + token)]);
            if (reply.Status == 401)
            {
                RefuseSocial(identity);
                return false;
            }

            if (reply.Status != 200)
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                if (!doc.RootElement.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                List<Invitation> waiting = [];
                List<Invitation> arrived = [];
                foreach (JsonElement item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind != JsonValueKind.Number ||
                        !idElement.TryGetUInt64(out ulong idNumber))
                    {
                        continue;
                    }

                    string id = idNumber.ToString();
                    if (dismissed.Contains(id))
                    {
                        continue;
                    }

                    Invitation invitation = new()
                    {
                        Id = id,
                        SenderId = JsonText(item, "sender_id"),
                        TitleId = JsonText(item, "application_id"),
                        AppParam = DecodeBase64(JsonText(item, "application_data")),
                        CreatedAt = item.TryGetProperty("created_at", out JsonElement created) && created.TryGetInt64(out long createdValue)
                            ? createdValue
                            : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        ExpiresAt = 0,
                    };
                    invitation.ExpiresAt = invitation.CreatedAt + 24 * 60 * 60;
                    invitation.SenderName = SenderName(invitation.SenderId, token);
                    if (string.IsNullOrEmpty(invitation.SenderName))
                    {
                        invitation.SenderName = invitation.SenderId;
                    }

                    if (item.TryGetProperty("messages", out JsonElement messages) && messages.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty message in messages.EnumerateObject())
                        {
                            if (message.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(message.Value.GetString()))
                            {
                                invitation.Messages[message.Name] = message.Value.GetString();
                            }
                        }
                    }

                    waiting.Add(invitation);
                    if (!previous.Any(p => p.Id == invitation.Id))
                    {
                        arrived.Add(invitation);
                    }
                }

                Action<Invitation> onArrival;
                bool changed;
                lock (S.Mutex)
                {
                    changed = S.Invitations.Count != waiting.Count || arrived.Count > 0;
                    S.Invitations.Clear();
                    S.Invitations.AddRange(waiting);
                    onArrival = S.OnArrival;
                }

                if (onArrival != null)
                {
                    foreach (Invitation invitation in arrived)
                    {
                        onArrival(invitation);
                    }
                }

                if (changed)
                {
                    Action changedHook;
                    lock (S.Mutex)
                    {
                        changedHook = S.OnInvitationsChanged;
                    }

                    changedHook?.Invoke();
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] DecodeBase64(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return Array.Empty<byte>();
            }

            try
            {
                return Convert.FromBase64String(text);
            }
            catch
            {
                return Array.Empty<byte>();
            }
        }

        public static void DismissInvitation(string invitationId)
        {
            string token;
            bool removed;
            lock (S.Mutex)
            {
                Identity identity = ActiveIdentityLocked();
                S.Dismissed.Add(invitationId);
                removed = S.Invitations.RemoveAll(i => i.Id == invitationId) > 0;
                token = identity?.ApplicationToken ?? string.Empty;
            }

            if (removed)
            {
                Action hook;
                lock (S.Mutex)
                {
                    hook = S.OnInvitationsChanged;
                }

                hook?.Invoke();
            }

            if (string.IsNullOrEmpty(token))
            {
                return;
            }

            string patch = JsonSerializer.Serialize(new[]
            {
                new Dictionary<string, object>
                {
                    ["op"] = "replace",
                    ["path"] = $"/{invitationId}/extras/receiver/read",
                    ["value"] = true,
                },
            });
            OpenPakHttp.Patch(FiveHost, "/v1/invitations", patch, "application/json", token);
        }

        public static void SetInvitationHook(Action<Invitation> onArrival)
        {
            lock (S.Mutex)
            {
                S.OnArrival = onArrival;
            }
        }

        public static void SetInvitationsChangedHook(Action onChanged)
        {
            lock (S.Mutex)
            {
                S.OnInvitationsChanged = onChanged;
            }
        }

        private static void PublishPresence(bool force)
        {
            lock (S.PresenceMutex)
            {
                string body = OpenPakPresenceState.PresencePatch(OpenPakPresenceState.Instance.Current(OpenPakConfig.ProfileId()));
                if (!force && body == S.PublishedPresence)
                {
                    return;
                }

                if (SendPresence(body))
                {
                    S.PublishedPresence = body;
                }
            }
        }

        private static bool SendPresence(string body)
        {
            Identity identity;
            lock (S.Mutex)
            {
                identity = ActiveIdentityLocked();
                if (!SocialAllowedLocked(identity))
                {
                    return false;
                }
            }

            string userId, deviceId, token;
            lock (S.Mutex)
            {
                userId = identity.UserId;
                deviceId = identity.DeviceId;
                token = identity.ApplicationToken;
            }

            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(token))
            {
                return false;
            }

            OpenPakResponse result = OpenPakHttp.Patch(BaasHost, $"/1.0.0/users/{userId}/device_accounts/{deviceId}", body, "application/json-patch+json", token);
            if (result.Status == 401)
            {
                RefuseSocial(identity);
                return false;
            }

            if (result.Status is < 200 or >= 300)
            {
                Logger.Debug?.Print(LogClass.Application, $"[OpenPak] Presence returned {result.Status}");
                return false;
            }

            return true;
        }

        private static void PublishInactive()
        {
            lock (S.PresenceMutex)
            {
                SendPresence(OpenPakPresenceState.PresencePatch(new OpenPakPresencePublication()));
                S.PublishedPresence = string.Empty;
            }
        }

        public static void SetRunningApplication(ulong applicationId, ulong presenceGroupId)
        {
            lock (S.Mutex)
            {
                S.HostSetsApplication = true;
            }

            OpenPakPresenceState presence = OpenPakPresenceState.Instance;
            (ulong currentApp, ulong currentGroup) = presence.Application;
            ulong desiredGroup = presenceGroupId != 0 ? presenceGroupId : applicationId;
            if (currentApp == applicationId && currentGroup == desiredGroup)
            {
                return;
            }

            presence.SetRunningApplication(applicationId, desiredGroup);
            lock (S.HeartbeatMutex)
            {
                S.PresenceDirty = true;
                Monitor.PulseAll(S.HeartbeatMutex);
            }
        }

        private static void FollowTitle()
        {
            bool hostSets;
            Func<string> titleOf;
            lock (S.Mutex)
            {
                hostSets = S.HostSetsApplication;
                titleOf = S.CurrentTitleId;
            }

            if (hostSets)
            {
                return;
            }

            string hex = titleOf?.Invoke() ?? string.Empty;
            ulong title = ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out ulong parsed) ? parsed : 0;
            if (OpenPakPresenceState.Instance.Application.ApplicationId != title)
            {
                OpenPakPresenceState.Instance.SetRunningApplication(title, 0);
            }
        }

        public static void StartHeartbeat(Func<string> currentTitleId = null)
        {
            if (currentTitleId != null)
            {
                lock (S.Mutex)
                {
                    S.CurrentTitleId = currentTitleId;
                }
            }

            OpenPakPresenceState.Instance.SetChangedCallback(() =>
            {
                lock (S.HeartbeatMutex)
                {
                    S.PresenceDirty = true;
                    Monitor.PulseAll(S.HeartbeatMutex);
                }
            });

            lock (S.Mutex)
            {
                if (S.HeartbeatRunning)
                {
                    return;
                }

                S.HeartbeatRunning = true;
            }

            S.Heartbeat = new Thread(HeartbeatLoop)
            {
                IsBackground = true,
                Name = "OpenPak-Session",
            };
            S.Heartbeat.Start();
        }

        private static void HeartbeatLoop()
        {
            DateTime nextBeat = DateTime.UtcNow.AddSeconds(10);
            int tick = 0;
            while (true)
            {
                bool presenceChanged;
                bool signedIn;
                bool beat;
                lock (S.HeartbeatMutex)
                {
                    while (S.HeartbeatRunning && !S.PresenceDirty && !S.SignedInPending && DateTime.UtcNow < nextBeat)
                    {
                        int waitMs = (int)Math.Clamp((nextBeat - DateTime.UtcNow).TotalMilliseconds, 1, 250);
                        Monitor.Wait(S.HeartbeatMutex, waitMs);
                    }

                    if (!S.HeartbeatRunning)
                    {
                        return;
                    }

                    presenceChanged = S.PresenceDirty;
                    S.PresenceDirty = false;
                    signedIn = S.SignedInPending;
                    S.SignedInPending = false;
                    beat = DateTime.UtcNow >= nextBeat;
                    if (beat)
                    {
                        nextBeat = nextBeat.AddSeconds(10) < DateTime.UtcNow ? DateTime.UtcNow.AddSeconds(10) : nextBeat.AddSeconds(10);
                    }
                }

                try
                {
                    if (signedIn)
                    {
                        FollowTitle();
                        PublishPresence(force: true);
                        bool social;
                        lock (S.Mutex)
                        {
                            social = SocialAllowedLocked(ActiveIdentityLocked());
                        }

                        if (social)
                        {
                            OpenPakBaas.BackgroundSync();
                        }
                    }

                    if (beat)
                    {
                        if (FollowProfile())
                        {
                            Ensure(string.Empty);
                        }

                        FollowTitle();
                        bool social;
                        lock (S.Mutex)
                        {
                            social = SocialAllowedLocked(ActiveIdentityLocked());
                        }

                        if (tick % 3 == 0 && social)
                        {
                            RefreshInvitations();
                            OpenPakBaas.BackgroundSync();
                        }

                        PublishPresence(tick % 3 == 0);
                        tick++;
                    }
                    else if (presenceChanged)
                    {
                        PublishPresence(force: false);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Heartbeat beat failed: {ex.Message}");
                }
            }
        }

        public static bool Beating
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.HeartbeatRunning && !string.IsNullOrEmpty(ActiveIdentityLocked()?.UserId);
                }
            }
        }

        public static string PresenceBody()
        {
            return OpenPakPresenceState.PresencePatch(OpenPakPresenceState.Instance.Current(OpenPakConfig.ProfileId()));
        }

        public static bool HasDeviceAccount(string uid)
        {
            if (string.IsNullOrEmpty(uid) || !Enabled)
            {
                return false;
            }

            string serverKey = ServerKey;
            LoadDeviceAccount(serverKey, uid, out string id, out string password, out bool unreadable);
            return unreadable || (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(password));
        }

        public static void ForgetProfile(string uid)
        {
            if (string.IsNullOrEmpty(uid))
            {
                return;
            }

            string serverKey = ServerKey;
            if (!string.IsNullOrEmpty(serverKey))
            {
                try
                {
                    System.IO.File.Delete(OpenPakConfig.DeviceAccountPath(serverKey, uid));
                }
                catch
                {
                }
            }

            lock (S.Mutex)
            {
                S.Identities.Remove(uid);
            }
        }

        public static void ForgetAllProfiles()
        {
            List<string> uids;
            lock (S.Mutex)
            {
                uids = S.Identities.Keys.ToList();
            }

            foreach (string uid in uids)
            {
                ForgetProfile(uid);
            }
        }

        public static void GoOffline()
        {
            lock (S.Mutex)
            {
                S.HeartbeatRunning = false;
            }

            lock (S.HeartbeatMutex)
            {
                Monitor.PulseAll(S.HeartbeatMutex);
            }

            if (S.Heartbeat != null && S.Heartbeat.IsAlive && S.Heartbeat != Thread.CurrentThread)
            {
                S.Heartbeat.Join(2000);
            }

            PublishInactive();
        }
    }
}
