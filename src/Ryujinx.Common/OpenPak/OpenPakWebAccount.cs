using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
        public string AccountId { get; set; } = string.Empty;
        public bool EmailVerified { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string FriendCode { get; set; } = string.Empty;
    }

    public sealed class OpenPakWebAccountInfo
    {
        public string AccountId { get; init; } = string.Empty;
        public string LinkedUid { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public bool EmailVerified { get; init; }
        public string Nickname { get; init; } = string.Empty;
        public string FriendCode { get; init; } = string.Empty;
        public ulong Pid { get; init; }
        public string MiiData { get; init; } = string.Empty;
    }

    public static class OpenPakWebAccount
    {
        private const string LinkClientId = "6ffd70c434d303c8";
        private static readonly object _lock = new();
        private static readonly JsonSerializerOptions _json = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
        };

        private static OpenPakWebProfile _profile = new();

        private sealed class StoredAccount
        {
            public string Bearer { get; set; } = string.Empty;
            public string ExpiresAt { get; set; } = string.Empty;
            public string AccountId { get; set; } = string.Empty;
            public string LinkedUid { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            public string Email { get; set; } = string.Empty;
            public bool EmailVerified { get; set; }
            public string Nickname { get; set; } = string.Empty;
            public string FriendCode { get; set; } = string.Empty;
            public ulong Pid { get; set; }
            public string MiiData { get; set; } = string.Empty;

            [JsonIgnore]
            public bool NeedsFreshProfile { get; set; }
        }

        private sealed class AccountFile
        {
            public string Active { get; set; } = string.Empty;
            public List<StoredAccount> Accounts { get; set; } = [];
        }

        private static readonly List<StoredAccount> _accounts = [];
        private static StoredAccount _active;
        private static bool _loaded;

        private static string KeyOf(StoredAccount account)
        {
            if (!string.IsNullOrEmpty(account.LinkedUid))
            {
                return "uid:" + account.LinkedUid.Trim().ToLowerInvariant();
            }

            if (!string.IsNullOrEmpty(account.AccountId))
            {
                return "acct:" + account.AccountId.Trim().ToLowerInvariant();
            }

            if (!string.IsNullOrEmpty(account.Email))
            {
                return "mail:" + account.Email.Trim().ToLowerInvariant();
            }

            return "token:" + account.Bearer;
        }

        private static StoredAccount Normalize(StoredAccount account)
        {
            account.Bearer ??= string.Empty;
            account.ExpiresAt ??= string.Empty;
            account.AccountId ??= string.Empty;
            account.LinkedUid ??= string.Empty;
            account.DisplayName ??= string.Empty;
            account.Email ??= string.Empty;
            account.Nickname ??= string.Empty;
            account.FriendCode ??= string.Empty;
            account.MiiData ??= string.Empty;
            return account;
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            _accounts.Clear();
            _active = null;

            string text = OpenPakConfig.ReadFile(OpenPakConfig.AccountPath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                bool hasAccounts = (root.TryGetProperty("Accounts", out JsonElement accounts) || root.TryGetProperty("accounts", out accounts))
                    && accounts.ValueKind == JsonValueKind.Array;

                if (hasAccounts)
                {
                    AccountFile file = JsonSerializer.Deserialize<AccountFile>(text, _json) ?? new AccountFile();
                    foreach (StoredAccount account in file.Accounts ?? [])
                    {
                        if (account != null && !string.IsNullOrEmpty(account.Bearer))
                        {
                            _accounts.Add(Normalize(account));
                        }
                    }

                    _active = _accounts.FirstOrDefault(account => KeyOf(account) == file.Active)
                        ?? _accounts.FirstOrDefault(account =>
                            !string.IsNullOrEmpty(account.Email) &&
                            "mail:" + account.Email.Trim().ToLowerInvariant() == file.Active)
                        ?? _accounts.FirstOrDefault(account => "token:" + account.Bearer == file.Active)
                        ?? _accounts.FirstOrDefault(account => !string.IsNullOrEmpty(account.LinkedUid))
                        ?? _accounts.FirstOrDefault();
                }
                else
                {
                    StoredAccount legacy = JsonSerializer.Deserialize<StoredAccount>(text, _json);
                    if (legacy != null && !string.IsNullOrEmpty(legacy.Bearer))
                    {
                        _accounts.Add(Normalize(legacy));
                        _active = _accounts[0];
                    }
                }
            }
            catch
            {
                _accounts.Clear();
                _active = null;
            }
        }

        private static void SaveLocked()
        {
            if (_accounts.Count == 0)
            {
                _active = null;
                try
                {
                    File.Delete(OpenPakConfig.AccountPath);
                }
                catch
                {
                }

                return;
            }

            if (_active == null || !_accounts.Contains(_active))
            {
                _active = _accounts.FirstOrDefault(account => !string.IsNullOrEmpty(account.LinkedUid)) ?? _accounts[0];
            }

            AccountFile file = new()
            {
                Active = KeyOf(_active),
                Accounts = _accounts.Where(account => !string.IsNullOrEmpty(account.Bearer)).ToList(),
            };

            OpenPakConfig.WriteAtomically(OpenPakConfig.AccountPath, JsonSerializer.Serialize(file, _json));
        }

        private static StoredAccount FindAccountLocked(OpenPakWebProfile profile, string loginEmail)
        {
            if (!string.IsNullOrEmpty(profile?.AccountId))
            {
                StoredAccount byId = _accounts.FirstOrDefault(account =>
                    !string.IsNullOrEmpty(account.AccountId) &&
                    account.AccountId.Equals(profile.AccountId.Trim(), StringComparison.OrdinalIgnoreCase));

                if (byId != null)
                {
                    return byId;
                }
            }

            string email = !string.IsNullOrEmpty(profile?.Email) ? profile.Email : loginEmail;
            if (string.IsNullOrWhiteSpace(email))
            {
                return null;
            }

            // Accounts created before the website exposed account_id have no stable id yet.
            // Match only those legacy records, and never merge two accounts that already have ids.
            List<StoredAccount> legacy = _accounts.Where(account =>
                string.IsNullOrEmpty(account.AccountId) &&
                !string.IsNullOrEmpty(account.Email) &&
                account.Email.Equals(email.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

            return legacy.Count == 1 ? legacy[0] : null;
        }

        private static string NormalizeFriendCode(string code)
        {
            if (string.IsNullOrEmpty(code))
            {
                return string.Empty;
            }

            StringBuilder digits = new();
            foreach (char c in code)
            {
                if (char.IsDigit(c))
                {
                    digits.Append(c);
                }
            }

            return digits.ToString();
        }

        private static bool IsStaleProfileLinkLocked(StoredAccount account, OpenPakWebProfile profile)
        {
            if (account == null || string.IsNullOrEmpty(account.LinkedUid) || string.IsNullOrEmpty(profile?.FriendCode))
            {
                return false;
            }

            string local = OpenPakSession.FriendCode(account.LinkedUid);
            if (string.IsNullOrEmpty(local))
            {
                local = account.FriendCode;
            }

            if (string.IsNullOrEmpty(local))
            {
                return false;
            }

            return !string.Equals(NormalizeFriendCode(local), NormalizeFriendCode(profile.FriendCode), StringComparison.Ordinal);
        }

        private static void ApplyProfileLocked(StoredAccount account, OpenPakWebProfile profile, string bearer, string expiresAt, string loginEmail)
        {
            account.Bearer = bearer;
            account.ExpiresAt = expiresAt ?? string.Empty;
            if (!string.IsNullOrEmpty(profile?.AccountId))
            {
                account.AccountId = profile.AccountId.Trim();
            }

            if (!string.IsNullOrEmpty(profile?.DisplayName))
            {
                account.DisplayName = profile.DisplayName;
            }

            if (!string.IsNullOrEmpty(profile?.Email))
            {
                account.Email = profile.Email.Trim();
            }
            else if (!string.IsNullOrEmpty(loginEmail))
            {
                account.Email = loginEmail.Trim();
            }

            if (profile != null)
            {
                account.EmailVerified = profile.EmailVerified;
            }
        }

        private static OpenPakWebAccountInfo ToInfo(StoredAccount account)
        {
            if (account == null)
            {
                return null;
            }

            return new OpenPakWebAccountInfo
            {
                AccountId = account.AccountId ?? string.Empty,
                LinkedUid = account.LinkedUid ?? string.Empty,
                DisplayName = account.DisplayName ?? string.Empty,
                Email = account.Email ?? string.Empty,
                EmailVerified = account.EmailVerified,
                Nickname = account.Nickname ?? string.Empty,
                FriendCode = account.FriendCode ?? string.Empty,
                Pid = account.Pid,
                MiiData = account.MiiData ?? string.Empty,
            };
        }

        private static StoredAccount ActiveLocked()
        {
            EnsureLoadedLocked();
            return _active;
        }

        public static bool HasAccount
        {
            get
            {
                lock (_lock)
                {
                    return !string.IsNullOrEmpty(ActiveLocked()?.Bearer);
                }
            }
        }

        public static string Bearer
        {
            get
            {
                lock (_lock)
                {
                    return ActiveLocked()?.Bearer ?? string.Empty;
                }
            }
        }

        public static string LinkedUid
        {
            get
            {
                lock (_lock)
                {
                    return ActiveLocked()?.LinkedUid ?? string.Empty;
                }
            }
        }

        public static string DisplayName
        {
            get
            {
                lock (_lock)
                {
                    StoredAccount active = ActiveLocked();
                    if (!string.IsNullOrEmpty(_profile.DisplayName))
                    {
                        return _profile.DisplayName;
                    }

                    return active?.DisplayName ?? string.Empty;
                }
            }
        }

        public static string Email
        {
            get
            {
                lock (_lock)
                {
                    StoredAccount active = ActiveLocked();
                    if (!string.IsNullOrEmpty(_profile.Email))
                    {
                        return _profile.Email;
                    }

                    return active?.Email ?? string.Empty;
                }
            }
        }

        public static bool EmailVerified
        {
            get
            {
                lock (_lock)
                {
                    StoredAccount active = ActiveLocked();
                    return _profile.EmailVerified || (active?.EmailVerified ?? false);
                }
            }
        }

        public static OpenPakWebAccountInfo ActiveInfo
        {
            get
            {
                lock (_lock)
                {
                    return ToInfo(ActiveLocked());
                }
            }
        }

        public static IReadOnlyList<OpenPakWebAccountInfo> Accounts
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    return _accounts
                        .Where(account => !string.IsNullOrEmpty(account.Bearer) && !string.IsNullOrEmpty(account.LinkedUid))
                        .Select(ToInfo)
                        .ToList();
                }
            }
        }

        public static int StoredCount
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    return _accounts.Count(account => !string.IsNullOrEmpty(account.Bearer));
                }
            }
        }

        public static bool ActiveNeedsFreshProfile
        {
            get
            {
                lock (_lock)
                {
                    return ActiveLocked()?.NeedsFreshProfile ?? false;
                }
            }
        }

        public static bool ActivateByProfile(string linkedUid)
        {
            if (string.IsNullOrEmpty(linkedUid))
            {
                return false;
            }

            lock (_lock)
            {
                EnsureLoadedLocked();
                StoredAccount account = _accounts.FirstOrDefault(item =>
                    !string.IsNullOrEmpty(item.Bearer) &&
                    string.Equals(item.LinkedUid, linkedUid, StringComparison.OrdinalIgnoreCase));

                if (account == null)
                {
                    return false;
                }

                if (ReferenceEquals(_active, account))
                {
                    return true;
                }

                _active = account;
                _profile = new OpenPakWebProfile();
                SaveLocked();
                return true;
            }
        }

        public static bool SetLinkedUid(string uid)
        {
            uid = (uid ?? string.Empty).Trim();

            lock (_lock)
            {
                StoredAccount account = ActiveLocked();
                if (account == null || string.IsNullOrEmpty(account.Bearer))
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(uid))
                {
                    StoredAccount other = _accounts.FirstOrDefault(item =>
                        !ReferenceEquals(item, account) &&
                        !string.IsNullOrEmpty(item.Bearer) &&
                        string.Equals(item.LinkedUid, uid, StringComparison.OrdinalIgnoreCase));

                    if (other != null)
                    {
                        Logger.Warning?.Print(LogClass.Application, "[OpenPak] account: profile is already bound to another account");
                        return false;
                    }
                }

                if (string.Equals(account.LinkedUid, uid, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(uid))
                    {
                        account.NeedsFreshProfile = false;
                    }

                    return true;
                }

                account.LinkedUid = uid;
                if (!string.IsNullOrEmpty(uid))
                {
                    account.NeedsFreshProfile = false;
                }

                SaveLocked();
                return true;
            }
        }

        private static bool ApplyMetadata(StoredAccount account, string nickname, string friendCode, ulong pid, string miiData, string displayName)
        {
            if (account == null)
            {
                return false;
            }

            bool changed = false;

            if (nickname != null && account.Nickname != nickname)
            {
                account.Nickname = nickname;
                changed = true;
            }

            if (friendCode != null && account.FriendCode != friendCode)
            {
                account.FriendCode = friendCode;
                changed = true;
            }

            if (pid > 0 && account.Pid != pid)
            {
                account.Pid = pid;
                changed = true;
            }

            if (miiData != null && account.MiiData != miiData)
            {
                account.MiiData = miiData;
                changed = true;
            }

            if (displayName != null && account.DisplayName != displayName)
            {
                account.DisplayName = displayName;
                changed = true;
            }

            return changed;
        }

        public static void UpdateActiveMetadata(string nickname = null, string friendCode = null, ulong pid = 0, string miiData = null, string displayName = null)
        {
            lock (_lock)
            {
                StoredAccount account = ActiveLocked();
                if (account == null || string.IsNullOrEmpty(account.Bearer))
                {
                    return;
                }

                if (ApplyMetadata(account, nickname, friendCode, pid, miiData, displayName))
                {
                    SaveLocked();
                }
            }
        }

        public static void UpdateMetadataForProfile(string uid, string nickname = null, string friendCode = null, ulong pid = 0, string miiData = null)
        {
            if (string.IsNullOrEmpty(uid))
            {
                return;
            }

            lock (_lock)
            {
                EnsureLoadedLocked();
                StoredAccount account = _accounts.FirstOrDefault(item =>
                    !string.IsNullOrEmpty(item.Bearer) &&
                    !string.IsNullOrEmpty(item.LinkedUid) &&
                    string.Equals(item.LinkedUid, uid, StringComparison.OrdinalIgnoreCase));

                if (account == null)
                {
                    return;
                }

                if (ApplyMetadata(account, nickname, friendCode, pid, miiData, null))
                {
                    SaveLocked();
                }
            }
        }

        private static StoredAccount NextActiveLocked()
        {
            return _accounts.FirstOrDefault(account => !string.IsNullOrEmpty(account.Bearer) && !string.IsNullOrEmpty(account.LinkedUid))
                ?? _accounts.FirstOrDefault(account => !string.IsNullOrEmpty(account.Bearer));
        }

        public static void RollbackSignIn(string previousLinkedUid)
        {
            lock (_lock)
            {
                EnsureLoadedLocked();

                if (_active != null && string.IsNullOrEmpty(_active.LinkedUid))
                {
                    _accounts.Remove(_active);
                }

                StoredAccount previous = null;
                if (!string.IsNullOrEmpty(previousLinkedUid))
                {
                    previous = _accounts.FirstOrDefault(account =>
                        !string.IsNullOrEmpty(account.Bearer) &&
                        string.Equals(account.LinkedUid, previousLinkedUid, StringComparison.OrdinalIgnoreCase));
                }

                _active = previous ?? NextActiveLocked();
                _profile = new OpenPakWebProfile();
                SaveLocked();
            }
        }

        public static bool UnbindProfile(string uid)
        {
            if (string.IsNullOrEmpty(uid))
            {
                return false;
            }

            lock (_lock)
            {
                EnsureLoadedLocked();
                StoredAccount account = _accounts.FirstOrDefault(item =>
                    !string.IsNullOrEmpty(item.Bearer) &&
                    !string.IsNullOrEmpty(item.LinkedUid) &&
                    string.Equals(item.LinkedUid, uid, StringComparison.OrdinalIgnoreCase));

                if (account == null)
                {
                    return false;
                }

                account.LinkedUid = string.Empty;
                account.NeedsFreshProfile = true;

                if (ReferenceEquals(_active, account))
                {
                    StoredAccount next = _accounts.FirstOrDefault(item =>
                        !ReferenceEquals(item, account) &&
                        !string.IsNullOrEmpty(item.Bearer) &&
                        !string.IsNullOrEmpty(item.LinkedUid));

                    if (next != null)
                    {
                        _active = next;
                        _profile = new OpenPakWebProfile();
                    }
                }

                SaveLocked();
                return true;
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

        private static OpenPakResponse SendToSite(string method, string path, string body, string bearer = "")
        {
            string site = OpenPakNetworkProfile.Site();
            Uri uri = new(site);
            List<KeyValuePair<string, string>> headers = [new("Accept", "application/json")];
            if (!string.IsNullOrEmpty(bearer))
            {
                headers.Add(new("Authorization", "Bearer " + bearer));
            }

            return OpenPakHttp.SendPublic(method, uri, path, string.IsNullOrEmpty(body) ? string.Empty : "application/json",
                string.IsNullOrEmpty(body) ? null : Encoding.UTF8.GetBytes(body), headers);
        }

        public static OpenPakAccountStatus SignIn(string email, string password)
        {
            string body = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["email"] = email ?? string.Empty,
                ["password"] = password ?? string.Empty,
            });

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

                string bearer = token.GetString() ?? string.Empty;
                string expiresAt = doc.RootElement.TryGetProperty("expires_at", out JsonElement expires) && expires.ValueKind == JsonValueKind.String
                    ? expires.GetString() ?? string.Empty
                    : string.Empty;

                OpenPakWebProfile profile = FetchProfile(bearer, out OpenPakAccountStatus profileStatus);
                if (profile == null)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] account: profile lookup failed ({profileStatus})");
                    return profileStatus == OpenPakAccountStatus.Ok ? OpenPakAccountStatus.Failed : profileStatus;
                }

                lock (_lock)
                {
                    EnsureLoadedLocked();
                    StoredAccount account = FindAccountLocked(profile, email);
                    if (account == null)
                    {
                        account = new StoredAccount();
                        _accounts.Add(account);
                    }
                    else if (IsStaleProfileLinkLocked(account, profile))
                    {
                        Logger.Warning?.Print(LogClass.Application, "[OpenPak] account: local profile link did not match this account; a new profile will be created");
                        account.LinkedUid = string.Empty;
                        account.Nickname = string.Empty;
                        account.FriendCode = string.Empty;
                        account.Pid = 0;
                        account.MiiData = string.Empty;
                        account.NeedsFreshProfile = true;
                    }
                    else
                    {
                        account.NeedsFreshProfile = false;
                    }

                    ApplyProfileLocked(account, profile, bearer, expiresAt, email);
                    _active = account;
                    _profile = profile;
                    SaveLocked();
                }

                Logger.Info?.Print(LogClass.Application, "[OpenPak] account: signed in");
                return OpenPakAccountStatus.Ok;
            }
            catch
            {
                return OpenPakAccountStatus.Failed;
            }
        }

        private static OpenPakWebProfile FetchProfile(string bearer, out OpenPakAccountStatus status)
        {
            if (string.IsNullOrEmpty(bearer))
            {
                status = OpenPakAccountStatus.SignedOut;
                return null;
            }

            OpenPakResponse response = SendToSite("GET", "/api/v1/me", string.Empty, bearer);
            if (response.Status != 200)
            {
                status = StatusFromResponse(response);
                return null;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(response.Body);
                JsonElement root = doc.RootElement;
                OpenPakWebProfile profile = new()
                {
                    AccountId = root.TryGetProperty("account_id", out JsonElement accountId) && accountId.ValueKind == JsonValueKind.String ? accountId.GetString() ?? string.Empty : string.Empty,
                    EmailVerified = root.TryGetProperty("email_verified", out JsonElement verified) && verified.ValueKind == JsonValueKind.True,
                    DisplayName = root.TryGetProperty("display_name", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty,
                    Email = root.TryGetProperty("email", out JsonElement email) && email.ValueKind == JsonValueKind.String ? email.GetString() ?? string.Empty : string.Empty,
                    FriendCode = root.TryGetProperty("friend_code", out JsonElement friendCode) && friendCode.ValueKind == JsonValueKind.String ? friendCode.GetString() ?? string.Empty : string.Empty,
                };

                status = OpenPakAccountStatus.Ok;
                return profile;
            }
            catch
            {
                status = OpenPakAccountStatus.Failed;
                return null;
            }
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
            string bearer;
            lock (_lock)
            {
                bearer = ActiveLocked()?.Bearer;
            }

            if (string.IsNullOrEmpty(bearer))
            {
                status = OpenPakAccountStatus.SignedOut;
                return null;
            }

            OpenPakWebProfile profile = FetchProfile(bearer, out status);
            if (profile == null)
            {
                return null;
            }

            lock (_lock)
            {
                StoredAccount stored = _accounts.FirstOrDefault(account => account.Bearer == bearer);
                if (stored != null)
                {
                    if (!string.IsNullOrEmpty(profile.AccountId))
                    {
                        stored.AccountId = profile.AccountId.Trim();
                    }

                    if (!string.IsNullOrEmpty(profile.DisplayName))
                    {
                        stored.DisplayName = profile.DisplayName;
                    }

                    if (!string.IsNullOrEmpty(profile.Email))
                    {
                        stored.Email = profile.Email;
                    }

                    stored.EmailVerified = profile.EmailVerified;
                    SaveLocked();
                }

                if (_active?.Bearer == bearer)
                {
                    _profile = profile;
                }
            }

            return profile;
        }

        public static OpenPakAccountStatus ResendVerification()
        {
            return ResendVerification(Bearer);
        }

        public static OpenPakAccountStatus ResendVerification(string bearer)
        {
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

        private static void Revoke(string bearer)
        {
            if (string.IsNullOrEmpty(bearer))
            {
                return;
            }

            try
            {
                SendToSite("DELETE", "/api/v1/token", string.Empty, bearer);
            }
            catch
            {
            }
        }

        public static void SignOutActive()
        {
            StoredAccount account;
            lock (_lock)
            {
                EnsureLoadedLocked();
                account = _active;
                if (account == null)
                {
                    return;
                }

                _accounts.Remove(account);
                _active = NextActiveLocked();
                _profile = new OpenPakWebProfile();
                SaveLocked();
            }

            Revoke(account.Bearer);
            Logger.Info?.Print(LogClass.Application, "[OpenPak] account: signed out");
        }

        public static void SignOut()
        {
            SignOutActive();
        }

        public static void SignOutAll()
        {
            List<StoredAccount> accounts;
            lock (_lock)
            {
                EnsureLoadedLocked();
                accounts = [.. _accounts];
                _accounts.Clear();
                _active = null;
                _profile = new OpenPakWebProfile();
                SaveLocked();
            }

            foreach (StoredAccount account in accounts)
            {
                Revoke(account.Bearer);
            }

            Logger.Info?.Print(LogClass.Application, "[OpenPak] account: signed out of all accounts");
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

            lock (_lock)
            {
                EnsureLoadedLocked();
                if (_active == null || string.IsNullOrEmpty(_active.Bearer))
                {
                    return "not signed in to OpenPak";
                }

                StoredAccount other = _accounts.FirstOrDefault(account =>
                    !ReferenceEquals(account, _active) &&
                    !string.IsNullOrEmpty(account.Bearer) &&
                    !string.IsNullOrEmpty(account.LinkedUid) &&
                    string.Equals(account.LinkedUid, uid, StringComparison.OrdinalIgnoreCase));

                if (other != null)
                {
                    return "this profile is already linked to another OpenPak account";
                }
            }

            OpenPakAccountStatus status;
            string token = LinkToken(out status);
            if (string.IsNullOrEmpty(token))
            {
                return status.ToString();
            }

            string error = await OpenPakSession.LinkAsync(uid, token);
            if (string.IsNullOrEmpty(error) && !SetLinkedUid(uid))
            {
                error = "could not bind this profile to the OpenPak account";
            }

            return error;
        }
    }
}
