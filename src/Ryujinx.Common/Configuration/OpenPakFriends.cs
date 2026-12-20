using Ryujinx.Common.Logging;
using Ryujinx.OpenPak;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Common.Configuration
{
    /// <summary>Cached friend list for the in-game Switch friend: service, backed by OpenPak BAAS.</summary>
    public static class OpenPakFriends
    {
        public readonly struct Entry
        {
            public readonly ulong Pid;
            public readonly string Name;
            public readonly ulong Nsa;
            public readonly int Status;
            public readonly byte[] AppField;

            public ulong AppId { get; init; }
            public string Game { get; init; }
            public string Detail { get; init; }
            public string Platform { get; init; }
            public bool Favorite { get; init; }
            public long Since { get; init; }
            public long LastSeen { get; init; }
            public string FriendCode { get; init; }
            public string[] Badges { get; init; }
            public string Color { get; init; }
            public string BannerUrl { get; init; }
            public string Decoration { get; init; }
            public string Nameplate { get; init; }
            public string NameplateColor { get; init; }
            public float[] BannerCrop { get; init; }
            public long RequestedAt { get; init; }
            public bool HasPicture { get; init; }
            public string ThumbnailUrl { get; init; }
            public bool IsNew { get; init; }
            public bool OnlineNotification { get; init; }
            public string Note { get; init; }
            public int Channel { get; init; }
            public int State { get; init; }
            public bool IsRead { get; init; }
            public ulong RequestId { get; init; }
            public OpenPakRoute Route { get; init; }
            public ulong PresenceGroupId { get; init; }
            public int AcdIndex { get; init; }
            public long CreatedAt { get; init; }
            public long UpdatedAt { get; init; }

            public Entry(ulong pid, string name, byte[] appField, ulong nsa = 0, int status = 0)
            {
                Pid = pid;
                Name = name;
                AppField = appField;
                Nsa = nsa;
                Status = status;
            }
        }

        public readonly record struct Played(ulong TitleId, string Name, long Seconds, long LastPlayed);

        public static volatile string CurrentTitleId = string.Empty;
        public static volatile string CurrentAppDetail = string.Empty;
        public const string SmashUltimateTitleId = "01006a800016e000";

        private static ulong _currentPresenceGroupId;

        /// <summary>
        /// The NACP presence group of the running application. Usually the title id, but some
        /// titles share one group across regional versions (Splatoon 2). Presence and friend
        /// listing compare against this value, not the title id.
        /// </summary>
        public static ulong CurrentPresenceGroupId
        {
            get => Volatile.Read(ref _currentPresenceGroupId);
            set => Volatile.Write(ref _currentPresenceGroupId, value);
        }

        public static event Action<ulong> FriendPageShown;
        public static event Action<ulong> FriendNotificationShown;

        private static readonly object _lock = new();
        private static List<Entry> _cache = [];
        private static List<Entry> _requests = [];
        private static List<Entry> _sent = [];
        private static readonly Dictionary<ulong, string> _urls = [];
        private static readonly ConcurrentDictionary<ulong, byte[]> _plainImages = new();
        private static readonly ConcurrentDictionary<ulong, bool> _fetchingImages = new();
        private static readonly SemaphoreSlim ImageFetchGate = new(8, 8);
        private static readonly ConcurrentDictionary<ulong, string> _publicNames = new();
        private static readonly ConcurrentDictionary<ulong, bool> _fetchingNames = new();

        private static long _lastFetchMs;
        private static int _refreshing;
        private static int _attempts;
        private static volatile bool _loaded;
        private static int _launchWaitTaken;
        private static int _detailsAsked;
        private static long _ownAt;
        private static List<Played> _own = [];
        private static int _ownAsking;
        private static int _initializedPresence;

        public static bool HasLoaded => _loaded;
        public static bool IsRefreshing => Volatile.Read(ref _refreshing) != 0;
        public static bool Sweeping { get; private set; }

        public static bool ReadsListOnlyOnLaunch(string titleId)
            => string.Equals(titleId, SmashUltimateTitleId, StringComparison.OrdinalIgnoreCase);

        public static bool TakeLaunchWait() => Interlocked.Exchange(ref _launchWaitTaken, 1) == 0;

        public static void OnGameLaunched(string titleId)
        {
            Interlocked.Exchange(ref _launchWaitTaken, 0);
            if (!string.IsNullOrEmpty(titleId))
            {
                Get();
            }
        }

        public static IReadOnlyList<Entry> Requests()
        {
            Get();
            lock (_lock)
            {
                return _requests.ToArray();
            }
        }

        public static IReadOnlyList<Entry> Sent()
        {
            Get();
            lock (_lock)
            {
                return _sent.ToArray();
            }
        }

        public static IReadOnlyList<Entry> Get()
        {
            if (OpenPakNetwork.Enabled && (_lastFetchMs == 0 || Environment.TickCount64 - _lastFetchMs > 10_000))
            {
                StartRefresh();
            }

            lock (_lock)
            {
                return _cache.ToArray();
            }
        }

        public static IReadOnlyList<Entry> GetWarm(int timeoutMs)
        {
            int attempts = Volatile.Read(ref _attempts);
            IReadOnlyList<Entry> list = Get();
            if (list.Count > 0 || _loaded || !OpenPakNetwork.Enabled)
            {
                return list;
            }

            long deadline = Environment.TickCount64 + timeoutMs;
            while (Volatile.Read(ref _refreshing) != 0 && Volatile.Read(ref _attempts) == attempts && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(25);
            }

            lock (_lock)
            {
                return _cache.ToArray();
            }
        }

        public static IReadOnlyList<Entry> GetForSmashLaunch(int timeoutMs)
        {
            if (!TakeLaunchWait())
            {
                return Get();
            }

            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                int attempts = Volatile.Read(ref _attempts);
                IReadOnlyList<Entry> list = Get();
                if (list.Count > 0 || _loaded || !OpenPakNetwork.Enabled)
                {
                    return list;
                }

                if (!IsRefreshing)
                {
                    StartRefresh();
                }

                while (IsRefreshing && Volatile.Read(ref _attempts) == attempts && Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(25);
                }
            }

            lock (_lock)
            {
                return _cache.ToArray();
            }
        }

        private static void StartRefresh()
        {
            if (Interlocked.Exchange(ref _refreshing, 1) != 0)
            {
                return;
            }

            Task.Run(() =>
            {
                try
                {
                    Refresh();
                }
                finally
                {
                    Interlocked.Increment(ref _attempts);
                    Interlocked.Exchange(ref _refreshing, 0);
                }
            });
        }

        public static void RefreshNow(int timeoutMs = 3000)
        {
            if (!OpenPakNetwork.Enabled)
            {
                return;
            }

            long deadline = Environment.TickCount64 + timeoutMs;
            while (Interlocked.Exchange(ref _refreshing, 1) != 0)
            {
                if (Environment.TickCount64 >= deadline)
                {
                    return;
                }

                Thread.Sleep(25);
            }

            try
            {
                Refresh();
            }
            finally
            {
                Interlocked.Increment(ref _attempts);
                Interlocked.Exchange(ref _refreshing, 0);
            }
        }

        private static void Refresh()
        {
            try
            {
                if (!OpenPakNetwork.Enabled)
                {
                    return;
                }

                OpenPakSession.Ensure(string.Empty);
                if (!OpenPakBaas.Ready)
                {
                    return;
                }

                int error = OpenPakBaas.SyncFriendList(true);
                if (error != OpenPakBaas.Ok)
                {
                    return;
                }

                OpenPakBaas.RefreshFriendRequests();

                // Presence changes on the same heartbeat; this keeps the cache in step with it.
                List<Entry> list = [];
                lock (_lock)
                {
                    _urls.Clear();
                    foreach (OpenPakBaasFriend friend in OpenPakBaas.Friends)
                    {
                        if (friend.Id == 0)
                        {
                            continue;
                        }

                        string gameName = string.Empty;
                        if (friend.ApplicationId != 0)
                        {
                            gameName = OpenPakGames.TryGet(friend.ApplicationId, out OpenPakGames.Game game) ? game.Name : string.Empty;
                        }

                        Entry entry = new(friend.Id, friend.Nickname, OpenPakPresenceState.AppFieldToBlob(friend.AppField), friend.Id, friend.State)
                        {
                            AppId = friend.ApplicationId,
                            Game = gameName,
                            Favorite = friend.IsFavorite,
                            Since = friend.CreatedAt / 1000,
                            LastSeen = friend.State == 0 ? friend.UpdatedAt : 0,
                            HasPicture = !string.IsNullOrEmpty(friend.ThumbnailUrl),
                            ThumbnailUrl = friend.ThumbnailUrl,
                            IsNew = friend.IsNewly,
                            OnlineNotification = friend.IsOnlineNotification,
                            Note = friend.Note,
                            Channel = friend.Channel,
                            State = friend.State,
                            Route = friend.Route,
                            PresenceGroupId = friend.PresenceGroupId,
                            AcdIndex = friend.AcdIndex,
                            CreatedAt = friend.CreatedAt,
                            UpdatedAt = friend.UpdatedAt,
                            Color = string.Empty,
                            BannerUrl = string.Empty,
                            Decoration = string.Empty,
                            Nameplate = string.Empty,
                            NameplateColor = string.Empty,
                        };

                        if (!string.IsNullOrEmpty(friend.ThumbnailUrl))
                        {
                            _urls[friend.Id] = friend.ThumbnailUrl;
                        }

                        list.Add(entry);
                    }

                    _cache = list;
                    _requests = OpenPakBaas.InboxRequests.Select(ToRequestEntry).Where(e => e.HasValue).Select(e => e!.Value).ToList();
                    _sent = OpenPakBaas.OutboxRequests.Select(ToRequestEntry).Where(e => e.HasValue).Select(e => e!.Value).ToList();
                    _loaded = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug?.Print(LogClass.ServiceFriend, $"friend list refresh failed: {ex.Message}");
            }
            finally
            {
                lock (_lock)
                {
                    _lastFetchMs = Environment.TickCount64;
                }
            }
        }

        private static Entry? ToRequestEntry(OpenPakBaasRequest request)
        {
            if (request == null || request.OtherId == 0)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(request.ThumbnailUrl))
            {
                lock (_lock)
                {
                    _urls[request.OtherId] = request.ThumbnailUrl;
                }
            }

            return new Entry(request.OtherId, request.Nickname, null, request.OtherId)
            {
                RequestedAt = request.CreatedAt,
                HasPicture = !string.IsNullOrEmpty(request.ThumbnailUrl),
                ThumbnailUrl = request.ThumbnailUrl,
                Channel = request.Channel,
                State = request.State,
                IsRead = request.Read,
                RequestId = request.Id,
                Route = request.Route,
                CreatedAt = request.CreatedAt,
                FriendCode = string.Empty,
            };
        }

        public static void Invalidate()
        {
            lock (_lock)
            {
                _cache = [];
                _requests = [];
                _sent = [];
                _lastFetchMs = 0;
                _loaded = false;
            }
        }

        private static bool ResolveRequestId(ulong id, bool inbox, out ulong requestId)
        {
            IReadOnlyList<OpenPakBaasRequest> requests = inbox ? OpenPakBaas.InboxRequests : OpenPakBaas.OutboxRequests;
            foreach (OpenPakBaasRequest request in requests)
            {
                if (request.Id == id || request.OtherId == id)
                {
                    requestId = request.Id;
                    return true;
                }
            }

            requestId = id;
            return id != 0;
        }

        public static bool Answer(ulong pid, bool accept)
        {
            ResolveRequestId(pid, inbox: true, out ulong requestId);
            bool ok = OpenPakBaas.AnswerFriendRequest(requestId, accept ? "AUTHORIZED" : "REJECTED");
            lock (_lock)
            {
                _lastFetchMs = 0;
            }
            return ok;
        }

        public static bool CancelRequest(ulong pid)
        {
            ResolveRequestId(pid, inbox: false, out ulong requestId);
            bool ok = OpenPakBaas.AnswerFriendRequest(requestId, "CANCELED");
            lock (_lock)
            {
                _lastFetchMs = 0;
            }
            return ok;
        }

        public static bool SendRequest(string friendCode)
        {
            (int error, OpenPakBaasUser user) = OpenPakBaas.UserByFriendCode(friendCode);
            if (error != OpenPakBaas.Ok || user == null)
            {
                return false;
            }

            bool sent = OpenPakBaas.SendFriendRequest(new OpenPakBaasSendRequest
            {
                TargetId = user.Id,
                Channel = "FRIEND_CODE",
                TargetName = user.Nickname,
                OwnName = OpenPakAccount.Username,
            });
            lock (_lock)
            {
                _lastFetchMs = 0;
            }
            return sent;
        }

        public static bool PlaysCurrentGame(Entry entry)
        {
            if (entry.Status <= 0 || entry.AppId == 0)
            {
                return false;
            }

            ulong currentGroup = CurrentPresenceGroupId;
            if (currentGroup == 0)
            {
                string current = CurrentTitleId;
                if (string.IsNullOrWhiteSpace(current) ||
                    !ulong.TryParse(current.Trim(), NumberStyles.HexNumber, null, out ulong cur))
                {
                    return false;
                }

                currentGroup = PresenceGroup(cur);
            }

            ulong friendGroup = entry.PresenceGroupId != 0 ? entry.PresenceGroupId : PresenceGroup(entry.AppId);
            return friendGroup == currentGroup;
        }

        // Splatoon 2 shares one NACP presence group across its regional versions.
        private static ulong PresenceGroup(ulong titleId) => titleId switch
        {
            0x0100F8F0000A2000 or 0x01003BC0000A0000 or 0x01003C700009C000 or 0x01003C700009C800 => 0x01003C700009C000,
            _ => titleId,
        };

        public static byte[] PlainImage(ulong pid)
            => _plainImages.TryGetValue(pid, out byte[] picture) && picture.Length > 0 ? picture : null;

        public static byte[] ProfileImage(ulong pid)
            => PlainImage(pid);

        public static byte[] ProfileImageCachedOrKick(ulong pid)
        {
            byte[] img = ProfileImage(pid);
            if (img == null)
            {
                Task.Run(() => FetchImage(pid));
            }

            return img;
        }

        public static byte[] ProfileImageWarm(ulong pid, int timeoutMs)
        {
            byte[] img = ProfileImage(pid);
            if (img != null)
            {
                return img;
            }

            WarmImages([pid], timeoutMs);
            return PlainImage(pid);
        }

        public static void WarmImages(IEnumerable<ulong> pids, int timeoutMs)
        {
            if (pids == null)
            {
                return;
            }

            List<ulong> wanted = [];
            HashSet<ulong> seen = [];
            foreach (ulong pid in pids)
            {
                if (pid != 0 && seen.Add(pid) && !_plainImages.ContainsKey(pid))
                {
                    wanted.Add(pid);
                }
            }

            if (wanted.Count == 0)
            {
                return;
            }

            foreach (ulong pid in wanted)
            {
                ulong target = pid;
                _ = Task.Run(async () =>
                {
                    await ImageFetchGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        FetchImage(target);
                    }
                    finally
                    {
                        ImageFetchGate.Release();
                    }
                });
            }

            long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            while (Environment.TickCount64 < deadline)
            {
                bool done = true;
                foreach (ulong pid in wanted)
                {
                    if (!_plainImages.ContainsKey(pid))
                    {
                        done = false;
                        break;
                    }
                }

                if (done)
                {
                    return;
                }

                Thread.Sleep(25);
            }
        }

        public static string PublicName(ulong pid, int timeoutMs)
        {
            if (pid == 0)
            {
                return null;
            }

            if (OpenPakAccount.Pid == pid && !string.IsNullOrEmpty(OpenPakAccount.Username))
            {
                return OpenPakAccount.Username;
            }

            foreach (Entry friend in Get())
            {
                if (friend.Pid == pid && !string.IsNullOrEmpty(friend.Name))
                {
                    return friend.Name;
                }
            }

            if (_publicNames.TryGetValue(pid, out string known))
            {
                return known;
            }

            OpenPakBaasUser cached = OpenPakBaas.CachedUser(pid);
            if (cached != null && !string.IsNullOrEmpty(cached.Nickname))
            {
                _publicNames[pid] = cached.Nickname;
                return cached.Nickname;
            }

            if (!_fetchingNames.TryAdd(pid, true))
            {
                return null;
            }

            Task.Run(() =>
            {
                try
                {
                    (int error, List<OpenPakBaasUser> users) = OpenPakBaas.FetchUsers([pid]);
                    if (error == OpenPakBaas.Ok && users.Count > 0 && !string.IsNullOrEmpty(users[0].Nickname))
                    {
                        _publicNames[pid] = users[0].Nickname;
                        OpenPakBaas.RememberUser(users[0]);
                    }
                }
                finally
                {
                    _fetchingNames.TryRemove(pid, out _);
                }
            });

            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline && !_publicNames.ContainsKey(pid))
            {
                Thread.Sleep(25);
            }

            return _publicNames.TryGetValue(pid, out string name) ? name : null;
        }

        private static void FetchImage(ulong pid)
        {
            if (!_fetchingImages.TryAdd(pid, true))
            {
                return;
            }

            byte[] data = Array.Empty<byte>();
            try
            {
                string url;
                lock (_lock)
                {
                    _urls.TryGetValue(pid, out url);
                }

                if (string.IsNullOrEmpty(url))
                {
                    OpenPakBaasFriend friend = OpenPakBaas.FindFriend(pid);
                    url = friend?.ThumbnailUrl;
                    if (string.IsNullOrEmpty(url))
                    {
                        OpenPakBaasUser user = OpenPakBaas.CachedUser(pid);
                        url = user?.ThumbnailUrl;
                    }
                }

                if (!string.IsNullOrEmpty(url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = url["https://".Length..];
                    int slash = rest.IndexOf('/');
                    string host = slash < 0 ? rest : rest[..slash];
                    string path = slash < 0 ? "/" : rest[slash..];
                    if (host.Length > 0 && !host.Contains(':'))
                    {
                        OpenPakResponse reply = OpenPakSession.Send("GET", host, path, null, string.Empty, string.Empty);
                        if (reply.Status == 200 && reply.BodyBytes.Length > 2 && reply.BodyBytes[0] == 0xFF && reply.BodyBytes[1] == 0xD8)
                        {
                            data = OpenPakImages.Fit(reply.BodyBytes, 256);
                        }
                    }
                }

                if (data.Length == 0)
                {
                    data = OpenPakImages.Default(pid, 256) ?? data;
                }
            }
            catch
            {
            }
            finally
            {
                _plainImages[pid] = data;
                _fetchingImages.TryRemove(pid, out _);
            }
        }

        public static string BannerOf(JsonElement account, out float[] crop)
        {
            crop = null;
            return string.Empty;
        }

        public static string PictureUrl(ulong pid)
        {
            foreach (Entry entry in Get())
            {
                if (entry.Pid == pid || (entry.Nsa != 0 && entry.Nsa == pid))
                {
                    return !string.IsNullOrEmpty(entry.ThumbnailUrl) ? entry.ThumbnailUrl : OpenPakLocalImages.DefaultAvatarUrl(entry.Pid);
                }
            }

            OpenPakBaasUser user = OpenPakBaas.CachedUser(pid);
            if (user != null && !string.IsNullOrEmpty(user.ThumbnailUrl))
            {
                return user.ThumbnailUrl;
            }

            return OpenPakLocalImages.DefaultAvatarUrl(pid);
        }

        public static void TellFriendNotificationShown(ulong pid) => FriendNotificationShown?.Invoke(pid);

        public static void TellFriendPageShown(ulong pid) => FriendPageShown?.Invoke(pid);

        public static void TellFriendDetailsAsked(ulong pid)
        {
            int turn = Interlocked.Increment(ref _detailsAsked);
            Task.Delay(250).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _detailsAsked) == turn)
                {
                    FriendPageShown?.Invoke(pid);
                }
            });
        }

        public static IReadOnlyList<Played> History(ulong pid, int timeoutMs, bool direct = false)
        {
            Sweeping = true;
            OpenPakBaasFriend friend = OpenPakBaas.FindFriend(pid);
            if (friend != null)
            {
                return BuildHistory(friend.PlayLog);
            }

            OpenPakBaasUserSetting own = OpenPakBaas.OwnUserSetting;
            if (pid == OpenPakAccount.Pid && own != null)
            {
                return BuildHistory(own.PlayLog);
            }

            return [];
        }

        private static List<Played> BuildHistory(List<OpenPakPlayLog> log)
        {
            List<Played> list = [];
            if (log == null)
            {
                return list;
            }

            foreach (OpenPakPlayLog item in log)
            {
                if (item.ApplicationId == 0 || OpenPakGames.IsSystemProgram(item.ApplicationId.ToString("x16")))
                {
                    continue;
                }

                string name = OpenPakGames.TryGet(item.ApplicationId, out OpenPakGames.Game game)
                    ? game.Name
                    : item.ApplicationId.ToString("X16");
                list.Add(new Played(item.ApplicationId, name, item.TotalPlayTime, item.LastPlayedAt));
            }

            list.Sort((a, b) => b.LastPlayed.CompareTo(a.LastPlayed));
            return list;
        }

        public static IReadOnlyList<Played> OwnHistory()
        {
            if ((_ownAt == 0 || Environment.TickCount64 - _ownAt > 120_000) &&
                OpenPakBaas.Ready && Interlocked.Exchange(ref _ownAsking, 1) == 0)
            {
                Task.Run(() =>
                {
                    try
                    {
                        OpenPakBaas.SyncUserSetting();
                        List<Played> list = BuildHistory(OpenPakBaas.OwnUserSetting?.PlayLog);
                        if (list.Count > 0 || _own.Count == 0)
                        {
                            _own = list;
                        }

                        _ownAt = Environment.TickCount64;
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _ownAsking, 0);
                    }
                });
            }

            return _own;
        }

        public static void PublishPresence(byte declaration, byte[] appField)
        {
            string uid = OpenPakConfig.ProfileId();
            ulong title = ulong.TryParse(CurrentTitleId, NumberStyles.HexNumber, null, out ulong parsed) ? parsed : 0;
            if (title == 0)
            {
                title = OpenPakPresenceState.Instance.Application.ApplicationId;
            }

            string appFieldJson = OpenPakPresenceState.BlobToAppField(appField);
            OpenPakPresenceState.Instance.Update(uid, title, declaration, appFieldJson);
        }

        public static void PublishGame()
        {
            OpenPakSession.SetRunningApplication(
                OpenPakConfig.ProfileId() == string.Empty ? 0UL : ParseTitle(CurrentTitleId),
                CurrentPresenceGroupId);
        }

        private static ulong ParseTitle(string hex)
            => ulong.TryParse(hex, NumberStyles.HexNumber, null, out ulong value) ? value : 0;

        public static void InitializePresence()
        {
            if (Interlocked.Exchange(ref _initializedPresence, 1) != 0)
            {
                return;
            }

            TitleIDs.CurrentApplication.Event += (_, e) =>
            {
                CurrentTitleId = e.NewValue.TryGet(out string tid) ? tid ?? string.Empty : string.Empty;
                CurrentAppDetail = string.Empty;
                ulong title = 0;
                if (!OpenPakGames.IsSystemProgram(CurrentTitleId))
                {
                    title = ParseTitle(CurrentTitleId);
                }

                OpenPakSession.SetRunningApplication(title, title != 0 ? CurrentPresenceGroupId : 0);
                OnGameLaunched(CurrentTitleId);
            };

            OpenPakSession.StartHeartbeat(() => CurrentTitleId);
        }
    }
}
