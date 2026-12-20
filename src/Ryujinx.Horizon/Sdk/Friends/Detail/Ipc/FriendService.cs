using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.Horizon.Common;
using Ryujinx.Horizon.Sdk.Account;
using Ryujinx.Horizon.Sdk.OsTypes;
using Ryujinx.Horizon.Sdk.Settings;
using Ryujinx.Horizon.Sdk.Sf;
using Ryujinx.Horizon.Sdk.Sf.Hipc;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Ryujinx.Horizon.Sdk.Friends.Detail.Ipc
{
    partial class FriendService : IFriendService, IDisposable
    {
        private const int ModuleId = 121;
        private const int FriendRecordV2Size = 0x220;
        private const int RecordFriendSize = 0x200;
        private const int RecordRequestSize = 0x200;
        private const int RecordBlockedSize = 0x200;
        private const int RecordInvitationSize = 0x500;
        private const int RecordProfileExtraSize = 0x400;
        private const int RecordProfileExtraV2Size = 0x4A8;
        private const int RecordInvitationGroupSize = 0x1400;
        private const int RecordUserSettingSize = 0x800;

        private readonly IEmulatorAccountManager _accountManager;
        private readonly FriendsServicePermissionLevel _permissionLevel;
        private SystemEventType _completionEvent;
        private bool _isAsyncSession;

        public FriendService(IEmulatorAccountManager accountManager, FriendsServicePermissionLevel permissionLevel)
        {
            _accountManager = accountManager;
            _permissionLevel = permissionLevel;

            Os.CreateSystemEvent(out _completionEvent, EventClearMode.ManualClear, interProcess: true).AbortOnFailure();
            Os.SignalSystemEvent(ref _completionEvent);
        }

        private bool HasPermission(FriendsServicePermissionLevel mask)
        {
            return ((int)_permissionLevel & (int)mask) != 0;
        }

        private static Result PermissionDenied => new(ModuleId, 90);
        private static Result FriendNotFound => new(ModuleId, 2411);
        private static Result UserNotFound => new(ModuleId, 2221);

        private static bool IsOpenPakProfile(Uid userId)
        {
            string bound = OpenPakAccount.ProfileUserId;
            return string.IsNullOrEmpty(bound) || string.Equals(bound, userId.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        private static bool AvailableFor(Uid userId)
        {
            return !userId.IsNull && OpenPakNetwork.Enabled && OpenPakBaas.Ready && IsOpenPakProfile(userId);
        }

        private static string PresenceKey(Uid userId)
        {
            string profile = OpenPakConfig.ProfileId();
            return !string.IsNullOrEmpty(profile) ? profile : userId.ToString();
        }

        private static ulong OwnPresenceGroupId()
        {
            return OpenPakPresenceState.Instance.OwnPresenceGroupId;
        }

        private static void WriteFixed(Span<byte> destination, string value)
        {
            destination.Clear();
            if (string.IsNullOrEmpty(value) || destination.Length < 2)
            {
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(value);
            int length = Math.Min(bytes.Length, destination.Length - 1);
            while (length > 0 && length < bytes.Length && (bytes[length] & 0xC0) == 0x80)
            {
                length--;
            }

            bytes.AsSpan(0, length).CopyTo(destination);
        }

        private static void WriteNickname(Span<byte> destination, string value)
        {
            destination.Clear();
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(value);
            int length = Math.Min(bytes.Length, 32);
            while (length > 0 && length < bytes.Length && (bytes[length] & 0xC0) == 0x80)
            {
                length--;
            }

            bytes.AsSpan(0, length).CopyTo(destination);
        }

        private static string ReadCString(ReadOnlySpan<byte> field)
        {
            int end = field.IndexOf((byte)0);
            if (end < 0)
            {
                end = field.Length;
            }

            return Encoding.UTF8.GetString(field[..end]);
        }

        private static bool ValidAppFieldKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            foreach (char c in key)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        private static void WriteAppFieldBlob(Span<byte> blob, string appField)
        {
            blob.Clear();
            if (string.IsNullOrEmpty(appField) || appField[0] != '{' || appField[^1] != '}')
            {
                return;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(appField);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                int offset = 0;
                foreach (JsonProperty property in doc.RootElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.String || !ValidAppFieldKey(property.Name))
                    {
                        continue;
                    }

                    byte[] key = Encoding.UTF8.GetBytes(property.Name);
                    byte[] value = Encoding.UTF8.GetBytes(property.Value.GetString() ?? string.Empty);
                    if (offset + key.Length + value.Length + 2 > blob.Length)
                    {
                        break;
                    }

                    key.CopyTo(blob[offset..]);
                    offset += key.Length + 1;
                    value.CopyTo(blob[offset..]);
                    offset += value.Length + 1;
                }
            }
            catch
            {
            }
        }

        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        private static string BlobToAppField(byte[] blob)
        {
            if (blob == null || blob.Length == 0)
            {
                return "{}";
            }

            List<(string Key, string Value)> pairs = [];
            int pos = 0;
            while (pos < blob.Length && blob[pos] != 0)
            {
                int keyEnd = Array.IndexOf(blob, (byte)0, pos);
                if (keyEnd < 0)
                {
                    return "{}";
                }

                string key = Encoding.UTF8.GetString(blob, pos, keyEnd - pos);
                pos = keyEnd + 1;
                int valueEnd = Array.IndexOf(blob, (byte)0, pos);
                if (valueEnd < 0)
                {
                    return "{}";
                }

                string value;
                try
                {
                    value = StrictUtf8.GetString(blob, pos, valueEnd - pos);
                }
                catch (DecoderFallbackException)
                {
                    return "{}";
                }

                pos = valueEnd + 1;

                if (!ValidAppFieldKey(key) || pairs.Any(p => p.Key == key))
                {
                    return "{}";
                }

                pairs.Add((key, value));
            }

            if (pairs.Count == 0)
            {
                return "{}";
            }

            Dictionary<string, string> map = new();
            foreach ((string key, string value) in pairs)
            {
                map[key] = value;
            }

            return JsonSerializer.Serialize(map);
        }

        private static bool IsArmsSessionActive(ReadOnlySpan<byte> appField)
        {
            int pos = 0;
            while (pos < appField.Length)
            {
                int end = appField[pos..].IndexOf((byte)0);
                int tokenEnd = end < 0 ? appField.Length : pos + end;
                if (tokenEnd == pos)
                {
                    break;
                }

                string key = Encoding.ASCII.GetString(appField[pos..tokenEnd]);
                pos = tokenEnd + 1;
                if (pos >= appField.Length)
                {
                    break;
                }

                int valueEnd = appField[pos..].IndexOf((byte)0);
                int valueTokenEnd = valueEnd < 0 ? appField.Length : pos + valueEnd;
                string value = Encoding.ASCII.GetString(appField[pos..valueTokenEnd]);
                pos = valueTokenEnd + 1;

                if (key == "JoinMode")
                {
                    return value is "1" or "2" or "3" or "4";
                }
            }

            return false;
        }

        private static List<OpenPakBaasFriend> GetFriends()
        {
            OpenPakFriends.Get();
            return [.. OpenPakBaas.Friends];
        }

        private static bool Played(OpenPakBaasFriend friend, ulong presenceGroupId)
        {
            return presenceGroupId != 0 && friend.PlayLog != null && friend.PlayLog.Any(entry => entry.PresenceGroupId == presenceGroupId);
        }

        private static bool Matches(OpenPakBaasFriend friend, SizedFriendFilter filter)
        {
            switch (filter.PresenceStatus)
            {
                case PresenceStatusFilter.Online:
                    if (friend.State != 1) return false;
                    break;
                case PresenceStatusFilter.OnlinePlay:
                    if (friend.State != 2) return false;
                    break;
                case PresenceStatusFilter.OnlineOrOnlinePlay:
                    if (friend.State == 0) return false;
                    break;
            }

            if (filter.IsFavoriteOnly && !friend.IsFavorite)
            {
                return false;
            }

            ulong ownGroup = OwnPresenceGroupId();
            bool inOwnGroup = friend.ApplicationId != 0 && friend.PresenceGroupId == ownGroup;

            if (filter.IsSameAppPresenceOnly && !inOwnGroup)
            {
                return false;
            }

            if (filter.IsSameAppPlayedOnly && !inOwnGroup && !Played(friend, ownGroup))
            {
                return false;
            }

            if (filter.IsArbitraryAppPlayedOnly &&
                !(friend.ApplicationId != 0 && friend.PresenceGroupId == filter.PresenceGroupId) &&
                !Played(friend, filter.PresenceGroupId))
            {
                return false;
            }

            return true;
        }

        private static List<OpenPakBaasFriend> Filtered(SizedFriendFilter filter, int offset)
        {
            List<OpenPakBaasFriend> result = [];
            if (offset < 0)
            {
                return result;
            }

            int skipped = 0;
            foreach (OpenPakBaasFriend friend in GetFriends())
            {
                if (!Matches(friend, filter))
                {
                    continue;
                }

                if (skipped < offset)
                {
                    skipped++;
                    continue;
                }

                result.Add(friend);
            }

            return result;
        }

        private static void WriteFriendImpl(Span<byte> record, Uid localUser, OpenPakBaasFriend friend, bool viewer)
        {
            record.Clear();
            MemoryMarshal.Write(record[..16], in localUser);
            BitConverter.TryWriteBytes(record.Slice(0x10, 8), friend.Id);
            WriteNickname(record.Slice(0x18, 0x21), friend.Nickname);

            bool playing = friend.State != 0;
            bool known = playing || friend.UpdatedAt > 0;
            ulong applicationId = known ? friend.ApplicationId : 0;
            ulong presenceGroupId = known ? friend.PresenceGroupId : 0;
            bool sameGroup = applicationId != 0 && presenceGroupId == OwnPresenceGroupId();

            BitConverter.TryWriteBytes(record.Slice(0x40, 8), applicationId);
            BitConverter.TryWriteBytes(record.Slice(0x48, 8), presenceGroupId);
            BitConverter.TryWriteBytes(record.Slice(0x50, 8), friend.UpdatedAt);
            record[0x58] = (byte)Math.Clamp(friend.State, 0, 2);
            record[0x5C] = (byte)(sameGroup ? 1 : 0);

            if (playing && (sameGroup || viewer))
            {
                WriteAppFieldBlob(record.Slice(0x60, 0xC0), friend.AppField);
            }

            record[0x120] = (byte)(friend.IsFavorite ? 1 : 0);
            record[0x121] = (byte)(friend.IsNewly ? 1 : 0);
            record[0x128] = 1;
        }

        private static void WriteFriendV2(Span<byte> record, Uid localUser, OpenPakBaasFriend friend)
        {
            record.Clear();
            MemoryMarshal.Write(record[..16], in localUser);
            BitConverter.TryWriteBytes(record.Slice(0x10, 8), friend.Id);
            WriteNickname(record.Slice(0x18, 0x21), friend.Nickname);
            WriteFixed(record.Slice(0x40, 0xA0), friend.ThumbnailUrl);

            bool playing = friend.State != 0;
            bool known = playing || friend.UpdatedAt > 0;
            int state = Math.Clamp(friend.State, 0, 2);
            if (state != 0 || friend.UpdatedAt > 0)
            {
                ulong applicationId = known ? friend.ApplicationId : 0;
                ulong presenceGroupId = known ? friend.PresenceGroupId : 0;

                BitConverter.TryWriteBytes(record.Slice(0xE0, 8), applicationId);
                record[0xEC] = friend.AcdIndex;
                BitConverter.TryWriteBytes(record.Slice(0xF0, 8), presenceGroupId);
                BitConverter.TryWriteBytes(record.Slice(0xF8, 8), friend.UpdatedAt);
                record[0x100] = (byte)state;

                if (state != 0)
                {
                    WriteAppFieldBlob(record.Slice(0x108, 0xC0), friend.AppField);
                }
            }

            WriteFixed(record.Slice(0x1C8, 0x51), friend.Note);
            record[0x219] = (byte)(friend.IsFavorite ? 1 : 0);
            record[0x21A] = (byte)(friend.IsNewly ? 1 : 0);
            record[0x21F] = 1;
        }

        private static OpenPakBaasUser UserOf(ulong id)
        {
            if (id == 0)
            {
                return null;
            }

            OpenPakBaasFriend friend = OpenPakBaas.FindFriend(id);
            if (friend != null)
            {
                return new OpenPakBaasUser
                {
                    Id = friend.Id,
                    Nickname = friend.Nickname,
                    ThumbnailUrl = friend.ThumbnailUrl,
                    PlayLog = friend.PlayLog ?? [],
                };
            }

            OpenPakBaasUser cached = OpenPakBaas.CachedUser(id);
            if (cached != null)
            {
                return cached;
            }

            foreach (OpenPakBaasRequest request in OpenPakBaas.InboxRequests.Concat(OpenPakBaas.OutboxRequests))
            {
                if (request.OtherId == id)
                {
                    return new OpenPakBaasUser
                    {
                        Id = id,
                        Nickname = request.Nickname,
                        ThumbnailUrl = request.ThumbnailUrl,
                        PlayLog = [],
                    };
                }
            }

            OpenPakBaasUserSetting own = OpenPakBaas.OwnUserSetting;
            if (own != null && own.Id == id)
            {
                return new OpenPakBaasUser
                {
                    Id = own.Id,
                    Nickname = own.Nickname,
                    ThumbnailUrl = own.ThumbnailUrl,
                    PlayLog = own.PlayLog ?? [],
                };
            }

            if (OpenPakAccount.IsLinked && OpenPakAccount.Pid == id)
            {
                return new OpenPakBaasUser
                {
                    Id = id,
                    Nickname = OpenPakAccount.Username ?? string.Empty,
                    ThumbnailUrl = OpenPakFriends.PictureUrl(id),
                    PlayLog = [],
                };
            }

            return null;
        }

        private static OpenPakBaasUser UserOfWithWarm(ulong id, List<ulong> warm)
        {
            OpenPakBaasUser user = UserOf(id);
            if (user == null && warm != null)
            {
                warm.Add(id);
            }

            return user;
        }

        private static void WarmUsers(List<ulong> ids)
        {
            if (ids == null || ids.Count == 0)
            {
                return;
            }

            OpenPakBaas.RunInBackground(() => OpenPakBaas.WarmUsers(ids));
        }

        private static void WriteProfile(Span<byte> record, OpenPakBaasUser user)
        {
            record.Clear();
            BitConverter.TryWriteBytes(record.Slice(0x00, 8), user.Id);
            WriteNickname(record.Slice(0x08, 0x21), user.Nickname);
            WriteFixed(record.Slice(0x30, 0xA0), user.ThumbnailUrl);
            record[0xD0] = 1;
        }

        private static void WritePlayLogEntry(Span<byte> slot, OpenPakPlayLog log)
        {
            ulong counts = (uint)Math.Clamp(log.TotalPlayCount, 0, uint.MaxValue);
            ulong played = (uint)Math.Clamp(log.TotalPlayTime, 0, uint.MaxValue);
            ulong packed = counts | (played << 32);
            BitConverter.TryWriteBytes(slot.Slice(0x00, 8), log.ApplicationId);
            BitConverter.TryWriteBytes(slot.Slice(0x08, 8), log.PresenceGroupId);
            BitConverter.TryWriteBytes(slot.Slice(0x10, 8), packed);
            BitConverter.TryWriteBytes(slot.Slice(0x18, 8), log.FirstPlayedAt);
            BitConverter.TryWriteBytes(slot.Slice(0x20, 8), log.LastPlayedAt);
        }

        private static void WriteLegacyPlayLogEntry(Span<byte> slot, OpenPakPlayLog log)
        {
            slot.Clear();
            BitConverter.TryWriteBytes(slot.Slice(0x00, 8), log.ApplicationId);
            BitConverter.TryWriteBytes(slot.Slice(0x08, 8), log.PresenceGroupId);
            BitConverter.TryWriteBytes(slot.Slice(0x18, 4), 1);
            BitConverter.TryWriteBytes(slot.Slice(0x1C, 4), (int)Math.Min(int.MaxValue, log.TotalPlayTime / 60));
            BitConverter.TryWriteBytes(slot.Slice(0x28, 8), log.LastPlayedAt);
        }

        private static List<OpenPakPlayLog> PlayLogFor(ulong id)
        {
            OpenPakBaasUser user = UserOf(id);
            return user?.PlayLog ?? [];
        }

        private static void FillProfileExtra(Span<byte> record, OpenPakBaasUser user, bool v2)
        {
            record.Clear();
            BitConverter.TryWriteBytes(record.Slice(0x00, 8), user.Id);
            WriteNickname(record.Slice(0x08, 0x21), user.Nickname);
            WriteFixed(record.Slice(0x30, 0xA0), user.ThumbnailUrl);

            List<OpenPakPlayLog> playLog = user.PlayLog ?? [];
            int entrySize = v2 ? 0x30 : 0x28;
            int validOffset = v2 ? 0x490 : 0x3F0;
            int max = Math.Min(20, Math.Max(0, (validOffset - 0xD0) / entrySize));
            for (int i = 0; i < playLog.Count && i < max; i++)
            {
                Span<byte> slot = record.Slice(0xD0 + i * entrySize, entrySize);
                if (v2)
                {
                    WriteLegacyPlayLogEntry(slot, playLog[i]);
                }
                else
                {
                    WritePlayLogEntry(slot, playLog[i]);
                }
            }

            record[validOffset] = 1;
        }

        private static void WriteRequestRecord(Span<byte> record, Uid localUser, OpenPakBaasRequest request, int listType, bool v2)
        {
            record.Clear();
            MemoryMarshal.Write(record[..16], in localUser);
            BitConverter.TryWriteBytes(record.Slice(0x10, 8), request.Id);
            BitConverter.TryWriteBytes(record.Slice(0x18, 8), request.OtherId);
            WriteNickname(record.Slice(0x20, 0x21), request.Nickname);
            WriteFixed(record.Slice(0x48, 0xA0), request.ThumbnailUrl);
            BitConverter.TryWriteBytes(record.Slice(0xE8, 4), (uint)listType);
            BitConverter.TryWriteBytes(record.Slice(0xEC, 4), (uint)request.Channel);
            BitConverter.TryWriteBytes(record.Slice(0xF0, 4), (uint)request.State);
            BitConverter.TryWriteBytes(record.Slice(0xF8, 8), request.Route?.ApplicationId ?? 0);

            int routeGroupOffset = v2 ? 0x108 : 0x100;
            int routeNameOffset = v2 ? 0x110 : 0x108;
            int routeLangOffset = v2 ? 0x150 : 0x148;
            int createdOffset = v2 ? 0x158 : 0x150;
            int readOffset = v2 ? 0x160 : 0x158;
            int validOffset = v2 ? 0x161 : 0x159;
            int routeOffset = v2 ? 0x168 : 0x160;

            if (v2)
            {
                record[0x104] = request.Route?.AcdIndex ?? 0;
            }

            BitConverter.TryWriteBytes(record.Slice(routeGroupOffset, 8), request.Route?.PresenceGroupId ?? 0);
            WriteFixed(record.Slice(routeNameOffset, 0x40), request.Route?.Name ?? string.Empty);
            WriteFixed(record.Slice(routeLangOffset, 8), request.Route?.Language ?? string.Empty);
            BitConverter.TryWriteBytes(record.Slice(createdOffset, 8), request.CreatedAt);
            record[readOffset] = (byte)(request.Read ? 1 : 0);
            record[validOffset] = 1;

            Span<byte> route = record[routeOffset..];
            string catalog = request.Route?.CatalogId ?? string.Empty;
            if (catalog.Length == 32 &&
                OpenPakBaas.TryHexText(catalog[..16], out ulong high) &&
                OpenPakBaas.TryHexText(catalog[16..], out ulong low))
            {
                BitConverter.TryWriteBytes(route[..8], high);
                BitConverter.TryWriteBytes(route.Slice(8, 8), low);
            }
            else
            {
                WriteFixed(route[..Math.Min(0x20, route.Length)], request.Route?.MiiName ?? string.Empty);
                if (route.Length > 0x20)
                {
                    WriteFixed(route.Slice(0x20, Math.Min(0x10, route.Length - 0x20)), request.Route?.MiiImageUrlParam ?? string.Empty);
                }
            }
        }

        private static void WriteBlockedUser(Span<byte> record, Uid localUser, OpenPakBaasBlock block)
        {
            record.Clear();
            MemoryMarshal.Write(record[..16], in localUser);
            BitConverter.TryWriteBytes(record.Slice(0x10, 8), block.Id);
            WriteNickname(record.Slice(0x18, 0x21), block.Nickname);
            WriteFixed(record.Slice(0x40, 0xA0), block.ThumbnailUrl);
            BitConverter.TryWriteBytes(record.Slice(0xE0, 4), (uint)block.Reason);
            BitConverter.TryWriteBytes(record.Slice(0xE8, 8), block.Route?.ApplicationId ?? 0);
            BitConverter.TryWriteBytes(record.Slice(0xF0, 8), block.Route?.PresenceGroupId ?? 0);
            WriteFixed(record.Slice(0xF8, 0x40), block.Route?.Name ?? string.Empty);
            WriteFixed(record.Slice(0x138, 8), block.Route?.Language ?? string.Empty);
            BitConverter.TryWriteBytes(record.Slice(0x140, 8), block.CreatedAt);
            record[0x148] = 1;
        }

        private static void WriteInvitation(Span<byte> record, OpenPakBaasInvitation invitation)
        {
            record.Clear();
            BitConverter.TryWriteBytes(record.Slice(0x00, 8), invitation.Id);
            BitConverter.TryWriteBytes(record.Slice(0x08, 8), invitation.GroupId);
            BitConverter.TryWriteBytes(record.Slice(0x10, 8), invitation.SenderId);
            BitConverter.TryWriteBytes(record.Slice(0x18, 8), invitation.ApplicationId);
            BitConverter.TryWriteBytes(record.Slice(0x20, 8), invitation.ApplicationGroupId);
            int dataSize = Math.Min(invitation.ApplicationData?.Length ?? 0, 0x400);
            BitConverter.TryWriteBytes(record.Slice(0x28, 4), (uint)dataSize);
            BitConverter.TryWriteBytes(record.Slice(0x30, 8), invitation.CreatedAt);
            record[0x38] = (byte)(invitation.Read ? 1 : 0);
            record[0x39] = (byte)(invitation.ApplicationIdMatch ? 1 : 0);
            record[0x3A] = 1;
            if (dataSize > 0)
            {
                invitation.ApplicationData.AsSpan(0, dataSize).CopyTo(record.Slice(0xE0, dataSize));
            }
        }

        private static void WriteInvitationGroup(Span<byte> record, OpenPakBaasInvitationGroup group)
        {
            record.Clear();
            BitConverter.TryWriteBytes(record.Slice(0x00, 8), group.Id);
            BitConverter.TryWriteBytes(record.Slice(0x08, 8), group.SenderId);

            int receivers = Math.Min(group.Receivers?.Count ?? 0, 16);
            for (int i = 0; i < receivers; i++)
            {
                BitConverter.TryWriteBytes(record.Slice(0x10 + i * 8, 8), group.Receivers[i]);
            }

            BitConverter.TryWriteBytes(record.Slice(0x90, 4), receivers);
            BitConverter.TryWriteBytes(record.Slice(0x98, 8), group.ApplicationId);
            BitConverter.TryWriteBytes(record.Slice(0xA0, 8), group.ApplicationGroupId);

            for (int i = 0; i < 16; i++)
            {
                string message = group.Messages != null && i < group.Messages.Count ? group.Messages[i] : string.Empty;
                WriteFixed(record.Slice(0xA8 + i * 0xC0, 0xC0), message);
            }

            int dataSize = Math.Min(group.ApplicationData?.Length ?? 0, 0x400);
            BitConverter.TryWriteBytes(record.Slice(0xCA8, 4), (uint)dataSize);
            BitConverter.TryWriteBytes(record.Slice(0xCB0, 8), group.CreatedAt);
            record[0xCB8] = (byte)(group.ApplicationIdMatch ? 1 : 0);
            record[0xCB9] = 1;
            if (dataSize > 0)
            {
                group.ApplicationData.AsSpan(0, dataSize).CopyTo(record.Slice(0xD60, dataSize));
            }
        }

        private static void WriteFriendSetting(Span<byte> record, Uid localUser, ulong friendId, OpenPakBaasFriend friend, bool v2)
        {
            record.Clear();
            MemoryMarshal.Write(record[..16], in localUser);
            BitConverter.TryWriteBytes(record.Slice(0x10, 8), friendId);
            if (v2)
            {
                WriteFixed(record.Slice(0x18, 0x51), friend?.Note ?? string.Empty);
                record[0x69] = (byte)(friend?.IsFavorite == true ? 1 : 0);
                record[0x6A] = (byte)(friend?.IsNewly == true ? 1 : 0);
                record[0x6B] = (byte)(friend?.IsOnlineNotification == true ? 1 : 0);
            }
            else
            {
                record[0x18] = (byte)(friend?.IsFavorite == true ? 1 : 0);
                record[0x19] = (byte)(friend?.IsNewly == true ? 1 : 0);
                record[0x1A] = (byte)(friend?.IsOnlineNotification == true ? 1 : 0);
            }
        }

        private static void WriteUserSetting(Span<byte> record, Uid localUser, ulong networkUserId, string nickname, string thumbnailUrl,
            string friendCode, int presencePermission, int playLogPermission, bool friendRequestReception, long regenerableAt,
            List<OpenPakPlayLog> playLog, bool v2, bool valid)
        {
            record.Clear();
            MemoryMarshal.Write(record[..16], in localUser);
            BitConverter.TryWriteBytes(record.Slice(0x10, 4), (uint)presencePermission);
            BitConverter.TryWriteBytes(record.Slice(0x14, 4), (uint)playLogPermission);
            record[0x18] = (byte)(friendRequestReception ? 1 : 0);
            WriteFixed(record.Slice(0x20, 0x20), friendCode ?? string.Empty);
            BitConverter.TryWriteBytes(record.Slice(0x40, 8), regenerableAt);
            BitConverter.TryWriteBytes(record.Slice(0x48, 8), networkUserId);
            WriteNickname(record.Slice(0x50, 0x21), nickname ?? string.Empty);
            WriteFixed(record.Slice(0x78, 0xA0), thumbnailUrl ?? string.Empty);

            int entrySize = v2 ? 0x30 : 0x28;
            int validOffset = v2 ? 0x4D8 : 0x438;
            int max = Math.Min(20, Math.Max(0, (validOffset - 0x118) / entrySize));
            for (int i = 0; playLog != null && i < playLog.Count && i < max; i++)
            {
                Span<byte> slot = record.Slice(0x118 + i * entrySize, entrySize);
                if (v2)
                {
                    WriteLegacyPlayLogEntry(slot, playLog[i]);
                }
                else
                {
                    WritePlayLogEntry(slot, playLog[i]);
                }
            }

            if (valid)
            {
                record[validOffset] = 1;
            }
        }

        private static Result FromBaas(int error)
        {
            return error == OpenPakBaas.Ok ? Result.Success : new Result(ModuleId, (ushort)error);
        }

        private static string ScreenNameName(InAppScreenName screenName)
        {
            return ReadCString(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref screenName, 1))[..0x40]);
        }

        private static string ScreenNameLanguage(InAppScreenName screenName)
        {
            ReadOnlySpan<byte> raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref screenName, 1)).Slice(0x40, 8);
            int end = raw.IndexOf((byte)0);
            if (end < 0)
            {
                end = raw.Length;
            }

            StringBuilder builder = new();
            for (int i = 0; i < end; i++)
            {
                builder.Append(raw[i] < 0x80 ? (char)raw[i] : '?');
            }

            return builder.ToString();
        }

        private static string RequestChannel(int channel)
        {
            if (channel >= 1 && channel <= OpenPakBaas.Channels.Length)
            {
                return OpenPakBaas.Channels[channel - 1];
            }

            return "FRIEND_CODE";
        }

        [CmifCommand(0)]
        public Result GetCompletionEvent([CopyHandle] out int completionEventHandle)
        {
            if (!_isAsyncSession)
            {
                _isAsyncSession = true;
                Os.ClearSystemEvent(ref _completionEvent);
            }

            completionEventHandle = Os.GetReadableHandleOfSystemEvent(ref _completionEvent);
            return Result.Success;
        }

        [CmifCommand(1)]
        public Result Cancel()
        {
            return Result.Success;
        }

        [CmifCommand(10100)]
        public Result GetFriendListIds(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer)] Span<NetworkServiceAccountId> friendIds,
            Uid userId,
            int offset,
            SizedFriendFilter filter,
            ulong pidPlaceholder,
            [ClientProcessId] ulong pid)
        {
            count = 0;
            if (userId.IsNull || offset < 0)
            {
                return FriendResult.InvalidArgument;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            List<OpenPakBaasFriend> friends = Filtered(filter, offset);
            int n = Math.Min(friends.Count, friendIds.Length);
            for (int i = 0; i < n; i++)
            {
                friendIds[i] = new NetworkServiceAccountId(friends[i].Id);
            }

            count = n;
            return Result.Success;
        }

        [CmifCommand(10101)]
        public Result GetFriendList(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<FriendImpl> friendList,
            Uid userId,
            int offset,
            SizedFriendFilter filter,
            ulong pidPlaceholder,
            [ClientProcessId] ulong pid)
        {
            count = 0;
            if (userId.IsNull || offset < 0)
            {
                return FriendResult.InvalidArgument;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            List<OpenPakBaasFriend> friends = Filtered(filter, offset);
            bool viewer = HasPermission(FriendsServicePermissionLevel.ViewerMask);
            Span<byte> raw = MemoryMarshal.AsBytes(friendList);
            int max = Math.Min(friends.Count, raw.Length / RecordFriendSize);
            for (int i = 0; i < max; i++)
            {
                WriteFriendImpl(raw.Slice(i * RecordFriendSize, RecordFriendSize), userId, friends[i], viewer);
            }

            count = max;
            return Result.Success;
        }

        [CmifCommand(10102)]
        public Result UpdateFriendInfo(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<FriendImpl> info,
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<NetworkServiceAccountId> friendIds,
            ulong pidPlaceholder,
            [ClientProcessId] ulong pid)
        {
            if (userId.IsNull || friendIds.Length != info.Length)
            {
                return FriendResult.InvalidArgument;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            Span<byte> raw = MemoryMarshal.AsBytes(info);
            bool viewer = HasPermission(FriendsServicePermissionLevel.ViewerMask);
            for (int i = 0; i < info.Length; i++)
            {
                Span<byte> record = raw.Slice(i * RecordFriendSize, RecordFriendSize);
                record.Clear();
                OpenPakBaasFriend friend = OpenPakBaas.FindFriend(friendIds[i].Id);
                if (friend != null)
                {
                    WriteFriendImpl(record, userId, friend, viewer);
                }
            }

            return Result.Success;
        }

        [CmifCommand(10110)]
        public Result GetFriendProfileImage(
            out int size,
            Uid userId,
            NetworkServiceAccountId friendId,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<byte> profileImage)
        {
            size = 0;
            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            byte[] jpeg = OpenPakFriends.ProfileImageCachedOrKick(friendId.Id);
            if (jpeg == null || jpeg.Length == 0 || jpeg.Length > profileImage.Length)
            {
                return Result.Success;
            }

            jpeg.CopyTo(profileImage);
            size = jpeg.Length;
            return Result.Success;
        }

        [CmifCommand(10120)]
        public Result CheckFriendListAvailability(out bool listAvailable, Uid userId)
        {
            listAvailable = AvailableFor(userId) ? OpenPakBaas.FriendListAvailable : true;
            return Result.Success;
        }

        [CmifCommand(10121)]
        public Result EnsureFriendListAvailable(Uid userId)
        {
            if (AvailableFor(userId) && !OpenPakBaas.FriendListAvailable)
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.SyncFriendList(true));
            }

            return Result.Success;
        }

        [CmifCommand(10200)]
        public Result SendFriendRequestForApplication(
            Uid userId,
            NetworkServiceAccountId friendId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg2,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg3,
            ulong pidPlaceholder,
            [ClientProcessId] ulong pid)
        {
            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            ulong titleId = ulong.TryParse(OpenPakFriends.CurrentTitleId, System.Globalization.NumberStyles.HexNumber, null, out ulong parsed) ? parsed : 0;
            ulong presenceGroupId = OpenPakFriends.CurrentPresenceGroupId != 0 ? OpenPakFriends.CurrentPresenceGroupId : titleId;
            OpenPakBaasSendRequest send = new()
            {
                TargetId = friendId.Id,
                Channel = "IN_APP",
                ApplicationId = titleId,
                PresenceGroupId = presenceGroupId,
                TargetName = ScreenNameName(arg2),
                TargetLanguage = ScreenNameLanguage(arg2),
                OwnName = ScreenNameName(arg3),
                OwnLanguage = ScreenNameLanguage(arg3),
            };

            OpenPakBaas.RunInBackground(() => OpenPakBaas.SendFriendRequest(send));
            return Result.Success;
        }

        [CmifCommand(10211)]
        public Result AddFacedFriendRequestForApplication(
            Uid userId,
            FacedFriendRequestRegistrationKey key,
            Nickname nickname,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.MapAlias)] ReadOnlySpan<byte> arg3,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg4,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg5,
            ulong pidPlaceholder,
            [ClientProcessId] ulong pid)
        {
            Logger.Stub?.PrintStub(LogClass.ServiceFriend, new { userId, pidPlaceholder });
            return Result.Success;
        }

        [CmifCommand(10400)]
        public Result GetBlockedUserListIds(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer)] Span<NetworkServiceAccountId> blockedIds,
            Uid userId,
            int offset)
        {
            count = 0;
            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            IReadOnlyList<OpenPakBaasBlock> blocks = OpenPakBaas.Blocks;
            int skipped = 0;
            foreach (OpenPakBaasBlock block in blocks)
            {
                if (skipped < Math.Max(offset, 0))
                {
                    skipped++;
                    continue;
                }

                if (count >= blockedIds.Length)
                {
                    break;
                }

                blockedIds[count++] = new NetworkServiceAccountId(block.Id);
            }

            return Result.Success;
        }

        [CmifCommand(10420)]
        public Result CheckBlockedUserListAvailability(out bool listAvailable, Uid userId)
        {
            listAvailable = AvailableFor(userId) ? OpenPakBaas.BlockListAvailable : true;
            return Result.Success;
        }

        [CmifCommand(10421)]
        public Result EnsureBlockedUserListAvailable(Uid userId)
        {
            if (AvailableFor(userId) && !OpenPakBaas.BlockListAvailable)
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.SyncBlockList());
            }

            return Result.Success;
        }

        [CmifCommand(10500)]
        public Result GetProfileList(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<ProfileImpl> profileList,
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<NetworkServiceAccountId> friendIds)
        {
            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            Span<byte> raw = MemoryMarshal.AsBytes(profileList);
            List<ulong> warm = [];
            int count = Math.Min(profileList.Length, friendIds.Length);
            for (int i = 0; i < count; i++)
            {
                Span<byte> record = raw.Slice(i * 0x100, 0x100);
                record.Clear();
                OpenPakBaasUser user = UserOfWithWarm(friendIds[i].Id, warm);
                if (user != null)
                {
                    WriteProfile(record, user);
                }
            }

            WarmUsers(warm);
            return Result.Success;
        }

        [CmifCommand(10600)]
        public Result DeclareOpenOnlinePlaySession(Uid userId)
        {
            if (userId.IsNull)
            {
                return FriendResult.InvalidArgument;
            }

            if (AvailableFor(userId))
            {
                OpenPakPresenceState.Instance.DeclareOpenOnlinePlaySession(PresenceKey(userId));
            }

            _accountManager.OpenUserOnlinePlay(userId);
            return Result.Success;
        }

        [CmifCommand(10601)]
        public Result DeclareCloseOnlinePlaySession(Uid userId)
        {
            if (userId.IsNull)
            {
                return FriendResult.InvalidArgument;
            }

            if (AvailableFor(userId))
            {
                OpenPakPresenceState.Instance.DeclareCloseOnlinePlaySession(PresenceKey(userId));
            }

            _accountManager.CloseUserOnlinePlay(userId);
            return Result.Success;
        }

        [CmifCommand(10610)]
        public Result UpdateUserPresence(
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0xE0)] in UserPresenceImpl userPresence,
            ulong pidPlaceholder,
            [ClientProcessId] ulong pid)
        {
            if (userId.IsNull)
            {
                return FriendResult.InvalidArgument;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            try
            {
                UserPresenceImpl presence = userPresence;
                Span<byte> raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref presence, 1));
                byte declaration = raw[0x18];
                byte[] blob = raw.Slice(0x20, 0xC0).ToArray();

                if (IsArmsSessionActive(blob))
                {
                    declaration = 1;
                }

                string title = OpenPakFriends.CurrentTitleId;
                ulong titleId = ulong.TryParse(title, System.Globalization.NumberStyles.HexNumber, null, out ulong parsed) ? parsed : 0;
                if (titleId == 0)
                {
                    titleId = OpenPakPresenceState.Instance.Application.ApplicationId;
                }

                OpenPakPresenceState.Instance.Update(PresenceKey(userId), titleId, declaration, BlobToAppField(blob));
            }
            catch
            {
            }

            return Result.Success;
        }

        [CmifCommand(10700)]
        public Result GetPlayHistoryRegistrationKey(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x40)] out PlayHistoryRegistrationKey registrationKey,
            Uid userId,
            bool arg2)
        {
            if (userId.IsNull)
            {
                registrationKey = default;
                return FriendResult.InvalidArgument;
            }

            Uid randomGuid = new();
            Guid.NewGuid().TryWriteBytes(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref randomGuid, 1)));
            registrationKey = new()
            {
                Type = 0x101,
                KeyIndex = (byte)(Random.Shared.Next() & 7),
                UserIdBool = 0,
                UnknownBool = (byte)(arg2 ? 1 : 0),
                Reserved = new(),
                Uuid = randomGuid,
                HmacHash = new(),
            };

            return Result.Success;
        }

        [CmifCommand(10701)]
        public Result GetPlayHistoryRegistrationKeyWithNetworkServiceAccountId(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x40)] out PlayHistoryRegistrationKey registrationKey,
            NetworkServiceAccountId friendId,
            bool arg2)
        {
            registrationKey = default;
            return Result.Success;
        }

        [CmifCommand(10702)]
        public Result AddPlayHistory(
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x40)] in PlayHistoryRegistrationKey registrationKey,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg2,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg3,
            ulong pidPlaceholder,
            [ClientProcessId] ulong pid)
        {
            return Result.Success;
        }

        [CmifCommand(11000)]
        public Result GetProfileImageUrl(out Url imageUrl, Url url, int imageSize)
        {
            imageUrl = default;
            byte[] inputBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref url, 1)).ToArray();
            int length = Array.IndexOf(inputBytes, (byte)0);
            if (length < 0)
            {
                length = inputBytes.Length;
            }

            string input = Encoding.UTF8.GetString(inputBytes, 0, length);
            bool fullSize = imageSize == 256 &&
                (input.Contains("/1/", StringComparison.Ordinal) || input.Contains("/2/", StringComparison.Ordinal));
            string sized = fullSize ? input : input + "?width=" + imageSize + "&height=" + imageSize;
            byte[] output = Encoding.UTF8.GetBytes(sized);
            if (output.Length < 0xA0)
            {
                output.AsSpan().CopyTo(imageUrl.Path);
            }
            else
            {
                imageUrl = url;
            }

            return Result.Success;
        }

        [CmifCommand(20100)]
        public Result GetFriendCount(out int count, Uid userId, SizedFriendFilter filter, ulong pidPlaceholder, [ClientProcessId] ulong pid)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                count = Filtered(filter, 0).Count;
            }

            return Result.Success;
        }

        [CmifCommand(20101)]
        public Result GetNewlyFriendCount(out int count, Uid userId)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                count = GetFriends().Count(friend => friend.IsNewly);
            }

            return Result.Success;
        }

        [CmifCommand(20102)]
        public Result GetFriendDetailedInfo(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x800)] out FriendDetailedInfoImpl detailedInfo,
            Uid userId,
            NetworkServiceAccountId friendId)
        {
            return GetFriendDetailedInfoCore(out detailedInfo, userId, friendId);
        }

        [CmifCommand(20107)]
        public Result GetFriendDetailedInfoV2(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x800)] out FriendDetailedInfoImpl detailedInfo,
            Uid userId,
            NetworkServiceAccountId friendId)
        {
            return GetFriendDetailedInfoCore(out detailedInfo, userId, friendId);
        }

        private Result GetFriendDetailedInfoCore(out FriendDetailedInfoImpl detailedInfo, Uid userId, NetworkServiceAccountId friendId)
        {
            detailedInfo = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakBaasFriend friend = OpenPakBaas.FindFriend(friendId.Id);
            if (friend == null)
            {
                return FriendNotFound;
            }

            Span<byte> info = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref detailedInfo, 1));
            info.Clear();
            MemoryMarshal.Write(info[..16], in userId);
            BitConverter.TryWriteBytes(info.Slice(0x10, 8), friend.Id);
            WriteNickname(info.Slice(0x18, 0x21), friend.Nickname);
            WriteFixed(info.Slice(0x40, 0xA0), friend.ThumbnailUrl);

            List<OpenPakPlayLog> playLog = friend.PlayLog ?? [];
            int count = Math.Min(playLog.Count, 20);
            for (int i = 0; i < count; i++)
            {
                WritePlayLogEntry(info.Slice(0xE0 + i * 0x28, 0x28), playLog[i]);
            }

            info[0x400] = (byte)(count > 0 ? 1 : 0);
            BitConverter.TryWriteBytes(info.Slice(0x4B8, 4), (uint)friend.Channel);
            info[0x520] = 1;
            BitConverter.TryWriteBytes(info.Slice(0x5D0, 8), friend.CreatedAt);

            if (!OpenPakFriends.Sweeping)
            {
                OpenPakActivity.Set("Friend:" + friend.Nickname);
            }

            if (friendId.Id != 0)
            {
                OpenPakFriends.TellFriendDetailsAsked(friendId.Id);
            }

            return Result.Success;
        }

        [CmifCommand(20103)]
        public Result SyncFriendList(Uid userId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.SyncFriendList(true));
            }

            return Result.Success;
        }

        [CmifCommand(20104)]
        public Result RequestSyncFriendList(Uid userId)
        {
            return SyncFriendList(userId);
        }

        [CmifCommand(20108)]
        public Result GetFriendListForViewerV2(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<FriendImpl> friendList,
            Uid userId,
            int offset,
            SizedFriendFilter filter)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            Span<byte> raw = MemoryMarshal.AsBytes(friendList);
            raw.Clear();
            if (raw.Length == 0 || userId.IsNull)
            {
                return FriendResult.InvalidArgument;
            }

            if (AvailableFor(userId))
            {
                List<OpenPakBaasFriend> friends = Filtered(filter, offset);
                int max = Math.Min(friends.Count, raw.Length / FriendRecordV2Size);
                for (int i = 0; i < max; i++)
                {
                    WriteFriendV2(raw.Slice(i * FriendRecordV2Size, FriendRecordV2Size), userId, friends[i]);
                }

                count = max;
                if (offset == 0)
                {
                    OpenPakActivity.Set("FriendList");
                }
            }

            return Result.Success;
        }

        [CmifCommand(20109)]
        public Result GetFriendDetailListV2(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<byte> records,
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<NetworkServiceAccountId> friendIds)
        {
            records.Clear();
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (userId.IsNull || friendIds.Length == 0 || records.Length < friendIds.Length * FriendRecordV2Size)
            {
                return FriendResult.InvalidArgument;
            }

            if (AvailableFor(userId))
            {
                for (int i = 0; i < friendIds.Length && (i + 1) * FriendRecordV2Size <= records.Length; i++)
                {
                    OpenPakBaasFriend friend = OpenPakBaas.FindFriend(friendIds[i].Id);
                    if (friend != null)
                    {
                        WriteFriendV2(records.Slice(i * FriendRecordV2Size, FriendRecordV2Size), userId, friend);
                    }
                }
            }

            return Result.Success;
        }

        [CmifCommand(20110)]
        public Result LoadFriendSetting(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x40)] out FriendSettingImpl friendSetting,
            Uid userId,
            NetworkServiceAccountId friendId)
        {
            friendSetting = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakBaasFriend friend = OpenPakBaas.FindFriend(friendId.Id);
            if (friend == null)
            {
                return FriendNotFound;
            }

            WriteFriendSetting(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref friendSetting, 1)), userId, friendId.Id, friend, v2: false);
            return Result.Success;
        }

        [CmifCommand(20111)]
        public Result GetFriendPresenceV2(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, FriendPresenceV2Impl.Size)] out FriendPresenceV2Impl presence,
            Uid userId,
            NetworkServiceAccountId friendId)
        {
            presence = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakBaasFriend friend = OpenPakBaas.FindFriend(friendId.Id);
            if (friend == null)
            {
                return FriendNotFound;
            }

            WriteFriendSetting(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref presence, 1)), userId, friendId.Id, friend, v2: true);
            return Result.Success;
        }

        [CmifCommand(20200)]
        public Result GetReceivedFriendRequestCount(out int count, out int count2, Uid userId)
        {
            count = 0;
            count2 = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakFriends.Get();
                foreach (OpenPakBaasRequest request in OpenPakBaas.InboxRequests)
                {
                    if (request.Read) count2++;
                    else count++;
                }
            }

            return Result.Success;
        }

        [CmifCommand(20201)]
        public Result GetFriendRequestList(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<FriendRequestImpl> requestList,
            Uid userId,
            int arg3,
            int arg4)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakFriends.Get();
            int offset = Math.Max(arg3, 0);
            int listType = arg4;
            IReadOnlyList<OpenPakBaasRequest> box = listType == 1 ? OpenPakBaas.OutboxRequests
                : listType == 2 ? OpenPakBaas.InboxRequests : [];

            Span<byte> raw = MemoryMarshal.AsBytes(requestList);
            for (int i = offset; i < box.Count && count < requestList.Length; i++)
            {
                WriteRequestRecord(raw.Slice(count * RecordRequestSize, RecordRequestSize), userId, box[i], listType, v2: false);
                count++;
            }

            return Result.Success;
        }

        [CmifCommand(20203)]
        public Result GetFriendRequestReceivedNotificationCount(out int count, Uid userId)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            return Result.Success;
        }

        [CmifCommand(20202)]
        public Result GetFriendRequestListV2(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<byte> requestList,
            Uid userId,
            int offset,
            int type)
        {
            count = 0;
            requestList.Clear();
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakFriends.Get();
            IReadOnlyList<OpenPakBaasRequest> box = type == 1 ? OpenPakBaas.OutboxRequests
                : type == 2 ? OpenPakBaas.InboxRequests : [];

            int start = Math.Max(offset, 0);
            for (int i = start; i < box.Count && (count + 1) * RecordRequestSize <= requestList.Length; i++)
            {
                WriteRequestRecord(requestList.Slice(count * RecordRequestSize, RecordRequestSize), userId, box[i], type, v2: true);
                count++;
            }

            return Result.Success;
        }

        [CmifCommand(20300)]
        public Result GetFriendCandidateList(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<FriendCandidateImpl> candidateList,
            Uid userId,
            int arg3)
        {
            count = 0;
            return Result.Success;
        }

        [CmifCommand(20301)]
        public Result GetNintendoNetworkIdInfo(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x38)] out NintendoNetworkIdUserInfo networkIdInfo,
            out int arg1,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<NintendoNetworkIdFriendImpl> friendInfo,
            Uid userId,
            int arg4)
        {
            networkIdInfo = default;
            arg1 = 0;
            return Result.Success;
        }

        [CmifCommand(20302)]
        public Result GetSnsAccountLinkage(out SnsAccountLinkage accountLinkage, Uid userId)
        {
            accountLinkage = default;
            return Result.Success;
        }

        [CmifCommand(20303)]
        public Result GetSnsAccountProfile(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x380)] out SnsAccountProfile accountProfile,
            Uid userId,
            NetworkServiceAccountId friendId,
            int arg3)
        {
            accountProfile = default;
            return Result.Success;
        }

        [CmifCommand(20304)]
        public Result GetSnsAccountFriendList(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<SnsAccountFriendImpl> friendList,
            Uid userId,
            int arg3)
        {
            count = 0;
            return Result.Success;
        }

        [CmifCommand(20400)]
        public Result GetBlockedUserList(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<BlockedUserImpl> blockedUsers,
            Uid userId,
            int arg3)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            Span<byte> raw = MemoryMarshal.AsBytes(blockedUsers);
            IReadOnlyList<OpenPakBaasBlock> blocks = OpenPakBaas.Blocks;
            int offset = Math.Max(arg3, 0);
            for (int i = offset; i < blocks.Count && count < blockedUsers.Length; i++)
            {
                WriteBlockedUser(raw.Slice(count * RecordBlockedSize, RecordBlockedSize), userId, blocks[i]);
                count++;
            }

            return Result.Success;
        }

        [CmifCommand(20401)]
        public Result SyncBlockedUserList(Uid userId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.SyncBlockList());
            }

            return Result.Success;
        }

        [CmifCommand(20500)]
        public Result GetProfileExtraList(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<ProfileExtraImpl> extraList,
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<NetworkServiceAccountId> friendIds)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            Span<byte> raw = MemoryMarshal.AsBytes(extraList);
            List<ulong> warm = [];
            for (int i = 0; i < friendIds.Length && i < extraList.Length; i++)
            {
                Span<byte> record = raw.Slice(i * RecordProfileExtraSize, RecordProfileExtraSize);
                record.Clear();
                OpenPakBaasUser user = UserOfWithWarm(friendIds[i].Id, warm);
                if (user != null)
                {
                    FillProfileExtra(record, user, v2: false);
                }
            }

            WarmUsers(warm);
            return Result.Success;
        }

        [CmifCommand(20502)]
        public Result GetProfileExtraListV2(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<byte> extraList,
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<NetworkServiceAccountId> accountIds)
        {
            extraList.Clear();
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            int size = accountIds.Length > 0 ? extraList.Length / accountIds.Length : 0;
            if (size < RecordProfileExtraV2Size)
            {
                return Result.Success;
            }

            List<ulong> warm = [];
            for (int i = 0; i < accountIds.Length && (i + 1) * size <= extraList.Length; i++)
            {
                OpenPakBaasUser user = UserOfWithWarm(accountIds[i].Id, warm);
                if (user == null)
                {
                    continue;
                }

                FillProfileExtra(extraList.Slice(i * size, size), user, v2: true);
            }

            WarmUsers(warm);
            return Result.Success;
        }

        [CmifCommand(20501)]
        public Result GetRelationship(out Relationship relationship, Uid userId, NetworkServiceAccountId friendId)
        {
            relationship = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakFriends.Get();
            Span<byte> raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref relationship, 1));
            raw[0] = (byte)(OpenPakBaas.FindFriend(friendId.Id) != null ? 1 : 0);
            raw[2] = (byte)(OpenPakBaas.Blocks.Any(block => block.Id == friendId.Id) ? 1 : 0);
            raw[3] = (byte)(OpenPakBaas.OutboxRequests.Any(request => request.OtherId == friendId.Id) ? 1 : 0);
            return Result.Success;
        }

        [CmifCommand(20600)]
        public Result GetUserPresenceView([Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0xE0)] out UserPresenceViewImpl userPresenceView, Uid userId)
        {
            userPresenceView = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                Span<byte> view = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref userPresenceView, 1));
                FillOwnPresenceView(view, userId);
            }

            return Result.Success;
        }

        [CmifCommand(20601)]
        public Result GetUserPresenceViewV2([Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, UserPresenceViewV2Impl.Size)] out UserPresenceViewV2Impl userPresenceView, Uid userId)
        {
            userPresenceView = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                Span<byte> view = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref userPresenceView, 1));
                FillOwnPresenceView(view, userId);
            }

            return Result.Success;
        }

        private static void FillOwnPresenceView(Span<byte> view, Uid userId)
        {
            view.Clear();
            OpenPakPresenceState presence = OpenPakPresenceState.Instance;
            (ulong applicationId, ulong presenceGroupId) = presence.Application;
            OpenPakDeclaredPresence declared = presence.For(PresenceKey(userId), applicationId);
            BitConverter.TryWriteBytes(view.Slice(0x00, 8), applicationId);
            BitConverter.TryWriteBytes(view.Slice(0x08, 8), presenceGroupId);
            BitConverter.TryWriteBytes(view.Slice(0x10, 8), declared.UpdatedAt);
            uint state = applicationId == 0 ? 0u : declared.SessionOpen ? 2u : 1u;
            BitConverter.TryWriteBytes(view.Slice(0x18, 4), state);
            if (applicationId != 0)
            {
                WriteAppFieldBlob(view.Slice(0x20, 0xC0), declared.AppField);
            }
        }

        [CmifCommand(20700)]
        public Result GetPlayHistoryList(out int count, [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<PlayHistoryImpl> playHistoryList, Uid userId, int arg3)
        {
            count = 0;
            return Result.Success;
        }

        [CmifCommand(20701)]
        public Result GetPlayHistoryStatistics(out PlayHistoryStatistics statistics, Uid userId)
        {
            statistics = default;
            return Result.Success;
        }

        [CmifCommand(20800)]
        public Result LoadUserSetting([Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x800)] out UserSettingImpl userSetting, Uid userId)
        {
            return LoadUserSettingCore(out userSetting, userId, v2: false);
        }

        [CmifCommand(20802)]
        public Result LoadUserSettingV2([Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x800)] out UserSettingImpl userSetting, Uid userId)
        {
            return LoadUserSettingCore(out userSetting, userId, v2: true);
        }

        private Result LoadUserSettingCore(out UserSettingImpl userSetting, Uid userId, bool v2)
        {
            userSetting = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            Span<byte> setting = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref userSetting, 1));
            if (!AvailableFor(userId))
            {
                WriteUserSetting(setting, userId, 0, string.Empty, string.Empty, "0000-0000-0000", 2, 5, true, 99999999999, null, v2, valid: false);
                return Result.Success;
            }

            OpenPakActivity.Set("Profile");
            OpenPakBaasUserSetting own = OpenPakBaas.OwnUserSetting;
            if (own == null)
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.SyncUserSetting());
                string code = OpenPakAccount.FriendCode ?? string.Empty;
                if (code.StartsWith("SW-", StringComparison.OrdinalIgnoreCase))
                {
                    code = code[3..];
                }

                WriteUserSetting(setting, userId, OpenPakAccount.Pid, OpenPakAccount.Username ?? string.Empty,
                    OpenPakFriends.PictureUrl(OpenPakAccount.Pid), code, 0, 0, true, 0, null, v2, valid: true);
                return Result.Success;
            }

            string friendCode = own.FriendCode ?? string.Empty;
            if (friendCode.StartsWith("SW-", StringComparison.OrdinalIgnoreCase))
            {
                friendCode = friendCode[3..];
            }

            WriteUserSetting(setting, userId, own.Id, own.Nickname, own.ThumbnailUrl, friendCode,
                own.PresencePermission, own.PlayLogPermission, own.FriendRequestReception,
                own.FriendCodeRegenerableAt, own.PlayLog, v2, valid: true);
            return Result.Success;
        }

        [CmifCommand(20801)]
        public Result SyncUserSetting(Uid userId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.SyncUserSetting());
            }

            return Result.Success;
        }

        [CmifCommand(20900)]
        public Result RequestListSummaryOverlayNotification()
        {
            return Result.Success;
        }

        [CmifCommand(21000)]
        public Result GetExternalApplicationCatalog(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x4B8)] out ExternalApplicationCatalog catalog,
            ExternalApplicationCatalogId catalogId,
            LanguageCode language)
        {
            catalog = default;
            return Result.Success;
        }

        [CmifCommand(22000)]
        public Result GetReceivedFriendInvitationList(
            out int count,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<FriendInvitationForViewerImpl> invitationList,
            Uid userId)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            Span<byte> raw = MemoryMarshal.AsBytes(invitationList);
            foreach (OpenPakBaasInvitation invitation in OpenPakBaas.Invitations)
            {
                if (count >= invitationList.Length)
                {
                    break;
                }

                WriteInvitation(raw.Slice(count * RecordInvitationSize, RecordInvitationSize), invitation);
                count++;
            }

            return Result.Success;
        }

        [CmifCommand(22001)]
        public Result GetReceivedFriendInvitationDetailedInfo(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias, 0x1400)] out FriendInvitationGroupImpl invicationGroup,
            Uid userId,
            FriendInvitationGroupId groupId)
        {
            invicationGroup = default;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakBaasInvitationGroup group = OpenPakBaas.CachedInvitationGroup(groupId.Id);
            if (group == null)
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.SyncInvitations());
                return FriendResult.InvalidArgument;
            }

            WriteInvitationGroup(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref invicationGroup, 1)), group);
            return Result.Success;
        }

        [CmifCommand(22010)]
        public Result GetReceivedFriendInvitationCountCache(out int count, Uid userId)
        {
            count = 0;
            if (!HasPermission(FriendsServicePermissionLevel.ViewerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                count = OpenPakBaas.Invitations.Count(invitation => !invitation.Read);
            }

            return Result.Success;
        }

        [CmifCommand(30100)]
        public Result DropFriendNewlyFlags(Uid userId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                foreach (OpenPakBaasFriend friend in GetFriends())
                {
                    if (friend.IsNewly)
                    {
                        DropNewly(friend.Id);
                    }
                }
            }

            return Result.Success;
        }

        private static void DropNewly(ulong friendId)
        {
            OpenPakBaas.UpdateFriend(friendId, friend => friend.IsNewly = false);
            OpenPakBaas.RunInBackground(() => OpenPakBaas.PatchFriend(friendId, "add", "/extras/self/isConfirmed", true));
        }

        [CmifCommand(30101)]
        public Result DeleteFriend(Uid userId, NetworkServiceAccountId friendId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.DeleteFriend(friendId.Id));
            }

            return Result.Success;
        }

        [CmifCommand(30110)]
        public Result DropFriendNewlyFlag(Uid userId, NetworkServiceAccountId friendId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                DropNewly(friendId.Id);
            }

            return Result.Success;
        }

        [CmifCommand(30120)]
        public Result ChangeFriendFavoriteFlag(Uid userId, NetworkServiceAccountId friendId, bool favoriteFlag)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.UpdateFriend(friendId.Id, friend => friend.IsFavorite = favoriteFlag);
                OpenPakBaas.RunInBackground(() => OpenPakBaas.PatchFriend(friendId.Id, "replace", "/isFavorite", favoriteFlag));
            }

            return Result.Success;
        }

        [CmifCommand(30121)]
        public Result ChangeFriendOnlineNotificationFlag(Uid userId, NetworkServiceAccountId friendId, bool onlineNotificationFlag)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.UpdateFriend(friendId.Id, friend => friend.IsOnlineNotification = onlineNotificationFlag);
                OpenPakBaas.RunInBackground(() => OpenPakBaas.PatchFriend(friendId.Id, "add", "/extras/self/isOnlineNotification", onlineNotificationFlag));
            }

            return Result.Success;
        }

        [CmifCommand(30200)]
        public Result SendFriendRequest(Uid userId, NetworkServiceAccountId friendId, int arg2)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaasSendRequest send = new()
                {
                    TargetId = friendId.Id,
                    Channel = RequestChannel(arg2),
                };

                OpenPakBaas.RunInBackground(() => OpenPakBaas.SendFriendRequest(send));
            }

            return Result.Success;
        }

        [CmifCommand(30201)]
        public Result SendFriendRequestWithApplicationInfo(
            Uid userId,
            NetworkServiceAccountId friendId,
            int arg2,
            ApplicationInfo applicationInfo,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg4,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg5)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaasSendRequest send = new()
                {
                    TargetId = friendId.Id,
                    Channel = RequestChannel(arg2),
                    ApplicationId = applicationInfo.ApplicationId.Id,
                    PresenceGroupId = applicationInfo.PresenceGroupId,
                    TargetName = ScreenNameName(arg4),
                    TargetLanguage = ScreenNameLanguage(arg4),
                    OwnName = ScreenNameName(arg5),
                    OwnLanguage = ScreenNameLanguage(arg5),
                };

                OpenPakBaas.RunInBackground(() => OpenPakBaas.SendFriendRequest(send));
            }

            return Result.Success;
        }

        private Result AnswerFriendRequest(Uid userId, RequestId requestId, string state)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.AnswerFriendRequest(requestId.Id, state));
            }

            return Result.Success;
        }

        [CmifCommand(30202)]
        public Result CancelFriendRequest(Uid userId, RequestId requestId)
        {
            return AnswerFriendRequest(userId, requestId, "CANCELED");
        }

        [CmifCommand(30203)]
        public Result AcceptFriendRequest(Uid userId, RequestId requestId)
        {
            return AnswerFriendRequest(userId, requestId, "AUTHORIZED");
        }

        [CmifCommand(30204)]
        public Result RejectFriendRequest(Uid userId, RequestId requestId)
        {
            return AnswerFriendRequest(userId, requestId, "REJECTED");
        }

        [CmifCommand(30205)]
        public Result ReadFriendRequest(Uid userId, RequestId requestId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.ReadFriendRequest(requestId.Id));
            }

            return Result.Success;
        }

        [CmifCommand(30210)]
        public Result GetFacedFriendRequestRegistrationKey(out FacedFriendRequestRegistrationKey registrationKey, Uid userId)
        {
            registrationKey = default;
            return Result.Success;
        }

        [CmifCommand(30211)]
        public Result AddFacedFriendRequest(
            Uid userId,
            FacedFriendRequestRegistrationKey registrationKey,
            Nickname nickname,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.MapAlias)] ReadOnlySpan<byte> arg3)
        {
            return Result.Success;
        }

        [CmifCommand(30212)]
        public Result CancelFacedFriendRequest(Uid userId, NetworkServiceAccountId friendId)
        {
            return Result.Success;
        }

        [CmifCommand(30213)]
        public Result GetFacedFriendRequestProfileImage(
            out int size,
            Uid userId,
            NetworkServiceAccountId friendId,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<byte> profileImage)
        {
            size = 0;
            return Result.Success;
        }

        [CmifCommand(30214)]
        public Result GetFacedFriendRequestProfileImageFromPath(
            out int size,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<byte> path,
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias)] Span<byte> profileImage)
        {
            size = 0;
            return Result.Success;
        }

        [CmifCommand(30215)]
        public Result SendFriendRequestWithExternalApplicationCatalogId(
            Uid userId,
            NetworkServiceAccountId friendId,
            int arg2,
            ExternalApplicationCatalogId catalogId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg4,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg5)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaasSendRequest send = new()
                {
                    TargetId = friendId.Id,
                    Channel = RequestChannel(arg2),
                    CatalogId = $"{catalogId.High:x16}{catalogId.Low:x16}",
                    TargetName = ScreenNameName(arg4),
                    TargetLanguage = ScreenNameLanguage(arg4),
                    OwnName = ScreenNameName(arg5),
                    OwnLanguage = ScreenNameLanguage(arg5),
                };

                OpenPakBaas.RunInBackground(() => OpenPakBaas.SendFriendRequest(send));
            }

            return Result.Success;
        }

        [CmifCommand(30216)]
        public Result ResendFacedFriendRequest(Uid userId, NetworkServiceAccountId friendId)
        {
            return Result.Success;
        }

        [CmifCommand(30217)]
        public Result SendFriendRequestWithNintendoNetworkIdInfo(
            Uid userId,
            NetworkServiceAccountId friendId,
            int arg2,
            MiiName arg3,
            MiiImageUrlParam arg4,
            MiiName arg5,
            MiiImageUrlParam arg6)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                MiiName ownName = arg3;
                MiiImageUrlParam ownImage = arg4;
                OpenPakBaasSendRequest send = new()
                {
                    TargetId = friendId.Id,
                    Channel = RequestChannel(arg2),
                    MiiName = ReadCString(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref ownName, 1))),
                    MiiImageUrlParam = ReadCString(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref ownImage, 1))),
                };

                OpenPakBaas.RunInBackground(() => OpenPakBaas.SendFriendRequest(send));
            }

            return Result.Success;
        }

        [CmifCommand(30300)]
        public Result GetSnsAccountLinkPageUrl([Buffer(HipcBufferFlags.Out | HipcBufferFlags.MapAlias, 0x1000)] out WebPageUrl url, Uid userId, int arg2)
        {
            url = default;
            return Result.Success;
        }

        [CmifCommand(30301)]
        public Result UnlinkSnsAccount(Uid userId, int arg1)
        {
            return Result.Success;
        }

        [CmifCommand(30400)]
        public Result BlockUser(Uid userId, NetworkServiceAccountId friendId, int arg2)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            if (arg2 != 1 && arg2 != 2)
            {
                return FriendResult.InvalidArgument;
            }

            OpenPakBaas.RunInBackground(() => OpenPakBaas.BlockUser(friendId.Id, arg2));
            return Result.Success;
        }

        [CmifCommand(30401)]
        public Result BlockUserWithApplicationInfo(
            Uid userId,
            NetworkServiceAccountId friendId,
            int arg2,
            ApplicationInfo applicationInfo,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer, 0x48)] in InAppScreenName arg4)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            OpenPakRoute route = new()
            {
                ApplicationId = applicationInfo.ApplicationId.Id,
                PresenceGroupId = applicationInfo.PresenceGroupId,
                Name = ScreenNameName(arg4),
                Language = ScreenNameLanguage(arg4),
            };

            OpenPakBaas.RunInBackground(() => OpenPakBaas.BlockUser(friendId.Id, 3, route));
            return Result.Success;
        }

        [CmifCommand(30402)]
        public Result UnblockUser(Uid userId, NetworkServiceAccountId friendId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.UnblockUser(friendId.Id));
            }

            return Result.Success;
        }

        [CmifCommand(30500)]
        public Result GetProfileExtraFromFriendCode(
            [Buffer(HipcBufferFlags.Out | HipcBufferFlags.Pointer, 0x400)] out ProfileExtraImpl profileExtra,
            Uid userId,
            FriendCode friendCode)
        {
            profileExtra = default;
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            byte[] raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref friendCode, 1)).ToArray();
            string code = ReadCString(raw);
            if (string.IsNullOrEmpty(code))
            {
                return FriendResult.InvalidArgument;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            (int error, OpenPakBaasUser user) = OpenPakBaas.UserByFriendCode(code);
            if (error != OpenPakBaas.Ok || user == null)
            {
                return error == OpenPakBaas.Ok ? UserNotFound : FromBaas(error);
            }

            FillProfileExtra(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref profileExtra, 1)), user, v2: false);
            return Result.Success;
        }

        [CmifCommand(30700)]
        public Result DeletePlayHistory(Uid userId)
        {
            return Result.Success;
        }

        [CmifCommand(30810)]
        public Result ChangePresencePermission(Uid userId, int permission)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            string value = permission switch
            {
                0 => "SELF",
                1 => "FAVORITE_FRIENDS",
                2 => "FRIENDS",
                _ => null,
            };

            if (value == null)
            {
                return FriendResult.InvalidArgument;
            }

            if (AvailableFor(userId))
            {
                string body = OpenPakBaas.UserPatchBody("/permissions/presence", value);
                OpenPakBaas.RunInBackground(() => OpenPakBaas.PatchUser(body));
            }

            return Result.Success;
        }

        [CmifCommand(30811)]
        public Result ChangeFriendRequestReception(Uid userId, bool reception)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                string body = OpenPakBaas.UserPatchBody("/permissions/friendRequestReception", reception);
                OpenPakBaas.RunInBackground(() => OpenPakBaas.PatchUser(body));
            }

            return Result.Success;
        }

        [CmifCommand(30812)]
        public Result ChangePlayLogPermission(Uid userId, int permission)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (permission != 1 && permission != 2 && permission != 3 && permission != 5)
            {
                return FriendResult.InvalidArgument;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaasUserSetting setting = OpenPakBaas.OwnUserSetting;
                string playLog = setting != null && !string.IsNullOrEmpty(setting.PlayLogText) ? setting.PlayLogText : "[]";
                string body = OpenPakBaas.PlayLogPermissionBody(permission, playLog);
                OpenPakBaas.RunInBackground(() => OpenPakBaas.PatchUser(body));
            }

            return Result.Success;
        }

        [CmifCommand(30820)]
        public Result IssueFriendCode(Uid userId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.IssueFriendCode());
            }

            return Result.Success;
        }

        [CmifCommand(30830)]
        public Result ClearPlayLog(Uid userId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaasUserSetting setting = OpenPakBaas.OwnUserSetting;
                string body = OpenPakBaas.PlayLogPermissionBody(setting?.PlayLogPermission ?? 0, "[]");
                OpenPakBaas.RunInBackground(() => OpenPakBaas.PatchUser(body));
            }

            return Result.Success;
        }

        [CmifCommand(30900)]
        public Result SendFriendInvitation(
            Uid userId,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<NetworkServiceAccountId> friendIds,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.MapAlias, 0xC00)] in FriendInvitationGameModeDescription description,
            ApplicationInfo applicationInfo,
            [Buffer(HipcBufferFlags.In | HipcBufferFlags.MapAlias)] ReadOnlySpan<byte> arg4,
            bool arg5)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (friendIds.Length == 0 || friendIds.Length > 16 || arg4.Length > 0x400)
            {
                return FriendResult.InvalidArgument;
            }

            if (!AvailableFor(userId))
            {
                return Result.Success;
            }

            List<string> receivers = friendIds.ToArray().Select(id => id.Id.ToString("x16")).ToList();
            List<(string Language, string Text)> messages = [];
            FriendInvitationGameModeDescription desc = description;
            ReadOnlySpan<byte> descBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref desc, 1));
            for (int i = 0; i < 16; i++)
            {
                string text = ReadCString(descBytes.Slice(i * 0xC0, 0xC0));
                if (!string.IsNullOrEmpty(text))
                {
                    messages.Add((OpenPakBaas.MessageLanguages[i], text));
                }
            }

            byte[] data = arg4.ToArray();
            ulong appId = applicationInfo.ApplicationId.Id;
            ulong groupId = applicationInfo.PresenceGroupId;
            OpenPakBaas.RunInBackground(() => OpenPakBaas.SendInvitation(receivers, appId, 0, groupId, data, messages, arg5));
            return Result.Success;
        }

        [CmifCommand(30910)]
        public Result ReadFriendInvitation(Uid userId, [Buffer(HipcBufferFlags.In | HipcBufferFlags.Pointer)] ReadOnlySpan<FriendInvitationId> invitationIds)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                List<ulong> ids = invitationIds.ToArray().Select(id => id.Id).ToList();
                OpenPakBaas.RunInBackground(() => OpenPakBaas.ReadInvitations(ids));
            }

            return Result.Success;
        }

        [CmifCommand(30911)]
        public Result ReadAllFriendInvitations(Uid userId)
        {
            if (!HasPermission(FriendsServicePermissionLevel.ManagerMask))
            {
                return PermissionDenied;
            }

            if (AvailableFor(userId))
            {
                OpenPakBaas.RunInBackground(() => OpenPakBaas.ReadInvitations([]));
            }

            return Result.Success;
        }

        [CmifCommand(40100)]
        public Result DeleteFriendListCache(Uid userId)
        {
            return HasPermission(FriendsServicePermissionLevel.SystemMask) ? Result.Success : PermissionDenied;
        }

        [CmifCommand(40400)]
        public Result DeleteBlockedUserListCache(Uid userId)
        {
            return HasPermission(FriendsServicePermissionLevel.SystemMask) ? Result.Success : PermissionDenied;
        }

        [CmifCommand(49900)]
        public Result DeleteNetworkServiceAccountCache(Uid userId)
        {
            return HasPermission(FriendsServicePermissionLevel.SystemMask) ? Result.Success : PermissionDenied;
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_isAsyncSession)
                {
                    Os.SignalSystemEvent(ref _completionEvent);
                }

                Os.DestroySystemEvent(ref _completionEvent);
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
