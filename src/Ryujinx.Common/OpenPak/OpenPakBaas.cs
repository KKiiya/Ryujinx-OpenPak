using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Ryujinx.OpenPak
{
    public sealed class OpenPakPlayLog
    {
        public ulong ApplicationId { get; set; }
        public byte AcdIndex { get; set; }
        public ulong PresenceGroupId { get; set; }
        public long TotalPlayCount { get; set; }
        public long TotalPlayTime { get; set; }
        public long FirstPlayedAt { get; set; }
        public long LastPlayedAt { get; set; }
    }

    public sealed class OpenPakRoute
    {
        public ulong ApplicationId { get; set; }
        public byte AcdIndex { get; set; }
        public ulong PresenceGroupId { get; set; }
        public string CatalogId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Language { get; set; } = string.Empty;
        public string MiiName { get; set; } = string.Empty;
        public string MiiImageUrlParam { get; set; } = string.Empty;
    }

    public sealed class OpenPakBaasFriend
    {
        public ulong Id { get; set; }
        public string Nickname { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        public int State { get; set; }
        public long UpdatedAt { get; set; }
        public ulong ApplicationId { get; set; }
        public ulong PresenceGroupId { get; set; }
        public byte AcdIndex { get; set; }
        public string AppField { get; set; } = string.Empty;
        public bool IsFavorite { get; set; }
        public bool IsNewly { get; set; }
        public bool IsOnlineNotification { get; set; }
        public long CreatedAt { get; set; }
        public string Note { get; set; } = string.Empty;
        public int Channel { get; set; }
        public OpenPakRoute Route { get; set; } = new();
        public List<OpenPakPlayLog> PlayLog { get; set; } = [];
    }

    public sealed class OpenPakBaasRequest
    {
        public ulong Id { get; set; }
        public int Channel { get; set; }
        public int State { get; set; }
        public ulong OtherId { get; set; }
        public string Nickname { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        public long CreatedAt { get; set; }
        public bool Read { get; set; }
        public OpenPakRoute Route { get; set; } = new();
    }

    public sealed class OpenPakBaasUser
    {
        public ulong Id { get; set; }
        public string Nickname { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        public List<OpenPakPlayLog> PlayLog { get; set; } = [];
    }

    public sealed class OpenPakBaasUserSetting
    {
        public ulong Id { get; set; }
        public string Nickname { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        public int PresencePermission { get; set; }
        public int PlayLogPermission { get; set; }
        public bool FriendRequestReception { get; set; }
        public string FriendCode { get; set; } = string.Empty;
        public long FriendCodeRegenerableAt { get; set; }
        public string PlayLogText { get; set; } = string.Empty;
        public List<OpenPakPlayLog> PlayLog { get; set; } = [];
    }

    public sealed class OpenPakBaasBlock
    {
        public ulong Id { get; set; }
        public string Nickname { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        public long CreatedAt { get; set; }
        public int Reason { get; set; }
        public OpenPakRoute Route { get; set; } = new();
    }

    public sealed class OpenPakBaasInvitation
    {
        public ulong Id { get; set; }
        public ulong GroupId { get; set; }
        public ulong SenderId { get; set; }
        public ulong ApplicationId { get; set; }
        public ulong ApplicationGroupId { get; set; }
        public byte AcdIndex { get; set; }
        public byte[] ApplicationData { get; set; } = Array.Empty<byte>();
        public long CreatedAt { get; set; }
        public bool Read { get; set; }
        public bool ApplicationIdMatch { get; set; }
    }

    public sealed class OpenPakBaasInvitationGroup
    {
        public ulong Id { get; set; }
        public ulong SenderId { get; set; }
        public List<ulong> Receivers { get; set; } = [];
        public ulong ApplicationId { get; set; }
        public ulong ApplicationGroupId { get; set; }
        public byte AcdIndex { get; set; }
        public List<string> Messages { get; set; } = [];
        public byte[] ApplicationData { get; set; } = Array.Empty<byte>();
        public long CreatedAt { get; set; }
        public bool ApplicationIdMatch { get; set; }
    }

    public sealed class OpenPakBaasRelationship
    {
        public bool IsFriend { get; set; }
        public bool IsBlocking { get; set; }
        public bool IsRequestSent { get; set; }
    }

    public sealed class OpenPakBaasSendRequest
    {
        public ulong TargetId { get; set; }
        public string Channel { get; set; } = string.Empty;
        public ulong ApplicationId { get; set; }
        public byte AcdIndex { get; set; }
        public ulong PresenceGroupId { get; set; }
        public string TargetName { get; set; } = string.Empty;
        public string TargetLanguage { get; set; } = string.Empty;
        public string OwnName { get; set; } = string.Empty;
        public string OwnLanguage { get; set; } = string.Empty;
        public string CatalogId { get; set; } = string.Empty;
        public string MiiName { get; set; } = string.Empty;
        public string MiiImageUrlParam { get; set; } = string.Empty;
    }

    public sealed class OpenPakBaasReply
    {
        public int Status { get; init; }
        public string Body { get; init; } = string.Empty;
        public bool Success => Status is >= 200 and < 300;
    }

    public static class OpenPakBaas
    {
        public const string BaasHost = "e0d67c509fb203858ebcb2fe3f88c2aa.baas.nintendo.com";
        public const string FiveHost = "app.lp1.five.nintendo.net";
        public const string JsonType = "application/json";
        public const string JsonPatch = "application/json-patch+json";
        public const string FormType = "application/x-www-form-urlencoded";
        public const int Ok = 0;
        public const int InvalidArgument = 2;
        public const int TooLarge = 12;
        public const int FriendNotFound = 2411;
        public const int Unknown = 3999;

        public static readonly string[] Channels =
        [
            "NX_FACED", "FRIEND_CODE", "IN_APP", "NINTENDO_ACCOUNT", "3DS",
            "NNID", "FACEBOOK", "TWITTER", "WECHAT", "CAMPUS",
        ];

        public static readonly string[] MessageLanguages =
        [
            "en-US", "en-GB", "ja", "fr", "de", "es-419", "es", "it",
            "nl", "fr-CA", "pt", "ru", "zh-Hans", "zh-Hant", "ko", "pt-BR",
        ];

        private static readonly string[] RequestStates = ["PENDING", "CANCELED", "AUTHORIZED", "REJECTED", "EXPIRED"];
        private static readonly TimeSpan ListCooldown = TimeSpan.FromSeconds(30);

        private sealed class State
        {
            public readonly object Mutex = new();
            public readonly object CacheMutex = new();
            public string UserId = string.Empty;
            public List<OpenPakBaasFriend> Friends = [];
            public bool FriendsSynced;
            public DateTime FriendsSyncedAt;
            public string FriendsSignature;
            public List<OpenPakBaasBlock> Blocks = [];
            public bool BlocksSynced;
            public OpenPakBaasUserSetting Setting;
            public List<OpenPakBaasRequest> InboxRequests = [];
            public List<OpenPakBaasRequest> OutboxRequests = [];
            public int UnreadRequests;
            public List<OpenPakBaasInvitation> Invitations = [];
            public Dictionary<ulong, OpenPakBaasInvitationGroup> Groups = [];
            public Dictionary<ulong, OpenPakBaasUser> Users = [];
            public HashSet<ulong> Warming = [];
            public Action OnFriendListChanged;
            public Action OnFriendRequestArrived;
        }

        private static readonly State S = new();

        private static readonly Queue<Action> _backgroundQueue = new();
        private static readonly object _workerLock = new();
        private static Thread _workerThread;
        private static bool _workerStopping;

        public static string UserId()
        {
            lock (S.Mutex)
            {
                return S.UserId;
            }
        }

        public static bool Ready => !string.IsNullOrEmpty(UserId());

        public static void Attach(string userId)
        {
            lock (S.Mutex)
            {
                if (S.UserId != userId)
                {
                    ForgetLocked();
                }

                S.UserId = userId ?? string.Empty;
            }
        }

        public static void Detach()
        {
            lock (S.Mutex)
            {
                S.UserId = string.Empty;
                ForgetLocked();
            }
        }

        private static void ForgetLocked()
        {
            S.Friends = [];
            S.FriendsSynced = false;
            S.FriendsSyncedAt = default;
            S.FriendsSignature = null;
            S.Blocks = [];
            S.BlocksSynced = false;
            S.Setting = null;
            S.InboxRequests = [];
            S.OutboxRequests = [];
            S.UnreadRequests = 0;
            lock (S.CacheMutex)
            {
                S.Invitations = [];
                S.Groups.Clear();
                S.Users.Clear();
                S.Warming.Clear();
            }
        }

        public static void SetFriendListChangedHook(Action hook)
        {
            lock (S.Mutex)
            {
                S.OnFriendListChanged = hook;
            }
        }

        public static void NotifyFriendListChanged()
        {
            Action hook;
            lock (S.Mutex)
            {
                hook = S.OnFriendListChanged;
            }

            hook?.Invoke();
        }

        public static void SetFriendRequestArrivedHook(Action hook)
        {
            lock (S.Mutex)
            {
                S.OnFriendRequestArrived = hook;
            }
        }

        public static OpenPakBaasReply Send(string method, string host, string path, string contentType, string body)
        {
            if (!Ready)
            {
                return new OpenPakBaasReply();
            }

            OpenPakResponse response = OpenPakSession.SendAs(method, host, path, contentType, body);
            return new OpenPakBaasReply { Status = response.Status, Body = response.Body };
        }

        private static int FromStatus(int status)
        {
            if (status is >= 200 and < 300) return Ok;
            if (status == 302) return 3302;
            if (status is >= 300 and < 400) return 3399;
            if (status == 400) return 3400;
            if (status == 401 || status == 402) return 3499;
            if (status == 403) return 3403;
            if (status == 404) return 3404;
            if (status is >= 400 and < 500) return 3499;
            if (status == 500) return 3500;
            if (status == 501 || status == 502) return 3599;
            if (status == 503) return 3503;
            if (status == 504) return 3504;
            if (status is >= 500 and < 600) return 3599;
            return Unknown;
        }

        private static readonly Dictionary<(int, string), int> BaasErrors = new()
        {
            [(400, "invalid_params")] = 2001,
            [(400, "invalid_request")] = 2002,
            [(400, "invalid_operation")] = 2003,
            [(400, "sender_friend_capacity_is_full")] = 2004,
            [(400, "receiver_friend_capacity_is_full")] = 2005,
            [(401, "invalid_token")] = 2011,
            [(403, "insufficient_scope")] = 2021,
            [(403, "forbidden")] = 2022,
            [(403, "operation_is_not_permitted")] = 2023,
            [(404, "resource_is_not_found")] = 2031,
            [(405, "method_not_allowed")] = 2041,
            [(406, "not_acceptable_language")] = 2051,
            [(409, "resource_already_exists")] = 2061,
            [(409, "resource_duplicated")] = 2062,
            [(400, "receiver_must_be_different_from_sender")] = 5,
            [(400, "target_user_must_be_different_from_user")] = 5,
            [(400, "could_not_retrieve_sender")] = 2212,
            [(400, "could_not_retrieve_receiver")] = 2222,
            [(400, "could_not_retrieve_target_user")] = 2223,
            [(404, "deleted_user")] = 2224,
            [(400, "sender_and_receiver_are_already_friends")] = 2501,
            [(409, "sender_blocks_receiver")] = 2506,
            [(400, "could_not_send_request")] = 2507,
            [(400, "sender_is_in_cool_time")] = 2508,
            [(400, "friend_request_in_cool_time")] = 2509,
            [(409, "user_block_capacity_is_full")] = 2702,
            [(400, "invalid_friend_code_format")] = 2801,
            [(412, "precondition_failed")] = 2201,
            [(422, "friend_code_unregenerable_state")] = 2301,
            [(500, "internal_server_error")] = 2101,
            [(503, "under_maintenance")] = 2111,
        };

        public static int BaasError(OpenPakBaasReply reply)
        {
            if (reply.Success) return Ok;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("status", out JsonElement statusElement) &&
                    statusElement.ValueKind == JsonValueKind.Number && statusElement.TryGetInt32(out int status) &&
                    root.TryGetProperty("errorCode", out JsonElement errorCode) && errorCode.ValueKind == JsonValueKind.String)
                {
                    string text = errorCode.GetString() ?? string.Empty;
                    if (text.Length <= 0x3f && BaasErrors.TryGetValue((status, text), out int mapped))
                    {
                        return mapped;
                    }

                    return FromStatus(status);
                }
            }
            catch
            {
            }

            return FromStatus(reply.Status);
        }

        public static int FiveError(OpenPakBaasReply reply)
        {
            if (reply.Success) return Ok;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out JsonElement error) &&
                    error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("code", out JsonElement code) && code.ValueKind == JsonValueKind.String &&
                    error.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.String)
                {
                    string text = code.GetString() ?? string.Empty;
                    if (text.Length == 4 && int.TryParse(text, out int number) && number is >= 1 and <= 10)
                    {
                        return 2900 + number;
                    }

                    if (text.Length == 4)
                    {
                        return 2999;
                    }
                }
            }
            catch
            {
            }

            return FromStatus(reply.Status);
        }

        public static bool FriendListAvailable
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.FriendsSynced;
                }
            }
        }

        public static IReadOnlyList<OpenPakBaasFriend> Friends
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.Friends.ToArray();
                }
            }
        }

        public static OpenPakBaasFriend FindFriend(ulong id)
        {
            lock (S.Mutex)
            {
                return S.Friends.FirstOrDefault(f => f.Id == id);
            }
        }

        public static void UpdateFriend(ulong id, Action<OpenPakBaasFriend> change)
        {
            lock (S.Mutex)
            {
                OpenPakBaasFriend friend = S.Friends.FirstOrDefault(f => f.Id == id);
                if (friend != null)
                {
                    change(friend);
                }
            }
        }

        public static int SyncFriendList(bool force = false)
        {
            string userId;
            lock (S.Mutex)
            {
                userId = S.UserId;
                if (userId.Length == 0)
                {
                    return Unknown;
                }

                if (!force && S.FriendsSynced && DateTime.UtcNow - S.FriendsSyncedAt < ListCooldown)
                {
                    return Ok;
                }
            }

            (int error, JsonDocument doc) = GetJson(BaasHost, $"/2.0.0/users/{userId}/friends?count=300", five: false);
            if (error != Ok || doc == null)
            {
                doc?.Dispose();
                return error;
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                List<OpenPakBaasFriend> friends = ParseFriendList(root);
                string signature = root.TryGetProperty("items", out JsonElement items) ? items.GetRawText() : string.Empty;
                bool changed;
                lock (S.Mutex)
                {
                    changed = S.FriendsSignature != signature;
                    S.Friends = friends;
                    S.FriendsSignature = signature;
                    S.FriendsSynced = true;
                    S.FriendsSyncedAt = DateTime.UtcNow;
                }

                if (changed)
                {
                    NotifyFriendListChanged();
                }
            }

            return Ok;
        }

        public static int PatchFriend(ulong friendId, string op, string path, object value)
        {
            string body = JsonSerializer.Serialize(new[] { new Dictionary<string, object> { ["op"] = op, ["path"] = path, ["value"] = value } });
            OpenPakBaasReply reply = Send("PATCH", BaasHost, $"/2.0.0/users/{UserId()}/friends/{friendId:x16}", JsonPatch, body);
            if (!reply.Success)
            {
                return BaasError(reply);
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                OpenPakBaasFriend updated = ParseFriend(doc.RootElement);
                if (updated == null)
                {
                    return FriendNotFound;
                }

                lock (S.Mutex)
                {
                    int index = S.Friends.FindIndex(f => f.Id == friendId);
                    if (index >= 0)
                    {
                        S.Friends[index] = updated;
                    }
                }

                NotifyFriendListChanged();
                return Ok;
            }
            catch
            {
                return FriendNotFound;
            }
        }

        public static int DeleteFriend(ulong friendId)
        {
            OpenPakBaasReply reply = Send("DELETE", BaasHost, $"/2.0.0/users/{UserId()}/friends/{friendId:x16}", string.Empty, string.Empty);
            if (reply.Success)
            {
                SyncFriendList(true);
                return Ok;
            }

            int error = BaasError(reply);
            if (error == 2031 || error is >= 2220 and <= 2229)
            {
                lock (S.Mutex)
                {
                    S.Friends.RemoveAll(f => f.Id == friendId);
                }

                NotifyFriendListChanged();
                return FriendNotFound;
            }

            return error;
        }

        public static (int Error, List<OpenPakBaasUser> Users) FetchUsers(IEnumerable<ulong> ids)
        {
            List<string> unique = [];
            foreach (ulong id in ids)
            {
                string text = id.ToString("x16");
                if (unique.Count == 100)
                {
                    break;
                }

                if (!unique.Contains(text))
                {
                    unique.Add(text);
                }
            }

            if (unique.Count == 0)
            {
                return (Ok, []);
            }

            (int error, JsonDocument doc) = GetJson(BaasHost, $"/1.0.0/users?filter.id.$in={string.Join(",", unique)}", five: false);
            if (doc == null)
            {
                return (error, []);
            }

            using (doc)
            {
                return (error, error == Ok ? ParseUsers(doc.RootElement) : []);
            }
        }

        public static (int Error, OpenPakBaasUser User) UserByFriendCode(string friendCode)
        {
            (int error, JsonDocument doc) = GetJson(BaasHost,
                $"/1.0.0/users?filter.links.friendCode.id.$in={Uri.EscapeDataString(friendCode ?? string.Empty)}", five: false);
            if (doc == null)
            {
                return (error, null);
            }

            using (doc)
            {
                if (error != Ok)
                {
                    return (error, null);
                }

                List<OpenPakBaasUser> users = ParseUsers(doc.RootElement);
                return users.Count == 0 ? (2221, null) : (Ok, users[0]);
            }
        }

        public static (int Error, OpenPakBaasRelationship Relationship) FetchRelationship(ulong userId)
        {
            (int error, JsonDocument doc) = GetJson(BaasHost, $"/2.0.0/users/{UserId()}/relationships/{userId:x16}", five: false);
            if (doc == null)
            {
                return (error is 2031 or 3404 ? 2221 : error, null);
            }

            using (doc)
            {
                if (error != Ok)
                {
                    return (error, null);
                }

                return (Ok, ParseRelationship(doc.RootElement));
            }
        }

        public static IReadOnlyList<OpenPakBaasBlock> Blocks
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.Blocks.ToArray();
                }
            }
        }

        public static bool BlockListAvailable
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.BlocksSynced;
                }
            }
        }

        public static int SyncBlockList()
        {
            string userId = UserId();
            if (userId.Length == 0)
            {
                return Unknown;
            }

            (int error, JsonDocument doc) = GetJson(BaasHost, $"/1.0.0/users/{userId}/blocks?count=100", five: false);
            if (doc == null)
            {
                return error;
            }

            using (doc)
            {
                if (error != Ok)
                {
                    return error;
                }

                List<OpenPakBaasBlock> blocks = ParseBlocks(doc.RootElement);
                if (blocks == null)
                {
                    return Unknown;
                }

                lock (S.Mutex)
                {
                    S.Blocks = blocks;
                    S.BlocksSynced = true;
                }

                return Ok;
            }
        }

        private static string BlockReason(int reason) => reason switch
        {
            1 => "BAD_FRIEND_REQUEST",
            2 => "BAD_FRIEND",
            3 => "IN_APP",
            4 => "IN_CAMPUS",
            _ => null,
        };

        private static string BlockBody(ulong targetId, string reason, OpenPakRoute route)
        {
            Dictionary<string, object> self = new() { ["reason"] = reason };
            if (route != null)
            {
                self["route:appInfo:appId"] = route.ApplicationId.ToString("x16");
                self["route:appInfo:acdIndex"] = route.AcdIndex;
                self["route:appInfo:presenceGroupId"] = route.PresenceGroupId.ToString("x16");
                self["route:name"] = route.Name;
                self["route:name:language"] = route.Language;
            }

            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["targetUserId"] = targetId.ToString("x16"),
                ["extras"] = new Dictionary<string, object> { ["self"] = self },
            });
        }

        public static int BlockUser(ulong targetId, int reason, OpenPakRoute route = null)
        {
            if (!Ready)
            {
                return Unknown;
            }

            string reasonText = BlockReason(reason);
            if (reasonText == null || targetId == 0)
            {
                return InvalidArgument;
            }

            lock (S.Mutex)
            {
                if (S.Blocks.Count < 100 && S.Blocks.All(b => b.Id != targetId))
                {
                    OpenPakBaasFriend known = S.Friends.FirstOrDefault(f => f.Id == targetId);
                    S.Blocks.Add(new OpenPakBaasBlock
                    {
                        Id = targetId,
                        Nickname = known?.Nickname ?? string.Empty,
                        ThumbnailUrl = known?.ThumbnailUrl ?? string.Empty,
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        Reason = reason,
                        Route = route ?? new OpenPakRoute(),
                    });
                }
            }

            OpenPakBaasReply reply = Send("POST", BaasHost, $"/1.0.0/users/{UserId()}/blocks", JsonType, BlockBody(targetId, reasonText, route));
            if (!reply.Success)
            {
                SyncBlockList();
                int error = BaasError(reply);
                return error == 2031 ? 2213 : error == 2061 ? 2701 : error;
            }

            AfterBlockWrite();
            return Ok;
        }

        public static int UnblockUser(ulong targetId)
        {
            if (!Ready)
            {
                return Unknown;
            }

            lock (S.Mutex)
            {
                S.Blocks.RemoveAll(b => b.Id == targetId);
            }

            OpenPakBaasReply reply = Send("DELETE", BaasHost, $"/1.0.0/users/{UserId()}/blocks/{targetId:x16}", string.Empty, string.Empty);
            if (reply.Success)
            {
                AfterBlockWrite();
                return Ok;
            }

            int error = BaasError(reply);
            if (error == 2031 || error == 3404 || error is >= 2220 and <= 2229)
            {
                return 2711;
            }

            SyncBlockList();
            return error;
        }

        private static void AfterBlockWrite()
        {
            SyncBlockList();
            SyncFriendList(true);
            RefreshFriendRequests();
        }

        public static OpenPakBaasUserSetting OwnUserSetting
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.Setting;
                }
            }
        }

        public static int SyncUserSetting()
        {
            string userId = UserId();
            if (userId.Length == 0)
            {
                return Unknown;
            }

            (int error, JsonDocument doc) = GetJson(BaasHost, $"/1.0.0/users/{userId}", five: false);
            if (doc == null)
            {
                return error;
            }

            using (doc)
            {
                if (error != Ok)
                {
                    return error;
                }

                OpenPakBaasUserSetting setting = ParseUserSetting(doc.RootElement);
                if (setting == null)
                {
                    return Unknown;
                }

                bool hasCode = !string.IsNullOrEmpty(setting.FriendCode);
                lock (S.Mutex)
                {
                    S.Setting = setting;
                }

                return hasCode ? Ok : IssueFriendCode();
            }
        }

        public static int PatchUser(string body)
        {
            OpenPakBaasReply reply = Send("PATCH", BaasHost, $"/1.0.0/users/{UserId()}", JsonPatch, body);
            if (!reply.Success)
            {
                return BaasError(reply);
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                OpenPakBaasUserSetting setting = ParseUserSetting(doc.RootElement);
                if (setting != null)
                {
                    lock (S.Mutex)
                    {
                        S.Setting = setting;
                    }
                }
            }
            catch
            {
            }

            return Ok;
        }

        public static string UserPatchBody(string path, object value)
        {
            return JsonSerializer.Serialize(new[] { new Dictionary<string, object> { ["op"] = "replace", ["path"] = path, ["value"] = value } });
        }

        public static string PlayLogPermissionBody(int permission, string playLog)
        {
            (int Group, string Path)[] groups =
            [
                (1, "/extras/self/playLog"),
                (2, "/extras/favoriteFriends/playLog"),
                (3, "/extras/friends/playLog"),
                (5, "/extras/everyone/playLog"),
            ];

            List<Dictionary<string, object>> patch = [];
            foreach ((int group, string path) in groups)
            {
                patch.Add(new Dictionary<string, object>
                {
                    ["op"] = "add",
                    ["path"] = path,
                    ["value"] = group == permission ? (playLog ?? string.Empty) : string.Empty,
                });
            }

            return JsonSerializer.Serialize(patch);
        }

        public static int IssueFriendCode()
        {
            OpenPakBaasReply reply = Send("POST", BaasHost, $"/1.0.0/users/{UserId()}/generate_code", FormType, "type=NX");
            if (!reply.Success)
            {
                return BaasError(reply);
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                OpenPakBaasUserSetting setting = ParseUserSetting(doc.RootElement);
                if (setting != null)
                {
                    lock (S.Mutex)
                    {
                        S.Setting = setting;
                    }
                }
            }
            catch
            {
            }

            return Ok;
        }

        public static IReadOnlyList<OpenPakBaasInvitation> Invitations
        {
            get
            {
                lock (S.CacheMutex)
                {
                    return S.Invitations.ToArray();
                }
            }
        }

        public static OpenPakBaasInvitationGroup CachedInvitationGroup(ulong groupId)
        {
            lock (S.CacheMutex)
            {
                return S.Groups.TryGetValue(groupId, out OpenPakBaasInvitationGroup group) ? group : null;
            }
        }

        public static void RememberUser(OpenPakBaasUser user)
        {
            if (user == null || user.Id == 0)
            {
                return;
            }

            lock (S.CacheMutex)
            {
                S.Users[user.Id] = user;
            }
        }

        public static OpenPakBaasUser CachedUser(ulong id)
        {
            lock (S.CacheMutex)
            {
                return S.Users.TryGetValue(id, out OpenPakBaasUser user) ? user : null;
            }
        }

        public static (int Error, List<OpenPakBaasInvitation> Invitations) FetchInvitations()
        {
            (int error, JsonDocument doc) = GetJson(FiveHost, $"/v2/users/{UserId()}/invitations/inbox?invitation_types=friend", five: true);
            if (doc == null)
            {
                return (error, []);
            }

            using (doc)
            {
                if (error != Ok)
                {
                    return (error, []);
                }

                List<OpenPakBaasInvitation> list = ParseInvitations(doc.RootElement);
                return list == null ? (Unknown, []) : (Ok, list);
            }
        }

        public static (int Error, OpenPakBaasInvitationGroup Group) FetchInvitationGroup(ulong groupId)
        {
            (int error, JsonDocument doc) = GetJson(FiveHost, $"/v1/invitation_groups/{groupId}", five: true);
            if (doc == null)
            {
                return (error, null);
            }

            using (doc)
            {
                if (error != Ok)
                {
                    return (error, null);
                }

                OpenPakBaasInvitationGroup group = ParseInvitationGroup(doc.RootElement);
                return group == null ? (Unknown, null) : (Ok, group);
            }
        }

        public static int SendInvitation(IReadOnlyList<string> receiverIds, ulong applicationId, byte acdIndex, ulong applicationGroupId,
            byte[] applicationData, IReadOnlyList<(string Language, string Text)> messages, bool applicationIdMatch)
        {
            Dictionary<string, object> body = new()
            {
                ["receiver_ids"] = receiverIds,
                ["invitation_type"] = "friend",
                ["application_id"] = applicationId.ToString("x16"),
                ["acd_index"] = acdIndex,
                ["application_group_id"] = applicationGroupId.ToString("x16"),
            };
            if (applicationData != null && applicationData.Length > 0)
            {
                body["application_data"] = Convert.ToBase64String(applicationData);
            }

            Dictionary<string, string> slots = new();
            foreach ((string language, string text) in messages ?? [])
            {
                slots[language] = text;
            }

            body["messages"] = slots;
            body["application_id_match"] = applicationIdMatch;
            string textBody = JsonSerializer.Serialize(body);
            if (Encoding.UTF8.GetByteCount(textBody) > 0x2400)
            {
                return TooLarge;
            }

            OpenPakBaasReply reply = Send("POST", FiveHost, "/v2/invitation_groups", JsonType, textBody);
            return reply.Success ? Ok : FiveError(reply);
        }

        public static int ReadInvitations(IReadOnlyList<ulong> invitationIds)
        {
            if (invitationIds == null || invitationIds.Count == 0)
            {
                OpenPakBaasReply all = Send("PATCH", FiveHost, $"/v1/users/{UserId()}/invitations/mark_as_read", JsonType, string.Empty);
                return all.Success ? Ok : FiveError(all);
            }

            IEnumerable<string> ids = invitationIds.Take(100).Select(id => id.ToString(CultureInfo.InvariantCulture));
            OpenPakBaasReply reply = Send("PATCH", FiveHost, "/v1/invitations", FormType, $"read=true&ids={string.Join("%2C", ids)}");
            return reply.Success ? Ok : FiveError(reply);
        }

        public static int SyncInvitations()
        {
            (int error, List<OpenPakBaasInvitation> invitations) = FetchInvitations();
            if (error != Ok)
            {
                return error;
            }

            lock (S.CacheMutex)
            {
                S.Invitations = invitations;
            }

            foreach (OpenPakBaasInvitation invitation in invitations)
            {
                bool known;
                lock (S.CacheMutex)
                {
                    known = S.Groups.ContainsKey(invitation.GroupId);
                }

                if (known)
                {
                    continue;
                }

                (int groupError, OpenPakBaasInvitationGroup group) = FetchInvitationGroup(invitation.GroupId);
                if (groupError == Ok && group != null)
                {
                    lock (S.CacheMutex)
                    {
                        S.Groups[group.Id] = group;
                    }
                }
            }

            return Ok;
        }

        public static void WarmUsers(IEnumerable<ulong> ids)
        {
            if (!Ready)
            {
                return;
            }

            List<ulong> wanted = [];
            lock (S.CacheMutex)
            {
                foreach (ulong id in ids)
                {
                    if (id != 0 && !S.Users.ContainsKey(id) && S.Warming.Add(id))
                    {
                        wanted.Add(id);
                    }
                }
            }

            if (wanted.Count == 0)
            {
                return;
            }

            (int error, List<OpenPakBaasUser> users) = FetchUsers(wanted);
            lock (S.CacheMutex)
            {
                if (error == Ok)
                {
                    foreach (OpenPakBaasUser user in users)
                    {
                        S.Users[user.Id] = user;
                    }
                }

                foreach (ulong id in wanted)
                {
                    S.Warming.Remove(id);
                }
            }
        }

        public static void SyncModuleCaches()
        {
            if (!Ready)
            {
                return;
            }

            SyncBlockList();
            SyncUserSetting();
            SyncInvitations();
        }

        public static IReadOnlyList<OpenPakBaasRequest> InboxRequests
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.InboxRequests.ToArray();
                }
            }
        }

        public static IReadOnlyList<OpenPakBaasRequest> OutboxRequests
        {
            get
            {
                lock (S.Mutex)
                {
                    return S.OutboxRequests.ToArray();
                }
            }
        }

        public static void SetFriendRequests(List<OpenPakBaasRequest> inbox, List<OpenPakBaasRequest> outbox)
        {
            bool arrived;
            Action hook;
            lock (S.Mutex)
            {
                int unread = inbox.Count(request => !request.Read);
                arrived = unread > S.UnreadRequests;
                S.UnreadRequests = unread;
                S.InboxRequests = inbox;
                S.OutboxRequests = outbox;
                hook = S.OnFriendRequestArrived;
            }

            if (arrived)
            {
                hook?.Invoke();
            }
        }

        private static string RequestBoxPath(string userId, bool inbox, int offset, int count)
            => $"/2.0.0/users/{userId}/friend_requests/{(inbox ? "inbox" : "outbox")}?offset={offset}&count={count}&sort=createdAt:desc&filter.state.$eq=PENDING";

        private static (JsonDocument Doc, string Why) GetOrFailJson(string path)
        {
            OpenPakBaasReply reply = Send("GET", BaasHost, path, string.Empty, string.Empty);
            if (!reply.Success)
            {
                return (null, $"{path} returned {reply.Status}");
            }

            try
            {
                return (JsonDocument.Parse(reply.Body), string.Empty);
            }
            catch
            {
                return (null, $"{path} answered with something that is not JSON");
            }
        }

        public static void RefreshFriendRequests()
        {
            string userId = UserId();
            if (userId.Length == 0)
            {
                return;
            }

            (JsonDocument inboxDoc, string why) = GetOrFailJson(RequestBoxPath(userId, true, 0, 100));
            if (inboxDoc == null)
            {
                Logger.Debug?.Print(LogClass.Application, $"[OpenPak] Friend request boxes: {why}");
                return;
            }

            (JsonDocument outboxDoc, string why2) = GetOrFailJson(RequestBoxPath(userId, false, 0, 100));
            using (inboxDoc)
            {
                if (outboxDoc == null)
                {
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] Friend request boxes: {why2}");
                    return;
                }

                using (outboxDoc)
                {
                    List<OpenPakBaasRequest> received = ParseRequestList(inboxDoc.RootElement, inbox: true);
                    List<OpenPakBaasRequest> sent = ParseRequestList(outboxDoc.RootElement, inbox: false);
                    SetFriendRequests(received, sent);
                }
            }
        }

        private static string AnswerBody(string state)
        {
            if (state != "CANCELED" && state != "AUTHORIZED" && state != "REJECTED")
            {
                throw new ArgumentException($"A request answer is CANCELED, AUTHORIZED or REJECTED, not '{state}'.");
            }

            return JsonSerializer.Serialize(new[] { new Dictionary<string, object> { ["op"] = "replace", ["path"] = "/state", ["value"] = state } });
        }

        private static string ReadRequestBody()
            => JsonSerializer.Serialize(new[] { new Dictionary<string, object> { ["op"] = "add", ["path"] = "/extras/receiver/read", ["value"] = true } });

        public static bool AnswerFriendRequest(ulong requestId, string state)
        {
            OpenPakSession.Ensure(string.Empty);
            if (!Ready)
            {
                return false;
            }

            string body;
            try
            {
                body = AnswerBody(state);
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Answering a friend request: {ex.Message}");
                return false;
            }

            OpenPakBaasReply reply = Send("PATCH", BaasHost, $"/2.0.0/friend_requests/{requestId:x16}", JsonPatch, body);
            if (!reply.Success)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Answering a friend request with {state}: {BaasError(reply)}");
                return false;
            }

            RefreshFriendRequests();
            SyncFriendList(true);
            return true;
        }

        public static void ReadFriendRequest(ulong requestId)
        {
            OpenPakSession.Ensure(string.Empty);
            if (!Ready)
            {
                return;
            }

            OpenPakBaasReply reply = Send("PATCH", BaasHost, $"/2.0.0/friend_requests/{requestId:x16}", JsonPatch, ReadRequestBody());
            if (reply.Success)
            {
                RefreshFriendRequests();
            }
        }

        private static string Hex16(ulong value) => value.ToString("x16");

        private static string SendRequestBody(string channel, ulong senderId, ulong receiverId)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["channels"] = new[] { channel },
                ["senderId"] = Hex16(senderId),
                ["receiverId"] = Hex16(receiverId),
                ["extras"] = new Dictionary<string, object>
                {
                    ["sender"] = new Dictionary<string, string> { ["route:sender"] = "me" },
                },
            });
        }

        private static string SendRequestBody(string channel, ulong senderId, ulong receiverId, ulong applicationId, byte acdIndex,
            ulong presenceGroupId, string targetName, string targetLanguage, string ownName, string ownLanguage)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["channels"] = new[] { channel },
                ["senderId"] = Hex16(senderId),
                ["receiverId"] = Hex16(receiverId),
                ["extras"] = new Dictionary<string, object>
                {
                    ["sender"] = new Dictionary<string, object>
                    {
                        ["route:sender"] = "me",
                        ["route:name"] = targetName,
                        ["route:name:language"] = targetLanguage,
                    },
                    ["senderAndReceiver"] = new Dictionary<string, object>
                    {
                        ["route:appInfo:appId"] = Hex16(applicationId),
                        ["route:appInfo:acdIndex"] = acdIndex,
                        ["route:appInfo:presenceGroupId"] = Hex16(presenceGroupId),
                        ["route:name"] = ownName,
                        ["route:name:language"] = ownLanguage,
                    },
                },
            });
        }

        private static string SendRequestCatalogBody(string channel, ulong senderId, ulong receiverId, string catalogId,
            string targetName, string targetLanguage, string ownName, string ownLanguage)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["channels"] = new[] { channel },
                ["senderId"] = Hex16(senderId),
                ["receiverId"] = Hex16(receiverId),
                ["extras"] = new Dictionary<string, object>
                {
                    ["sender"] = new Dictionary<string, object>
                    {
                        ["route:sender"] = "me",
                        ["route:name"] = targetName,
                        ["route:name:language"] = targetLanguage,
                    },
                    ["senderAndReceiver"] = new Dictionary<string, object>
                    {
                        ["route:candidate:catalogId"] = catalogId,
                        ["route:name"] = ownName,
                        ["route:name:language"] = ownLanguage,
                    },
                },
            });
        }

        private static string SendRequestNnidBody(string channel, ulong senderId, ulong receiverId, string miiName, string miiImageUrlParam)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["channels"] = new[] { channel },
                ["senderId"] = Hex16(senderId),
                ["receiverId"] = Hex16(receiverId),
                ["extras"] = new Dictionary<string, object>
                {
                    ["sender"] = new Dictionary<string, object>
                    {
                        ["route:sender"] = "me",
                        ["route:nnid:miiName"] = miiName,
                        ["route:nnid:miiImageUrlParam"] = miiImageUrlParam,
                    },
                    ["senderAndReceiver"] = new Dictionary<string, object>
                    {
                        ["route:nnid:miiName"] = miiName,
                        ["route:nnid:miiImageUrlParam"] = miiImageUrlParam,
                    },
                },
            });
        }

        public static string ReceiverId(ulong networkServiceAccountId) => Hex16(networkServiceAccountId);

        public static bool SendFriendRequest(OpenPakBaasSendRequest send)
        {
            if (send == null)
            {
                return false;
            }

            OpenPakSession.Ensure(string.Empty);
            string userId = UserId();
            if (userId.Length == 0)
            {
                return false;
            }

            ulong senderId = TryHexText(userId, out ulong sender) ? sender : 0;
            ulong receiverId = TryHexText(ReceiverId(send.TargetId), out ulong receiver) ? receiver : 0;
            if (senderId == 0 || receiverId == 0)
            {
                return false;
            }

            string body;
            if (!string.IsNullOrEmpty(send.CatalogId))
            {
                body = SendRequestCatalogBody(send.Channel, senderId, receiverId, send.CatalogId, send.TargetName, send.TargetLanguage, send.OwnName, send.OwnLanguage);
            }
            else if (!string.IsNullOrEmpty(send.MiiName))
            {
                body = SendRequestNnidBody(send.Channel, senderId, receiverId, send.MiiName, send.MiiImageUrlParam);
            }
            else if (send.ApplicationId == 0)
            {
                body = SendRequestBody(send.Channel, senderId, receiverId);
            }
            else
            {
                body = SendRequestBody(send.Channel, senderId, receiverId, send.ApplicationId, send.AcdIndex, send.PresenceGroupId,
                    send.TargetName, send.TargetLanguage, send.OwnName, send.OwnLanguage);
            }

            if (Encoding.UTF8.GetByteCount(body) > 0x400)
            {
                return false;
            }

            OpenPakBaasReply reply = Send("POST", BaasHost, "/2.0.0/friend_requests", JsonType, body);
            if (!reply.Success)
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Body);
                OpenPakBaasRequest request = ParseRequest(doc.RootElement, inbox: false);
                if (request != null && request.State == 3)
                {
                    RefreshFriendRequests();
                }
            }
            catch
            {
            }

            return true;
        }

        public static void BackgroundSync()
        {
            RefreshFriendRequests();
            SyncFriendList(false);
            SyncModuleCaches();
        }

        public static void RunInBackground(Action task)
        {
            if (task == null)
            {
                return;
            }

            lock (_workerLock)
            {
                if (_workerStopping)
                {
                    return;
                }

                _backgroundQueue.Enqueue(task);
                if (_workerThread == null)
                {
                    _workerThread = new Thread(RunWorker) { IsBackground = true, Name = "OpenPak-Baas" };
                    _workerThread.Start();
                }
            }
        }

        private static void RunWorker()
        {
            while (true)
            {
                Action task;
                lock (_workerLock)
                {
                    while (_backgroundQueue.Count == 0 && !_workerStopping)
                    {
                        Monitor.Wait(_workerLock);
                    }

                    if (_workerStopping)
                    {
                        return;
                    }

                    task = _backgroundQueue.Dequeue();
                }

                try
                {
                    task();
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Friends background task failed: {ex.Message}");
                }
            }
        }

        // ---- parsing ----

        private static bool TryHexElement(JsonElement element, out ulong value)
        {
            value = 0;
            return element.ValueKind == JsonValueKind.String && TryHexText(element.GetString(), out value);
        }

        public static bool TryHexText(string text, out ulong value)
        {
            value = 0;
            if (text == null)
            {
                return false;
            }

            ReadOnlySpan<char> span = text.AsSpan().TrimStart(' ');
            if (span.Length > 0 && span[0] == '+')
            {
                span = span[1..];
            }

            if (span.Length >= 2 && span[0] == '0' && (span[1] == 'x' || span[1] == 'X'))
            {
                span = span[2..];
            }

            int digits = 0;
            ulong parsed = 0;
            foreach (char c in span)
            {
                int nibble;
                if (c is >= '0' and <= '9') nibble = c - '0';
                else if (c is >= 'a' and <= 'f') nibble = c - 'a' + 10;
                else if (c is >= 'A' and <= 'F') nibble = c - 'A' + 10;
                else break;
                if (digits == 16)
                {
                    return false;
                }

                parsed = (parsed << 4) | (uint)nibble;
                digits++;
            }

            if (digits == 0)
            {
                return false;
            }

            value = parsed;
            return true;
        }

        private static JsonElement Child(JsonElement parent, string name)
        {
            if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement value))
            {
                return value;
            }

            return default;
        }

        private static string Text(JsonElement parent, string name)
        {
            JsonElement child = Child(parent, name);
            return child.ValueKind == JsonValueKind.String ? child.GetString() ?? string.Empty : null;
        }

        private static long? Integer(JsonElement parent, string name)
        {
            JsonElement child = Child(parent, name);
            if (child.ValueKind == JsonValueKind.Number && child.TryGetInt64(out long value))
            {
                return value;
            }

            return null;
        }

        private static ulong? Unsigned(JsonElement parent, string name)
        {
            JsonElement child = Child(parent, name);
            if (child.ValueKind == JsonValueKind.Number && child.TryGetUInt64(out ulong value))
            {
                return value;
            }

            return null;
        }

        private static bool? Flag(JsonElement parent, string name)
        {
            JsonElement child = Child(parent, name);
            if (child.ValueKind == JsonValueKind.True) return true;
            if (child.ValueKind == JsonValueKind.False) return false;
            return null;
        }

        private static bool Hex(JsonElement parent, string name, out ulong value)
        {
            value = 0;
            JsonElement child = Child(parent, name);
            return TryHexElement(child, out value);
        }

        private static bool Bracketed(string text, char open, char close)
            => !string.IsNullOrEmpty(text) && text[0] == open && text[^1] == close;

        private static string TextAt(JsonElement parent, params string[] names)
        {
            JsonElement current = parent;
            foreach (string name in names)
            {
                current = Child(current, name);
            }

            return current.ValueKind == JsonValueKind.String ? current.GetString() ?? string.Empty : string.Empty;
        }

        private static OpenPakRoute ParseRoute(JsonElement shared, JsonElement named)
        {
            return new OpenPakRoute
            {
                ApplicationId = Hex(shared, "route:appInfo:appId", out ulong appId) ? appId : 0,
                PresenceGroupId = Hex(shared, "route:appInfo:presenceGroupId", out ulong groupId) ? groupId : 0,
                AcdIndex = (byte)Math.Clamp(Integer(shared, "route:appInfo:acdIndex") ?? 0, 0, 255),
                CatalogId = Text(shared, "route:candidate:catalogId") ?? string.Empty,
                Name = Text(named, "route:name") ?? string.Empty,
                Language = Text(named, "route:name:language") ?? string.Empty,
                MiiName = Text(named, "route:nnid:miiName") ?? string.Empty,
                MiiImageUrlParam = Text(named, "route:nnid:miiImageUrlParam") ?? string.Empty,
            };
        }

        private static (string Text, string Group) PlayLogTextOf(JsonElement extras)
        {
            if (extras.ValueKind != JsonValueKind.Object)
            {
                return (string.Empty, string.Empty);
            }

            foreach (JsonProperty group in extras.EnumerateObject())
            {
                string text = Text(group.Value, "playLog");
                if (text != null && Bracketed(text, '[', ']'))
                {
                    return (text, group.Name);
                }
            }

            return (string.Empty, string.Empty);
        }

        private static List<OpenPakPlayLog> ParsePlayLogOf(JsonElement extras)
            => ParsePlayLog(PlayLogTextOf(extras).Text);

        public static List<OpenPakPlayLog> ParsePlayLog(string text)
        {
            List<OpenPakPlayLog> entries = [];
            if (string.IsNullOrEmpty(text) || !Bracketed(text, '[', ']'))
            {
                return entries;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(text);
                foreach (JsonElement entry in doc.RootElement.EnumerateArray())
                {
                    if (entries.Count == 20)
                    {
                        break;
                    }

                    long? count = Integer(entry, "totalPlayCount");
                    long? time = Integer(entry, "totalPlayTime");
                    long? first = Integer(entry, "firstPlayedAt");
                    long? last = Integer(entry, "lastPlayedAt");
                    if (!Hex(entry, "appInfo:appId", out ulong appId) ||
                        !Hex(entry, "appInfo:presenceGroupId", out ulong groupId) ||
                        count == null || time == null || first == null || last == null)
                    {
                        continue;
                    }

                    OpenPakPlayLog existing = entries.FirstOrDefault(e => e.ApplicationId == appId);
                    if (existing == null)
                    {
                        entries.Add(new OpenPakPlayLog
                        {
                            ApplicationId = appId,
                            AcdIndex = (byte)Math.Clamp(Integer(entry, "appInfo:acdIndex") ?? 0, 0, 255),
                            PresenceGroupId = groupId,
                            TotalPlayCount = count.Value,
                            TotalPlayTime = time.Value,
                            FirstPlayedAt = first.Value,
                            LastPlayedAt = last.Value,
                        });
                    }
                    else
                    {
                        existing.TotalPlayCount = Math.Max(existing.TotalPlayCount, count.Value);
                        existing.TotalPlayTime = Math.Max(existing.TotalPlayTime, time.Value);
                        existing.FirstPlayedAt = Math.Max(existing.FirstPlayedAt, first.Value);
                        existing.LastPlayedAt = Math.Max(existing.LastPlayedAt, last.Value);
                    }
                }
            }
            catch
            {
            }

            return entries;
        }

        public static int ChannelOf(string channel)
        {
            for (int i = 0; i < Channels.Length; i++)
            {
                if (Channels[i] == channel)
                {
                    return i + 1;
                }
            }

            return 0;
        }

        public static OpenPakBaasFriend ParseFriend(JsonElement item)
        {
            JsonElement friend = Child(item, "friend");
            string nickname = Text(friend, "nickname");
            string thumbnail = Text(friend, "thumbnailUrl");
            if (nickname == null || thumbnail == null || !Hex(item, "friendId", out ulong id))
            {
                return null;
            }

            JsonElement presence = Child(friend, "presence");
            JsonElement appInfo = Child(Child(presence, "extras"), "friends");
            JsonElement self = Child(Child(item, "extras"), "self");
            OpenPakBaasFriend output = new()
            {
                Id = id,
                Nickname = nickname,
                ThumbnailUrl = thumbnail,
                UpdatedAt = Integer(presence, "updatedAt") ?? 0,
                ApplicationId = Hex(appInfo, "appInfo:appId", out ulong appId) ? appId : 0,
                PresenceGroupId = Hex(appInfo, "appInfo:presenceGroupId", out ulong groupId) ? groupId : 0,
                AcdIndex = (byte)Math.Clamp(Integer(appInfo, "appInfo:acdIndex") ?? 0, 0, 255),
                IsFavorite = Flag(item, "isFavorite") ?? false,
                IsOnlineNotification = Flag(self, "isOnlineNotification") ?? false,
                IsNewly = Flag(self, "isConfirmed") != true,
                CreatedAt = Integer(item, "createdAt") ?? 0,
                Note = Text(item, "friendNote") ?? string.Empty,
                Route = ParseRoute(self, self),
                PlayLog = ParsePlayLogOf(Child(friend, "extras")),
            };

            string state = Text(presence, "state") ?? string.Empty;
            output.State = state == "ONLINE" ? 1 : state == "PLAYING" ? 2 : 0;
            if (output.State == 0 && Integer(presence, "logoutAt") is long logoutAt)
            {
                output.UpdatedAt = logoutAt;
            }

            string appField = Text(appInfo, "appField");
            if (appField != null && Bracketed(appField, '{', '}'))
            {
                output.AppField = appField;
            }

            JsonElement channels = Child(item, "channels");
            if (channels.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement channel in channels.EnumerateArray())
                {
                    if (channel.ValueKind == JsonValueKind.String)
                    {
                        output.Channel = ChannelOf(channel.GetString());
                        break;
                    }
                }
            }

            return output;
        }

        public static List<OpenPakBaasFriend> ParseFriendList(JsonElement root)
        {
            List<OpenPakBaasFriend> friends = [];
            JsonElement items = Child(root, "items");
            if (items.ValueKind != JsonValueKind.Array)
            {
                return friends;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                if (friends.Count == 300)
                {
                    break;
                }

                OpenPakBaasFriend parsed = ParseFriend(item);
                if (parsed != null)
                {
                    friends.Add(parsed);
                }
            }

            return friends;
        }

        public static OpenPakBaasRequest ParseRequest(JsonElement item, bool inbox)
        {
            string side = inbox ? "sender" : "receiver";
            JsonElement other = Child(item, side);
            string channel = null;
            JsonElement channels = Child(item, "channels");
            if (channels.ValueKind == JsonValueKind.Array && channels.GetArrayLength() > 0 && channels[0].ValueKind == JsonValueKind.String)
            {
                channel = channels[0].GetString();
            }

            string state = Text(item, "state");
            string nickname = Text(other, "nickname");
            string thumbnail = Text(other, "thumbnailUrl");
            if (nickname == null || Encoding.UTF8.GetByteCount(nickname) >= 0x21 ||
                thumbnail == null || Encoding.UTF8.GetByteCount(thumbnail) >= 0xa0 ||
                channel == null || state == null || !Hex(item, "id", out ulong id) ||
                !Hex(item, side + "Id", out ulong otherId))
            {
                return null;
            }

            JsonElement extras = Child(item, "extras");
            JsonElement shared = Child(extras, "senderAndReceiver");
            OpenPakBaasRequest output = new()
            {
                Id = id,
                Channel = ChannelOf(channel),
                OtherId = otherId,
                Nickname = nickname,
                ThumbnailUrl = thumbnail,
                CreatedAt = Math.Max(Integer(item, "createdAt") ?? 0, 0),
                Read = inbox && Flag(Child(extras, "receiver"), "read") == true,
                Route = ParseRoute(shared, inbox ? shared : Child(extras, "sender")),
            };

            for (int i = 0; i < RequestStates.Length; i++)
            {
                if (string.Equals(state, RequestStates[i], StringComparison.OrdinalIgnoreCase))
                {
                    output.State = i + 1;
                    break;
                }
            }

            return output;
        }

        public static List<OpenPakBaasRequest> ParseRequestList(JsonElement root, bool inbox)
        {
            List<OpenPakBaasRequest> requests = [];
            JsonElement items = Child(root, "items");
            if (items.ValueKind != JsonValueKind.Array)
            {
                return requests;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                OpenPakBaasRequest request = ParseRequest(item, inbox);
                if (request != null)
                {
                    requests.Add(request);
                }
            }

            return requests;
        }

        public static OpenPakBaasUser ParseUser(JsonElement item)
        {
            string nickname = Text(item, "nickname");
            string thumbnail = Text(item, "thumbnailUrl");
            if (nickname == null || thumbnail == null || !Hex(item, "id", out ulong id))
            {
                return null;
            }

            return new OpenPakBaasUser
            {
                Id = id,
                Nickname = nickname,
                ThumbnailUrl = thumbnail,
                PlayLog = ParsePlayLogOf(Child(item, "extras")),
            };
        }

        public static List<OpenPakBaasUser> ParseUsers(JsonElement root)
        {
            List<OpenPakBaasUser> users = [];
            JsonElement items = Child(root, "items");
            if (items.ValueKind != JsonValueKind.Array)
            {
                return users;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                OpenPakBaasUser user = ParseUser(item);
                if (user != null)
                {
                    users.Add(user);
                }
            }

            return users;
        }

        public static OpenPakBaasUserSetting ParseUserSetting(JsonElement root)
        {
            string nickname = Text(root, "nickname");
            string thumbnail = Text(root, "thumbnailUrl");
            if (nickname == null || thumbnail == null || !Hex(root, "id", out ulong id))
            {
                return null;
            }

            JsonElement permissions = Child(root, "permissions");
            JsonElement friendCode = Child(Child(root, "links"), "friendCode");
            (string playLog, string group) = PlayLogTextOf(Child(root, "extras"));
            return new OpenPakBaasUserSetting
            {
                Id = id,
                Nickname = nickname,
                ThumbnailUrl = thumbnail,
                PresencePermission = Text(permissions, "presence") switch { "FAVORITE_FRIENDS" => 1, "FRIENDS" => 2, _ => 0 },
                FriendRequestReception = Flag(permissions, "friendRequestReception") ?? false,
                FriendCode = Text(friendCode, "id") ?? string.Empty,
                FriendCodeRegenerableAt = Integer(friendCode, "regenerableAt") ?? 0,
                PlayLogPermission = group switch { "self" => 1, "favoriteFriends" => 2, "friends" => 3, "everyone" => 5, _ => 0 },
                PlayLogText = playLog,
                PlayLog = ParsePlayLog(playLog),
            };
        }

        public static List<OpenPakBaasBlock> ParseBlocks(JsonElement root)
        {
            List<OpenPakBaasBlock> blocks = [];
            JsonElement items = Child(root, "items");
            if (items.ValueKind != JsonValueKind.Array)
            {
                return blocks;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                JsonElement target = Child(item, "targetUser");
                string nickname = Text(target, "nickname");
                if (blocks.Count == 100 || nickname == null || !Hex(item, "targetUserId", out ulong id))
                {
                    return null;
                }

                JsonElement self = Child(Child(item, "extras"), "self");
                string reason = Text(self, "reason") ?? string.Empty;
                blocks.Add(new OpenPakBaasBlock
                {
                    Id = id,
                    Nickname = nickname,
                    ThumbnailUrl = Text(target, "thumbnailUrl") ?? string.Empty,
                    CreatedAt = Integer(item, "createdAt") ?? 0,
                    Reason = reason switch { "BAD_FRIEND_REQUEST" => 1, "BAD_FRIEND" => 2, "IN_APP" => 3, "IN_CAMPUS" => 4, _ => 0 },
                    Route = ParseRoute(self, self),
                });
            }

            return blocks;
        }

        private static bool ApplicationData(JsonElement parent, out byte[] data)
        {
            data = Array.Empty<byte>();
            if (!parent.TryGetProperty("application_data", out JsonElement element))
            {
                return false;
            }

            if (element.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            try
            {
                data = Convert.FromBase64String(element.GetString() ?? string.Empty);
                if (data.Length > 0x400)
                {
                    Array.Resize(ref data, 0x400);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static List<OpenPakBaasInvitation> ParseInvitations(JsonElement root)
        {
            List<OpenPakBaasInvitation> invitations = [];
            JsonElement items = Child(root, "items");
            if (items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                ulong? id = Unsigned(item, "id");
                ulong? groupId = Unsigned(item, "invitation_group_id");
                bool? read = Flag(item, "read");
                long? createdAt = Integer(item, "created_at");
                if (id == null || groupId == null || read == null || createdAt == null || Integer(item, "updated_at") == null ||
                    !Hex(item, "sender_id", out ulong senderId) ||
                    !Hex(item, "application_id", out ulong applicationId) ||
                    !Hex(item, "application_group_id", out ulong groupAppId) ||
                    !ApplicationData(item, out byte[] appData))
                {
                    return null;
                }

                invitations.Add(new OpenPakBaasInvitation
                {
                    Id = id.Value,
                    GroupId = groupId.Value,
                    SenderId = senderId,
                    ApplicationId = applicationId,
                    ApplicationGroupId = groupAppId,
                    AcdIndex = (byte)Math.Clamp(Integer(item, "acd_index") ?? 0, 0, 255),
                    ApplicationData = appData,
                    CreatedAt = createdAt.Value,
                    Read = read.Value,
                    ApplicationIdMatch = Flag(item, "application_id_match") ?? false,
                });
            }

            return invitations;
        }

        public static OpenPakBaasInvitationGroup ParseInvitationGroup(JsonElement root)
        {
            JsonElement messages = Child(root, "messages");
            JsonElement invitations = Child(root, "invitations");
            ulong? id = Unsigned(root, "id");
            long? createdAt = Integer(root, "created_at");
            if (id == null || createdAt == null || Integer(root, "updated_at") == null ||
                messages.ValueKind != JsonValueKind.Object ||
                invitations.ValueKind != JsonValueKind.Array || invitations.GetArrayLength() is 0 or > 16 ||
                !Hex(root, "sender_id", out ulong senderId) ||
                !Hex(root, "application_id", out ulong applicationId) ||
                !Hex(root, "application_group_id", out ulong applicationGroupId) ||
                !ApplicationData(root, out byte[] appData))
            {
                return null;
            }

            OpenPakBaasInvitationGroup group = new()
            {
                Id = id.Value,
                SenderId = senderId,
                ApplicationId = applicationId,
                ApplicationGroupId = applicationGroupId,
                AcdIndex = (byte)Math.Clamp(Integer(root, "acd_index") ?? 0, 0, 255),
                ApplicationData = appData,
                CreatedAt = createdAt.Value,
                ApplicationIdMatch = Flag(root, "application_id_match") ?? false,
            };

            foreach (JsonElement invitation in invitations.EnumerateArray())
            {
                if (!Hex(invitation, "receiver_id", out ulong receiverId))
                {
                    return null;
                }

                group.Receivers.Add(receiverId);
            }

            foreach (string language in MessageLanguages)
            {
                string text = Text(messages, language);
                group.Messages.Add(text != null && Encoding.UTF8.GetByteCount(text) < 0xc0 ? text : string.Empty);
            }

            return group;
        }

        public static OpenPakBaasRelationship ParseRelationship(JsonElement root)
        {
            JsonElement sent = Child(root, "sentFriendRequestIds");
            return new OpenPakBaasRelationship
            {
                IsFriend = Flag(root, "isFriend") ?? false,
                IsBlocking = Flag(root, "isBlocking") ?? false,
                IsRequestSent = sent.ValueKind == JsonValueKind.Array && sent.GetArrayLength() > 0,
            };
        }

        private static (int Error, JsonDocument Doc) GetJson(string host, string path, bool five)
        {
            OpenPakBaasReply reply = Send("GET", host, path, string.Empty, string.Empty);
            if (!reply.Success)
            {
                return (five ? FiveError(reply) : BaasError(reply), null);
            }

            try
            {
                return (Ok, JsonDocument.Parse(reply.Body));
            }
            catch
            {
                return (Unknown, null);
            }
        }
    }
}
