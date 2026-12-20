using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Ryujinx.OpenPak
{
    public sealed class OpenPakDeclaredPresence
    {
        public ulong TitleId { get; set; }
        public bool SessionOpen { get; set; }
        public string AppField { get; set; } = "{}";
        public long UpdatedAt { get; set; }
    }

    public sealed class OpenPakPresencePublication
    {
        public string State { get; set; } = "INACTIVE";
        public ulong ApplicationId { get; set; }
        public ulong PresenceGroupId { get; set; }
        public string AppField { get; set; } = "{}";
    }

    /// <summary>What the running game declared through friend:u and what is published for it.</summary>
    public sealed class OpenPakPresenceState
    {
        private readonly object _mutex = new();
        private readonly Dictionary<string, OpenPakDeclaredPresence> _states = new(StringComparer.OrdinalIgnoreCase);
        private ulong _applicationId;
        private ulong _presenceGroupId;
        private Action _changed;

        public static OpenPakPresenceState Instance { get; } = new();

        public void SetRunningApplication(ulong applicationId, ulong presenceGroupId)
        {
            lock (_mutex)
            {
                _applicationId = applicationId;
                _presenceGroupId = presenceGroupId;
            }
        }

        public (ulong ApplicationId, ulong PresenceGroupId) Application
        {
            get
            {
                lock (_mutex)
                {
                    return (_applicationId, _presenceGroupId != 0 ? _presenceGroupId : _applicationId);
                }
            }
        }

        public ulong OwnPresenceGroupId => Application.PresenceGroupId;

        public OpenPakDeclaredPresence For(string profileId, ulong titleId)
        {
            lock (_mutex)
            {
                return ForLocked(profileId, titleId);
            }
        }

        public OpenPakDeclaredPresence For(string profileId)
        {
            lock (_mutex)
            {
                return ForLocked(profileId, _applicationId);
            }
        }

        private OpenPakDeclaredPresence ForLocked(string profileId, ulong titleId)
        {
            string key = profileId ?? string.Empty;
            if (_states.TryGetValue(key, out OpenPakDeclaredPresence found) && found.TitleId == titleId)
            {
                return new OpenPakDeclaredPresence
                {
                    TitleId = found.TitleId,
                    SessionOpen = found.SessionOpen,
                    AppField = found.AppField,
                    UpdatedAt = found.UpdatedAt,
                };
            }

            return new OpenPakDeclaredPresence { TitleId = titleId };
        }

        public bool Update(string profileId, ulong titleId, byte declaration, string appField)
        {
            bool changed;
            lock (_mutex)
            {
                string key = profileId ?? string.Empty;
                OpenPakDeclaredPresence previous = ForLocked(key, titleId);
                OpenPakDeclaredPresence next = new()
                {
                    TitleId = titleId,
                    SessionOpen = declaration == 1 ? true : declaration == 2 ? false : previous.SessionOpen,
                    AppField = appField != null ? appField : previous.AppField,
                    UpdatedAt = previous.UpdatedAt,
                };

                changed = next.SessionOpen != previous.SessionOpen ||
                          next.AppField != previous.AppField ||
                          next.TitleId != previous.TitleId;
                if (changed)
                {
                    next.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }

                _states[key] = next;
            }

            if (changed)
            {
                Action callback;
                lock (_mutex)
                {
                    callback = _changed;
                }

                callback?.Invoke();
            }

            return changed;
        }

        public bool DeclareOpenOnlinePlaySession(string profileId)
        {
            return Update(profileId, Application.ApplicationId, 1, null);
        }

        public bool DeclareCloseOnlinePlaySession(string profileId)
        {
            return Update(profileId, Application.ApplicationId, 2, null);
        }

        public bool UpdateUserPresence(string profileId, byte declaration, byte[] appKeyValueStorage)
        {
            return Update(profileId, Application.ApplicationId, declaration, BlobToAppField(appKeyValueStorage));
        }

        public OpenPakPresencePublication Current(string profileId)
        {
            (ulong appId, ulong groupId) = Application;
            if (appId == 0)
            {
                return new OpenPakPresencePublication();
            }

            OpenPakDeclaredPresence declared = For(profileId, appId);
            return new OpenPakPresencePublication
            {
                State = declared.SessionOpen ? "PLAYING" : "ONLINE",
                ApplicationId = appId,
                PresenceGroupId = groupId,
                AppField = declared.AppField,
            };
        }

        public void SetChangedCallback(Action callback)
        {
            lock (_mutex)
            {
                _changed = callback;
            }
        }

        public void Clear()
        {
            lock (_mutex)
            {
                _states.Clear();
            }
        }

        public static string PresencePatch(OpenPakPresencePublication publication)
        {
            string escapedField = JsonSerializer.Serialize(publication.AppField ?? "{}");
            return "[{\"op\":\"replace\",\"path\":\"/presence/state\",\"value\":\"" + publication.State + "\"}," +
                   "{\"op\":\"add\",\"path\":\"/presence/extras/friends/appField\",\"value\":" + escapedField + "}," +
                   "{\"op\":\"add\",\"path\":\"/presence/extras/friends/appInfo:appId\",\"value\":\"" + publication.ApplicationId.ToString("x16") + "\"}," +
                   "{\"op\":\"add\",\"path\":\"/presence/extras/friends/appInfo:acdIndex\",\"value\":0}," +
                   "{\"op\":\"add\",\"path\":\"/presence/extras/friends/appInfo:presenceGroupId\",\"value\":\"" + publication.PresenceGroupId.ToString("x16") + "\"}]";
        }

        public static string BlobToAppField(byte[] blob)
        {
            if (blob == null || blob.Length == 0)
            {
                return "{}";
            }

            Dictionary<string, string> pairs = new(StringComparer.Ordinal);
            int pos = 0;
            while (pos < blob.Length)
            {
                int keyEnd = Array.IndexOf(blob, (byte)0, pos);
                if (keyEnd < 0 || keyEnd == pos)
                {
                    break;
                }

                string key = Encoding.UTF8.GetString(blob, pos, keyEnd - pos);
                pos = keyEnd + 1;
                if (pos >= blob.Length)
                {
                    break;
                }

                int valueEnd = Array.IndexOf(blob, (byte)0, pos);
                int end = valueEnd < 0 ? blob.Length : valueEnd;
                string value = Encoding.UTF8.GetString(blob, pos, end - pos);
                pos = end + 1;
                pairs[key] = value;
            }

            return pairs.Count == 0 ? "{}" : JsonSerializer.Serialize(pairs);
        }

        public static byte[] AppFieldToBlob(string appField)
        {
            if (string.IsNullOrWhiteSpace(appField) || appField == "{}")
            {
                return Array.Empty<byte>();
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(appField);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return Array.Empty<byte>();
                }

                List<byte> output = [];
                foreach (JsonProperty item in doc.RootElement.EnumerateObject())
                {
                    string value = item.Value.ValueKind == JsonValueKind.String
                        ? item.Value.GetString() ?? string.Empty
                        : item.Value.GetRawText();
                    output.AddRange(Encoding.UTF8.GetBytes(item.Name));
                    output.Add(0);
                    output.AddRange(Encoding.UTF8.GetBytes(value));
                    output.Add(0);
                }

                return output.ToArray();
            }
            catch
            {
                return Array.Empty<byte>();
            }
        }
    }
}
