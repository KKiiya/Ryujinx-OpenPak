using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Ryujinx.OpenPak
{
    public enum OpenPakAccountStatus
    {
        Ok,
        InvalidCredentials,
        TwoFactorRequired,
        RateLimited,
        Suspended,
        RegistrationsClosed,
        SignedOut,
        Offline,
        Failed,
    }

    public sealed class OpenPakWebProfile
    {
        public bool EmailVerified { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
    }

    public static class OpenPakWebAccount
    {
        private const string LinkClientId = "6ffd70c434d303c8";
        private static readonly object _lock = new();
        private static OpenPakWebProfile _profile = new();

        private sealed class StoredAccount
        {
            public string Bearer { get; set; } = string.Empty;
            public string ExpiresAt { get; set; } = string.Empty;
            public string LinkedUid { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            public string Email { get; set; } = string.Empty;
            public bool EmailVerified { get; set; }
        }

        private static StoredAccount _stored;
        private static bool _loaded;

        private static StoredAccount LoadStored()
        {
            if (_loaded)
            {
                return _stored;
            }

            _loaded = true;
            _stored = new StoredAccount();
            string text = OpenPakConfig.ReadFile(OpenPakConfig.AccountPath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return _stored;
            }

            try
            {
                _stored = JsonSerializer.Deserialize<StoredAccount>(text) ?? new StoredAccount();
            }
            catch
            {
                _stored = new StoredAccount();
            }

            return _stored;
        }

        private static void SaveStored(StoredAccount account)
        {
            lock (_lock)
            {
                _stored = account ?? new StoredAccount();
                _loaded = true;
                if (account == null || string.IsNullOrEmpty(account.Bearer))
                {
                    try
                    {
                        System.IO.File.Delete(OpenPakConfig.AccountPath);
                    }
                    catch
                    {
                    }

                    return;
                }

                string json = JsonSerializer.Serialize(account, new JsonSerializerOptions { WriteIndented = true });
                OpenPakConfig.WriteAtomically(OpenPakConfig.AccountPath, json);
            }
        }

        public static bool HasAccount
        {
            get
            {
                lock (_lock)
                {
                    return !string.IsNullOrEmpty(LoadStored().Bearer);
                }
            }
        }

        public static string Bearer
        {
            get
            {
                lock (_lock)
                {
                    return LoadStored().Bearer ?? string.Empty;
                }
            }
        }

        public static string LinkedUid
        {
            get
            {
                lock (_lock)
                {
                    return LoadStored().LinkedUid ?? string.Empty;
                }
            }
        }

        public static string DisplayName
        {
            get
            {
                lock (_lock)
                {
                    return !string.IsNullOrEmpty(_profile.DisplayName) ? _profile.DisplayName : LoadStored().DisplayName ?? string.Empty;
                }
            }
        }

        public static string Email
        {
            get
            {
                lock (_lock)
                {
                    return !string.IsNullOrEmpty(_profile.Email) ? _profile.Email : LoadStored().Email ?? string.Empty;
                }
            }
        }

        public static bool EmailVerified
        {
            get
            {
                lock (_lock)
                {
                    return _profile.EmailVerified || LoadStored().EmailVerified;
                }
            }
        }

        public static void SetLinkedUid(string uid)
        {
            lock (_lock)
            {
                StoredAccount account = LoadStored();
                if (string.IsNullOrEmpty(account.Bearer))
                {
                    return;
                }

                account.LinkedUid = uid ?? string.Empty;
                SaveStored(account);
            }
        }

        private static OpenPakAccountStatus StatusFromResponse(OpenPakResponse response)
        {
            if (response.Status == 0)
            {
                return OpenPakAccountStatus.Offline;
            }

            string code = string.Empty;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(response.Body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("two_factor_required", out JsonElement twoFactor) && twoFactor.ValueKind == JsonValueKind.True)
                    {
                        return OpenPakAccountStatus.TwoFactorRequired;
                    }

                    if (doc.RootElement.TryGetProperty("code", out JsonElement codeElement) && codeElement.ValueKind == JsonValueKind.String)
                    {
                        code = codeElement.GetString() ?? string.Empty;
                    }
                }
            }
            catch
            {
            }

            if (response.Status == 429 || code == "rate_limited") return OpenPakAccountStatus.RateLimited;
            if (code == "registrations_closed") return OpenPakAccountStatus.RegistrationsClosed;
            if (code == "account_suspended") return OpenPakAccountStatus.Suspended;
            if (code == "invalid_credentials") return OpenPakAccountStatus.InvalidCredentials;
            if (response.Status == 401) return OpenPakAccountStatus.SignedOut;
            return OpenPakAccountStatus.Failed;
        }

        private static OpenPakResponse SiteJson(string method, string path, string body, string bearer = "")
        {
            List<KeyValuePair<string, string>> headers = [new("Accept", "application/json")];
            if (!string.IsNullOrEmpty(bearer))
            {
                headers.Add(new("Authorization", "Bearer " + bearer));
            }

            return OpenPakHttp.Send(method, new Uri(OpenPakNetworkProfile.Site()).Host, path,
                string.IsNullOrEmpty(body) ? string.Empty : "application/json",
                string.IsNullOrEmpty(body) ? null : Encoding.UTF8.GetBytes(body),
                headers,
                console: false);
        }

        public static OpenPakAccountStatus SignIn(string email, string password)
        {
            string body = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["email"] = email ?? string.Empty,
                ["password"] = password ?? string.Empty,
            });

            // Public site origin: use full URL because the site may be on a host that is not redirected.
            OpenPakResponse response = SendToSite("POST", "/api/v1/token", body);
            if (response.Status is not (200 or 201 or 202))
            {
                OpenPakAccountStatus failure = StatusFromResponse(response);
                Logger.Info?.Print(LogClass.Application, $"[OpenPak] account: sign-in failed ({failure}, HTTP {response.Status})");
                return failure;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(response.Body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("two_factor_required", out JsonElement twoFactor) &&
                    twoFactor.ValueKind == JsonValueKind.True)
                {
                    return OpenPakAccountStatus.TwoFactorRequired;
                }

                if (!doc.RootElement.TryGetProperty("token", out JsonElement token) || token.ValueKind != JsonValueKind.String)
                {
                    return OpenPakAccountStatus.Failed;
                }

                StoredAccount account = new()
                {
                    Bearer = token.GetString() ?? string.Empty,
                    ExpiresAt = doc.RootElement.TryGetProperty("expires_at", out JsonElement expires) && expires.ValueKind == JsonValueKind.String
                        ? expires.GetString() ?? string.Empty
                        : string.Empty,
                };
                SaveStored(account);
                Logger.Info?.Print(LogClass.Application, "[OpenPak] account: signed in");
                return OpenPakAccountStatus.Ok;
            }
            catch
            {
                return OpenPakAccountStatus.Failed;
            }
        }

        private static OpenPakResponse SendToSite(string method, string path, string body, string bearer = "")
        {
            string site = OpenPakNetworkProfile.Site();
            Uri uri = new(site);
            List<KeyValuePair<string, string>> headers = [new("Accept", "application/json")];
            if (!string.IsNullOrEmpty(bearer))
            {
                headers.Add(new("Authorization", "Bearer " + bearer));
            }

            // Public site requests use normal system TLS roots, not the console server.
            return OpenPakHttp.SendPublic(method, uri, path, string.IsNullOrEmpty(body) ? string.Empty : "application/json",
                string.IsNullOrEmpty(body) ? null : Encoding.UTF8.GetBytes(body), headers);
        }

        public static OpenPakAccountStatus Register(string email, string password, string displayName, string country = "", string birthday = "")
        {
            Dictionary<string, string> payload = new()
            {
                ["email"] = email ?? string.Empty,
                ["password"] = password ?? string.Empty,
                ["display_name"] = displayName ?? string.Empty,
            };
            if (!string.IsNullOrEmpty(country)) payload["country"] = country;
            if (!string.IsNullOrEmpty(birthday)) payload["birthday"] = birthday;
            OpenPakResponse response = SendToSite("POST", "/api/v1/register", JsonSerializer.Serialize(payload));
            if (response.Status is 200 or 201 or 202)
            {
                Logger.Info?.Print(LogClass.Application, "[OpenPak] account: registration asked");
                return OpenPakAccountStatus.Ok;
            }

            return StatusFromResponse(response);
        }

        public static OpenPakWebProfile Me(out OpenPakAccountStatus status)
        {
            string bearer = Bearer;
            if (string.IsNullOrEmpty(bearer))
            {
                status = OpenPakAccountStatus.SignedOut;
                return null;
            }

            OpenPakResponse response = SendToSite("GET", "/api/v1/me", string.Empty, bearer);
            if (response.Status != 200)
            {
                status = StatusFromResponse(response);
                if (status == OpenPakAccountStatus.SignedOut)
                {
                    SignOut();
                }

                return null;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(response.Body);
                OpenPakWebProfile profile = new()
                {
                    EmailVerified = doc.RootElement.TryGetProperty("email_verified", out JsonElement verified) && verified.ValueKind == JsonValueKind.True,
                    DisplayName = doc.RootElement.TryGetProperty("display_name", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty,
                    Email = doc.RootElement.TryGetProperty("email", out JsonElement email) && email.ValueKind == JsonValueKind.String ? email.GetString() ?? string.Empty : string.Empty,
                };
                lock (_lock)
                {
                    _profile = profile;
                    StoredAccount stored = LoadStored();
                    if (!string.IsNullOrEmpty(stored.Bearer) && (stored.DisplayName != profile.DisplayName || stored.Email != profile.Email || stored.EmailVerified != profile.EmailVerified))
                    {
                        stored.DisplayName = profile.DisplayName;
                        stored.Email = profile.Email;
                        stored.EmailVerified = profile.EmailVerified;
                        SaveStored(stored);
                    }
                }

                status = OpenPakAccountStatus.Ok;
                return profile;
            }
            catch
            {
                status = OpenPakAccountStatus.Failed;
                return null;
            }
        }

        public static OpenPakAccountStatus ResendVerification()
        {
            string bearer = Bearer;
            if (string.IsNullOrEmpty(bearer))
            {
                return OpenPakAccountStatus.SignedOut;
            }

            OpenPakResponse response = SendToSite("POST", "/api/v1/me/verify/resend", "{}", bearer);
            return response.Status / 100 == 2 ? OpenPakAccountStatus.Ok : StatusFromResponse(response);
        }

        public static string LinkToken(out OpenPakAccountStatus status)
        {
            string bearer = Bearer;
            if (string.IsNullOrEmpty(bearer))
            {
                status = OpenPakAccountStatus.SignedOut;
                return string.Empty;
            }

            string body = JsonSerializer.Serialize(new Dictionary<string, string> { ["client_id"] = LinkClientId });
            OpenPakResponse response = SendToSite("POST", "/api/v1/me/switch/link", body, bearer);
            if (response.Status / 100 != 2)
            {
                status = StatusFromResponse(response);
                return string.Empty;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(response.Body);
                if (doc.RootElement.TryGetProperty("id_token", out JsonElement token) && token.ValueKind == JsonValueKind.String)
                {
                    status = OpenPakAccountStatus.Ok;
                    return token.GetString() ?? string.Empty;
                }
            }
            catch
            {
            }

            status = OpenPakAccountStatus.Failed;
            return string.Empty;
        }

        public static void SignOut()
        {
            string bearer = Bearer;
            if (!string.IsNullOrEmpty(bearer))
            {
                try
                {
                    SendToSite("DELETE", "/api/v1/token", string.Empty, bearer);
                }
                catch
                {
                }
            }

            SaveStored(new StoredAccount());
            lock (_lock)
            {
                _profile = new OpenPakWebProfile();
            }

            Logger.Info?.Print(LogClass.Application, "[OpenPak] account: signed out");
        }

        public static async Task<string> LinkCurrentUserAsync(string uid)
        {
            if (string.IsNullOrEmpty(uid))
            {
                uid = OpenPakConfig.ProfileId();
            }

            if (string.IsNullOrEmpty(uid))
            {
                return "no firmware user is open";
            }

            if (!HasAccount)
            {
                return "not signed in to OpenPak";
            }

            OpenPakAccountStatus status;
            string token = LinkToken(out status);
            if (string.IsNullOrEmpty(token))
            {
                return status.ToString();
            }

            string error = await OpenPakSession.LinkAsync(uid, token);
            if (string.IsNullOrEmpty(error))
            {
                SetLinkedUid(uid);
            }

            return error;
        }
    }
}
