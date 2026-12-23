using Ryujinx.Common.Configuration;
using Ryujinx.Common;
using Ryujinx.Common.Logging;
using Ryujinx.OpenPak;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Ryujinx.Ava.Common.Locale;

namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// OpenPak account, social and invitation facade for the emulator UI.
    /// Account sign-in uses the OpenPak website API; friends and presence use Nintendo BAAS
    /// through the OpenPak console session.
    /// </summary>
    public static class OpenPakApi
    {
        public const string ReleaseChannel = "v1";

        public sealed class Friend
        {
            public ulong Pid;
            public string Username = "";
            public string Name = "";
            public string FriendCode = "";
            public string ImageBase64 = "";
            public bool Favorite;
            public int OnlineStatus;
            public string AppId = "";
            public string AppDetail = "";
            public string Game = "";
            public bool IsOnline => OnlineStatus != 0;
        }

        public sealed class HistoryItem
        {
            public string TitleId = "";
            public string Name = "";
            public string IconBase64 = "";
            public long Seconds;
            public string LastPlayed = "";
        }

        public sealed class BetaConfig
        {
            public bool OnlineEnabled;
            public string MinAppVersion = "0.0.0";
            public string MessageEn = "";
            public string MessageFr = "";
            public string ForceUpdateUrl = "";
        }

        public sealed class GameInvitation
        {
            public string Id = "";
            public ulong SenderPid;
            public string SenderName = "";
            public ulong TitleId;
            public byte[] UserData = [];
            public long ExpiresAt;
            public bool IsExpired => ExpiresAt != 0 && ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        public sealed class OpenPakPlayer
        {
            public ulong Pid;
            public string Name = "";
            public bool Known;
            public string AvatarUrl = "";
            public string FriendCode = "";
            public bool Host;
            public bool IsMe;
            public string TitleId = "";
            public DateTime SeenAt = DateTime.MinValue;
        }

        public sealed class OpenPakLobby
        {
            public bool InLobby;
            public string TitleId = "";
            public string Type = "";
            public string State = "";
            public string StateCode = "";
            public ulong Id;
            public int Count;
            public int Max;
            public List<OpenPakPlayer> Players = [];
        }

        public enum OnlineRefusalState
        {
            NotBlocked,
            Blocked,
            Unreachable,
        }

        public static event Action SessionRevoked;
        public static bool LastSocialReachable { get; private set; } = true;

        public static string BaseUrl() => OpenPakNetworkProfile.Site().TrimEnd('/');
        public static string SiteUrl() => OpenPakNetworkProfile.Site().TrimEnd('/');

        public static void AddAppHeader(HttpClient http)
        {
            if (http != null)
            {
                http.DefaultRequestHeaders.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
            }
        }

        private static string Uid()
        {
            string uid = OpenPakAccount.ProfileUserId;
            if (string.IsNullOrEmpty(uid) && !OpenPakWebAccount.HasAccount)
            {
                uid = OpenPakConfig.ProfileId();
            }

            return uid ?? string.Empty;
        }

        private static async Task<bool> EnsureSessionAsync()
        {
            if (!OpenPakNetwork.Enabled || !OpenPakWebAccount.HasAccount)
            {
                return false;
            }

            string uid = Uid();
            if (string.IsNullOrEmpty(uid))
            {
                return false;
            }

            return await Task.Run(() => OpenPakSession.Ensure(uid));
        }

        public static async Task<(bool ok, string error)> SignInAsync(string email, string password)
        {
            email = (email ?? string.Empty).Trim();
            if (email.Length == 0 || string.IsNullOrEmpty(password))
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogEmptyFieldsError]);
            }

            OpenPakAccountStatus status = await Task.Run(() => OpenPakWebAccount.SignIn(email, password));
            if (status != OpenPakAccountStatus.Ok)
            {
                return (false, DescribeStatus(status));
            }

            await Task.Run(() =>
            {
                OpenPakWebAccount.Me(out _);
                return 0;
            });
            return (true, string.Empty);
        }

        public static async Task<(bool ok, string error)> RegisterAsync(string email, string password, string displayName, string country = "", string birthday = "")
        {
            email = (email ?? string.Empty).Trim();
            displayName = (displayName ?? string.Empty).Trim();
            if (email.Length == 0 || string.IsNullOrEmpty(password) || displayName.Length == 0)
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogEmptyFieldsError]);
            }

            OpenPakAccountStatus status = await Task.Run(() => OpenPakWebAccount.Register(email, password, displayName, country, birthday));
            if (status != OpenPakAccountStatus.Ok)
            {
                return (false, DescribeStatus(status));
            }

            return (true, "Check your email to verify the account, then sign in.");
        }

        public static async Task<(bool ok, string error)> LinkProfileAsync(string uid)
        {
            if (string.IsNullOrEmpty(uid))
            {
                uid = Uid();
            }

            if (string.IsNullOrEmpty(uid))
            {
                return (false, "no firmware user is open");
            }

            if (OpenPakAccount.BelongsToOtherAccount(uid))
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ProfileAlreadyLinked]);
            }

            string error = await OpenPakWebAccount.LinkCurrentUserAsync(uid);
            if (!string.IsNullOrEmpty(error))
            {
                return (false, error);
            }

            OpenPakAccount.SetProfileUserId(uid);
            bool ok = await Task.Run(() => OpenPakSession.Ensure(uid));
            if (ok)
            {
                OpenPakAccount.RefreshActiveMetadata();
            }

            return ok ? (true, string.Empty) : (false, "could not sign in to the console server");
        }

        public static async Task<(bool ok, string error)> SignInAndLinkAsync(string email, string password, string uid = null)
        {
            (bool ok, string error) = await SignInAsync(email, password);
            if (!ok)
            {
                return (false, error);
            }

            if (!OpenPakWebAccount.EmailVerified)
            {
                return (false, "Your OpenPak account email is not verified yet. Check your inbox, then sign in again.");
            }

            return await LinkProfileAsync(uid ?? Uid());
        }

        private static string DescribeStatus(OpenPakAccountStatus status) => status switch
        {
            OpenPakAccountStatus.InvalidCredentials => LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogInvalidCredentialsError],
            OpenPakAccountStatus.TwoFactorRequired => "This account requires two-step verification; sign in on openpak.org first.",
            OpenPakAccountStatus.RateLimited => "Too many attempts. Wait a moment and try again.",
            OpenPakAccountStatus.Suspended => "This OpenPak account is suspended.",
            OpenPakAccountStatus.RegistrationsClosed => "Registrations are closed on this OpenPak instance.",
            OpenPakAccountStatus.Offline => LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_OnlineServersUnreachable],
            OpenPakAccountStatus.SignedOut => LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogInvalidCredentialsError],
            _ => LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogInvalidCredentialsError],
        };

        public static async Task<(OnlineRefusalState state, string reason)> GetOnlineRefusalAsync()
        {
            if (!OpenPakNetwork.Enabled || !OpenPakWebAccount.HasAccount)
            {
                return (OnlineRefusalState.Unreachable, string.Empty);
            }

            OpenPakAccountStatus status = OpenPakAccountStatus.Ok;
            OpenPakWebProfile profile = await Task.Run(() =>
            {
                OpenPakWebProfile me = OpenPakWebAccount.Me(out OpenPakAccountStatus s);
                status = s;
                return me;
            });

            if (status == OpenPakAccountStatus.Offline)
            {
                return (OnlineRefusalState.Unreachable, string.Empty);
            }

            if (status == OpenPakAccountStatus.SignedOut)
            {
                return (OnlineRefusalState.Blocked, "unlinked");
            }

            if (profile != null && !profile.EmailVerified)
            {
                return (OnlineRefusalState.Blocked, "unverified");
            }

            return (OnlineRefusalState.NotBlocked, string.Empty);
        }

        public static async Task<string> GetOnlineRefusalReasonAsync()
        {
            (OnlineRefusalState state, string reason) = await GetOnlineRefusalAsync();
            return state == OnlineRefusalState.Blocked ? reason : null;
        }

        public static async Task<(bool ok, string message)> SendReportAsync(string errorCode, string comment, bool attachLog = true)
        {
            await Task.CompletedTask;
            return (false, "Reporting is not available with OpenPak.");
        }

        public static async Task<(string name, byte[] image)> GetProfileSyncAsync()
        {
            if (!OpenPakWebAccount.HasAccount)
            {
                return (null, null);
            }

            string name = null;
            byte[] image = null;
            try
            {
                string uid = Uid();
                await Task.Run(() =>
                {
                    if (!string.IsNullOrEmpty(uid) && OpenPakNetwork.Enabled)
                    {
                        OpenPakSession.Ensure(uid);
                        name = OpenPakSession.Nickname(uid);
                        image = FetchImageUrl(OpenPakSession.ThumbnailUrl(uid));
                    }

                    if (string.IsNullOrEmpty(name))
                    {
                        OpenPakWebProfile me = OpenPakWebAccount.Me(out _);
                        name = me?.DisplayName;
                    }
                });

                if (string.IsNullOrEmpty(name))
                {
                    name = OpenPakWebAccount.DisplayName;
                }

                MirrorLocalProfile(name, image);
            }
            catch
            {
            }

            return (name, image);
        }

        private static void MirrorLocalProfile(string name, byte[] image)
        {
            try
            {
                var am = RyujinxApp.MainWindow?.AccountManager;
                string bound = OpenPakAccount.ProfileUserId;

                if (am == null || string.IsNullOrEmpty(bound))
                {
                    return;
                }

                foreach (var profile in am.GetAllUsers())
                {
                    if (profile.UserId.ToString() != bound)
                    {
                        continue;
                    }

                    if (image is { Length: > 0 } && (profile.Image == null || !profile.Image.AsSpan().SequenceEqual(image)))
                    {
                        am.SetUserImage(profile.UserId, image);
                    }

                    if (!string.IsNullOrEmpty(name) && profile.Name != name)
                    {
                        am.SetUserName(profile.UserId, name);
                    }

                    break;
                }
            }
            catch
            {
            }
        }

        public static async Task<(BetaConfig cfg, bool reachable)> GetBetaConfigAsync()
        {
            await Task.CompletedTask;
            OpenPakBootResult boot = OpenPakBoot.Last;
            return (new BetaConfig
            {
                OnlineEnabled = boot.Enabled,
                MinAppVersion = "0.0.0",
                MessageEn = boot.Error ?? string.Empty,
                MessageFr = boot.Error ?? string.Empty,
                ForceUpdateUrl = SiteUrl() + "/downloads",
            }, boot.Enabled);
        }

        public static async Task TouchSessionAsync()
        {
            if (OpenPakAccount.IsLinked)
            {
                await EnsureSessionAsync();
            }
        }

        public static async Task<List<HistoryItem>> SyncHistoryAsync(List<HistoryItem> local)
        {
            List<HistoryItem> result = local?.Where(h => h != null).Select(CloneHistory).ToList() ?? [];
            try
            {
                if (!await EnsureSessionAsync())
                {
                    return result;
                }

                await Task.Run(() =>
                {
                    OpenPakBaas.SyncUserSetting();
                    MergePlayLog(result, OpenPakBaas.OwnUserSetting?.PlayLog);
                });
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] history sync failed: {ex.Message}");
            }

            return result.Where(h => !OpenPakGames.IsSystemProgram(h.TitleId)).OrderByDescending(h => ParseHistoryTime(h.LastPlayed)).ToList();
        }

        private static HistoryItem CloneHistory(HistoryItem item) => new()
        {
            TitleId = item.TitleId ?? "",
            Name = item.Name ?? "",
            IconBase64 = item.IconBase64 ?? "",
            Seconds = item.Seconds,
            LastPlayed = item.LastPlayed ?? "",
        };

        private static long ParseHistoryTime(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return 0;
            }

            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
                ? parsed.ToUnixTimeSeconds()
                : 0;
        }

        private static void MergePlayLog(List<HistoryItem> target, List<OpenPakPlayLog> log)
        {
            if (log == null)
            {
                return;
            }

            foreach (OpenPakPlayLog entry in log)
            {
                if (entry == null || entry.ApplicationId == 0)
                {
                    continue;
                }

                string titleId = entry.ApplicationId.ToString("x16");
                if (OpenPakGames.IsSystemProgram(titleId))
                {
                    continue;
                }

                HistoryItem existing = target.FirstOrDefault(h => string.Equals(h.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
                string name = existing?.Name;
                if (string.IsNullOrEmpty(name) && OpenPakGames.TryGet(entry.ApplicationId, out OpenPakGames.Game game))
                {
                    name = game.Name;
                }

                string lastPlayed = entry.LastPlayedAt > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(entry.LastPlayedAt).UtcDateTime.ToString("o", CultureInfo.InvariantCulture)
                    : "";

                if (existing != null)
                {
                    existing.Seconds = Math.Max(existing.Seconds, entry.TotalPlayTime);
                    if (string.IsNullOrEmpty(existing.Name)) existing.Name = name ?? titleId;
                    if (ParseHistoryTime(lastPlayed) > ParseHistoryTime(existing.LastPlayed)) existing.LastPlayed = lastPlayed;
                }
                else
                {
                    target.Add(new HistoryItem
                    {
                        TitleId = titleId,
                        Name = string.IsNullOrEmpty(name) ? titleId : name,
                        Seconds = entry.TotalPlayTime,
                        LastPlayed = lastPlayed,
                    });
                }
            }
        }

        public static async Task<List<HistoryItem>> GetFriendHistoryAsync(ulong pid)
        {
            List<HistoryItem> history = [];
            try
            {
                if (!await EnsureSessionAsync())
                {
                    return history;
                }

                await Task.Run(() =>
                {
                    OpenPakBaasFriend friend = OpenPakBaas.FindFriend(pid);
                    List<OpenPakPlayLog> log = friend?.PlayLog;
                    if (log == null || log.Count == 0)
                    {
                        OpenPakBaasUser cached = OpenPakBaas.CachedUser(pid);
                        log = cached?.PlayLog;
                        if (log == null || log.Count == 0)
                        {
                            (int error, List<OpenPakBaasUser> users) = OpenPakBaas.FetchUsers([pid]);
                            if (error == OpenPakBaas.Ok && users.Count > 0)
                            {
                                log = users[0].PlayLog;
                            }
                        }
                    }

                    MergePlayLog(history, log);
                });
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] friend history failed: {ex.Message}");
            }

            history.Sort((a, b) => b.LastPlayed.CompareTo(a.LastPlayed));
            return history;
        }

        public static async Task<(List<Friend> friends, List<Friend> requests)> GetSocialAsync()
        {
            List<Friend> friends = [];
            List<Friend> requests = [];
            if (!await EnsureSessionAsync())
            {
                return (friends, requests);
            }

            try
            {
                bool reachable = false;
                await Task.Run(() =>
                {
                    int error = OpenPakBaas.SyncFriendList(true);
                    LastSocialReachable = error == OpenPakBaas.Ok;
                    if (error != OpenPakBaas.Ok)
                    {
                        return;
                    }

                    reachable = true;
                    OpenPakBaas.RefreshFriendRequests();

                    List<ulong> imageIds = [];
                    foreach (OpenPakBaasFriend baas in OpenPakBaas.Friends)
                    {
                        if (baas.Id != 0)
                        {
                            imageIds.Add(baas.Id);
                        }
                    }

                    foreach (OpenPakBaasRequest request in OpenPakBaas.InboxRequests)
                    {
                        if (request != null && request.OtherId != 0)
                        {
                            imageIds.Add(request.OtherId);
                        }
                    }

                    // The UI shows avatars from the in-memory image cache; warm it here so friend
                    // pictures are available on the first launch instead of only after a game has
                    // used the friend service.
                    OpenPakFriends.WarmImages(imageIds, 2000);

                    foreach (OpenPakBaasFriend baas in OpenPakBaas.Friends)
                    {
                        if (baas.Id == 0)
                        {
                            continue;
                        }

                        string gameName = "";
                        if (baas.ApplicationId != 0)
                        {
                            gameName = OpenPakGames.TryGet(baas.ApplicationId, out OpenPakGames.Game game)
                                ? game.Name
                                : "";
                        }

                        friends.Add(new Friend
                        {
                            Pid = baas.Id,
                            Username = baas.Nickname,
                            Name = baas.Nickname,
                            Favorite = baas.IsFavorite,
                            OnlineStatus = baas.State,
                            AppId = baas.ApplicationId != 0 ? baas.ApplicationId.ToString("x16") : "",
                            Game = gameName,
                            AppDetail = "",
                            ImageBase64 = ImageBase64Of(baas.Id),
                        });
                    }

                    foreach (OpenPakBaasRequest request in OpenPakBaas.InboxRequests)
                    {
                        if (request == null || request.OtherId == 0)
                        {
                            continue;
                        }

                        requests.Add(new Friend
                        {
                            Pid = request.OtherId,
                            Username = request.Nickname,
                            Name = request.Nickname,
                            ImageBase64 = ImageBase64Of(request.OtherId),
                        });
                    }
                });

                LastSocialReachable = reachable;
            }
            catch (Exception ex)
            {
                LastSocialReachable = false;
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] GetSocial failed: {ex.Message}");
            }

            return (friends, requests);
        }

        private static string ImageBase64Of(ulong pid)
        {
            byte[] image = OpenPakFriends.ProfileImage(pid);
            return image is { Length: > 0 } ? Convert.ToBase64String(image) : "";
        }

        private static string NormalizeFriendCode(string code)
        {
            string value = (code ?? string.Empty).Trim().ToUpperInvariant().Replace(" ", "");
            if (value.StartsWith("SW-", StringComparison.Ordinal))
            {
                value = value[3..];
            }

            string digits = value.Replace("-", "");
            if (digits.Length == 12 && digits.All(char.IsDigit))
            {
                return $"SW-{digits[..4]}-{digits[4..8]}-{digits[8..]}";
            }

            return value.StartsWith("SW-", StringComparison.Ordinal) ? value : "SW-" + value;
        }

        public static async Task<(bool ok, string message)> AddFriendAsync(string friendCode)
        {
            if (!await EnsureSessionAsync())
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_OnlineProblemNoProfile]);
            }

            string normalized = NormalizeFriendCode(friendCode);
            string sentMessage = "";
            bool ok = await Task.Run(() =>
            {
                (int error, OpenPakBaasUser user) = OpenPakBaas.UserByFriendCode(normalized);
                if (error != OpenPakBaas.Ok || user == null)
                {
                    return false;
                }

                (int relError, OpenPakBaasRelationship relationship) = OpenPakBaas.FetchRelationship(user.Id);
                if (relError == OpenPakBaas.Ok && relationship != null)
                {
                    if (relationship.IsFriend)
                    {
                        sentMessage = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendAlreadyFriends];
                        return true;
                    }

                    if (relationship.IsBlocking)
                    {
                        return false;
                    }
                }

                bool sent = OpenPakBaas.SendFriendRequest(new OpenPakBaasSendRequest
                {
                    TargetId = user.Id,
                    Channel = "FRIEND_CODE",
                    TargetName = user.Nickname,
                    OwnName = OpenPakAccount.Username,
                });
                if (sent)
                {
                    sentMessage = LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_FriendRequestSent, user.Nickname);
                    OpenPakBaas.RefreshFriendRequests();
                }

                return sent;
            });

            if (ok)
            {
                return (true, sentMessage);
            }

            return (false, "Could not send the friend request.");
        }

        private static bool FindRequestId(ulong id, out ulong requestId)
        {
            foreach (OpenPakBaasRequest request in OpenPakBaas.InboxRequests)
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

        public static async Task<bool> AcceptFriendAsync(ulong pid)
        {
            try
            {
                if (!await EnsureSessionAsync())
                {
                    return false;
                }

                return await Task.Run(() =>
                {
                    FindRequestId(pid, out ulong requestId);
                    return OpenPakBaas.AnswerFriendRequest(requestId, "AUTHORIZED");
                });
            }
            catch
            {
                return false;
            }
        }

        public static async Task<int> AcceptAllRequestsAsync()
        {
            int accepted = 0;
            if (!await EnsureSessionAsync())
            {
                return 0;
            }

            await Task.Run(() =>
            {
                OpenPakBaas.RefreshFriendRequests();
                foreach (OpenPakBaasRequest request in OpenPakBaas.InboxRequests.ToArray())
                {
                    if (request != null && OpenPakBaas.AnswerFriendRequest(request.Id, "AUTHORIZED"))
                    {
                        accepted++;
                    }
                }
            });

            return accepted;
        }

        public static async Task<bool> DeclineFriendAsync(ulong pid)
        {
            try
            {
                if (!await EnsureSessionAsync())
                {
                    return false;
                }

                return await Task.Run(() =>
                {
                    FindRequestId(pid, out ulong requestId);
                    return OpenPakBaas.AnswerFriendRequest(requestId, "REJECTED");
                });
            }
            catch
            {
                return false;
            }
        }

        public static async Task RemoveFriendAsync(ulong pid)
        {
            try
            {
                if (await EnsureSessionAsync())
                {
                    await Task.Run(() => OpenPakBaas.DeleteFriend(pid));
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] RemoveFriend failed: {ex.Message}");
            }
        }

        public static async Task SetFavoriteAsync(ulong pid, bool favorite)
        {
            try
            {
                if (await EnsureSessionAsync())
                {
                    await Task.Run(() => OpenPakBaas.PatchFriend(pid, "replace", "/isFavorite", favorite));
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] SetFavorite failed: {ex.Message}");
            }
        }

        public static async Task<(bool ok, string message)> SendGameInvitationAsync(ulong titleId, IReadOnlyList<ulong> recipients, byte[] userData, byte[] description)
        {
            if (!await EnsureSessionAsync())
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_OnlineProblemNoProfile]);
            }

            List<string> receiverIds = (recipients ?? []).Take(15).Select(OpenPakBaas.ReceiverId).ToList();
            if (receiverIds.Count == 0)
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_GameInviteStartGame]);
            }

            string messageText = description is { Length: > 0 } ? Encoding.UTF8.GetString(description) : string.Empty;
            int error = await Task.Run(() => OpenPakBaas.SendInvitation(
                receiverIds,
                titleId,
                0,
                titleId,
                userData ?? [],
                string.IsNullOrEmpty(messageText) ? [] : [("en-US", messageText)],
                applicationIdMatch: true));

            return error == OpenPakBaas.Ok
                ? (true, string.Empty)
                : (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_GameInviteStartGame]);
        }

        public static async Task<List<GameInvitation>> GetGameInvitationsAsync()
        {
            if (!await EnsureSessionAsync())
            {
                return [];
            }

            try
            {
                return await Task.Run(() =>
                {
                    OpenPakSession.RefreshInvitations();
                    List<GameInvitation> invitations = [];
                    foreach (OpenPakSession.Invitation item in OpenPakSession.Invitations)
                    {
                        if (!ulong.TryParse(item.SenderId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong sender))
                        {
                            ulong.TryParse(item.SenderId, NumberStyles.Integer, CultureInfo.InvariantCulture, out sender);
                        }

                        ulong.TryParse(item.TitleId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong titleId);
                        invitations.Add(new GameInvitation
                        {
                            Id = item.Id,
                            SenderPid = sender,
                            SenderName = item.SenderName,
                            TitleId = titleId,
                            UserData = item.AppParam ?? [],
                            ExpiresAt = item.ExpiresAt > 0 ? item.ExpiresAt : item.CreatedAt + 5 * 60,
                        });
                    }

                    return invitations;
                });
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] GetGameInvitations failed: {ex.Message}");
                return null;
            }
        }

        public static async Task DismissGameInvitationAsync(string id)
        {
            try
            {
                await Task.Run(() => OpenPakSession.DismissInvitation(id ?? string.Empty));
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] DismissGameInvitation failed: {ex.Message}");
            }
        }

        public static async Task<OpenPakLobby> GetMyLobbyAsync()
        {
            await Task.CompletedTask;
            return new OpenPakLobby();
        }

        public static async Task<List<OpenPakPlayer>> GetRecentPlayersAsync()
        {
            await Task.CompletedTask;
            return [];
        }

        public static async Task<(bool ok, string message)> ReportPlayerAsync(ulong pid, string reason, string comment)
        {
            await Task.CompletedTask;
            return (false, "Reporting is not available with OpenPak.");
        }

        private static readonly ConcurrentDictionary<ulong, byte[]> _avatarCache = new();
        private static readonly ConcurrentDictionary<ulong, long> _avatarRetryAfter = new();

        private static string AvatarUrlFor(ulong pid)
        {
            OpenPakBaasFriend friend = OpenPakBaas.FindFriend(pid);
            if (!string.IsNullOrEmpty(friend?.ThumbnailUrl))
            {
                return friend.ThumbnailUrl;
            }

            OpenPakBaasUser user = OpenPakBaas.CachedUser(pid);
            if (!string.IsNullOrEmpty(user?.ThumbnailUrl))
            {
                return user.ThumbnailUrl;
            }

            foreach (OpenPakBaasRequest request in OpenPakBaas.InboxRequests)
            {
                if (request.OtherId == pid && !string.IsNullOrEmpty(request.ThumbnailUrl))
                {
                    return request.ThumbnailUrl;
                }
            }

            if (OpenPakAccount.Pid == pid)
            {
                return OpenPakSession.ThumbnailUrl(Uid());
            }

            return string.Empty;
        }

        public static async Task<byte[]> GetAvatarAsync(ulong pid, string url)
        {
            if (pid == 0)
            {
                return null;
            }

            if (_avatarCache.TryGetValue(pid, out byte[] cached))
            {
                return cached;
            }

            byte[] data = await Task.Run(() =>
            {
                if (_avatarRetryAfter.TryGetValue(pid, out long retryAfter) && Environment.TickCount64 < retryAfter)
                {
                    return _avatarCache.TryGetValue(pid, out byte[] known) ? known : null;
                }

                string target = AvatarUrlFor(pid);
                if (string.IsNullOrEmpty(target) && !string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri parsed) && parsed.Scheme == "https")
                {
                    target = url;
                }

                byte[] fetched = FetchImageUrl(target);
                if (fetched is { Length: > 0 })
                {
                    _avatarCache[pid] = fetched;
                    _avatarRetryAfter.TryRemove(pid, out _);
                }
                else
                {
                    // Sign-in or the social cache may not be ready yet: retry shortly instead
                    // of remembering the failure for the rest of the session.
                    _avatarRetryAfter[pid] = Environment.TickCount64 + 5000;
                }

                return fetched;
            });

            return data;
        }

        private static byte[] FetchImageUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || uri.Scheme != "https")
            {
                return null;
            }

            try
            {
                if (OpenPakNetwork.Enabled)
                {
                    OpenPakResponse reply = OpenPakSession.Send("GET", uri.Host, uri.PathAndQuery, null, "", "");
                    if (reply.Status == 200 && IsJpeg(reply.BodyBytes))
                    {
                        return OpenPakImages.Fit(reply.BodyBytes, 256);
                    }
                }

                using HttpClient http = OpenPakHttp.CreatePublicClient(uri.GetLeftPart(UriPartial.Authority), TimeSpan.FromSeconds(10));
                byte[] bytes = http.GetByteArrayAsync(uri).GetAwaiter().GetResult();
                if (IsJpeg(bytes))
                {
                    return OpenPakImages.Fit(bytes, 256);
                }
            }
            catch
            {
            }

            return null;
        }

        private static bool IsJpeg(byte[] bytes)
            => bytes is { Length: > 2 } && bytes[0] == 0xFF && bytes[1] == 0xD8;

        public static async Task<(bool ok, string message)> SetUsernameAsync(string username)
        {
            username = (username ?? string.Empty).Trim();
            if (username.Length == 0)
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_GuestProfileNicknameInvalid]);
            }

            if (!await EnsureSessionAsync())
            {
                return (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_OnlineProblemNoProfile]);
            }

            bool ok = await OpenPakSession.UpdateNicknameAsync(Uid(), username);
            return ok
                ? (true, string.Empty)
                : (false, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_GuestProfileNicknameInvalid]);
        }

        public static async Task<bool> SetProfileImageAsync(byte[] jpeg)
        {
            if (jpeg == null || jpeg.Length == 0)
            {
                return false;
            }

            try
            {
                if (!await EnsureSessionAsync())
                {
                    return false;
                }

                string uid = Uid();
                bool ok = await OpenPakSession.UploadProfileImageAsync(uid, jpeg);
                if (ok)
                {
                    _avatarCache[OpenPakAccount.Pid] = jpeg;
                }

                return ok;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] SetProfileImage failed: {ex.Message}");
                return false;
            }
        }
    }
}
