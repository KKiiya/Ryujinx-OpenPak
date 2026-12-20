using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Ryujinx.OpenPak.Olsc
{
    public sealed class BackupSetting
    {
        public bool Enabled { get; set; }
        public string Desc { get; set; } = string.Empty;
        public ulong Touched { get; set; }
    }

    public sealed class LastTransferError
    {
        public byte TaskType { get; set; }
        public long Time { get; set; }
        public uint Result { get; set; }
    }

    public sealed class DaemonSettings
    {
        public const bool DefaultAutoUpload = true;
        public const bool DefaultAutoDownload = false;

        private sealed class UserEntry
        {
            public bool? AutoUpload;
            public bool? AutoDownload;
            public Dictionary<ulong, bool> AutoTransfer = [];
            public Dictionary<ulong, SeriesInfo> Series = [];
            public Dictionary<ulong, LastTransferError> Errors = [];
            public Dictionary<ulong, BackupSetting> Backups = [];
        }

        private readonly object _lock = new();
        private readonly string _file;
        private readonly Dictionary<string, UserEntry> _users = [];

        public DaemonSettings(string file)
        {
            _file = file;
            Load();
        }

        private static bool TryHexApp(string text, out ulong value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text) || text.Length > 16 || !text.All(char.IsAsciiHexDigit))
            {
                return false;
            }

            return ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private static string FormatApp(ulong app)
        {
            return app.ToString("x16", CultureInfo.InvariantCulture);
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_file))
                {
                    return;
                }

                string text = File.ReadAllText(_file);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                using JsonDocument document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("users", out JsonElement users) ||
                    users.ValueKind != JsonValueKind.Object)
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc, "olsc settings unreadable, starting from defaults");
                    return;
                }

                foreach (JsonProperty userProperty in users.EnumerateObject())
                {
                    if (userProperty.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    UserEntry user = new();
                    JsonElement userElement = userProperty.Value;
                    if (userElement.TryGetProperty("backups", out JsonElement backups) &&
                        backups.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty appProperty in backups.EnumerateObject())
                        {
                            if (user.Backups.Count >= 16)
                            {
                                break;
                            }

                            if (appProperty.Value.ValueKind != JsonValueKind.Object ||
                                !TryHexApp(appProperty.Name, out ulong app))
                            {
                                continue;
                            }

                            JsonElement entry = appProperty.Value;
                            string desc = entry.TryGetProperty("desc", out JsonElement descElement) &&
                                descElement.ValueKind == JsonValueKind.String
                                    ? descElement.GetString() ?? string.Empty
                                    : string.Empty;
                            if (desc.Length >= 0x400)
                            {
                                continue;
                            }

                            bool enabled = entry.TryGetProperty("enabled", out JsonElement enabledElement) &&
                                enabledElement.ValueKind == JsonValueKind.True;
                            ulong touched = entry.TryGetProperty("touched", out JsonElement touchedElement) &&
                                touchedElement.ValueKind == JsonValueKind.Number &&
                                touchedElement.TryGetUInt64(out ulong touchedValue)
                                    ? touchedValue
                                    : 0;
                            user.Backups[app] = new BackupSetting
                            {
                                Enabled = enabled,
                                Desc = desc,
                                Touched = touched,
                            };
                        }
                    }

                    if (userElement.TryGetProperty("auto_upload", out JsonElement autoUpload) &&
                        (autoUpload.ValueKind == JsonValueKind.True || autoUpload.ValueKind == JsonValueKind.False))
                    {
                        user.AutoUpload = autoUpload.GetBoolean();
                    }

                    if (userElement.TryGetProperty("auto_download", out JsonElement autoDownload) &&
                        (autoDownload.ValueKind == JsonValueKind.True || autoDownload.ValueKind == JsonValueKind.False))
                    {
                        user.AutoDownload = autoDownload.GetBoolean();
                    }

                    if (userElement.TryGetProperty("errors", out JsonElement errors) &&
                        errors.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty appProperty in errors.EnumerateObject())
                        {
                            if (appProperty.Value.ValueKind != JsonValueKind.Object ||
                                !TryHexApp(appProperty.Name, out ulong app))
                            {
                                continue;
                            }

                            JsonElement entry = appProperty.Value;
                            byte taskType = entry.TryGetProperty("task_type", out JsonElement taskTypeElement) &&
                                taskTypeElement.ValueKind == JsonValueKind.Number &&
                                taskTypeElement.TryGetByte(out byte taskTypeValue)
                                    ? taskTypeValue
                                    : (byte)0;
                            long time = entry.TryGetProperty("time", out JsonElement timeElement) &&
                                timeElement.ValueKind == JsonValueKind.Number &&
                                timeElement.TryGetInt64(out long timeValue)
                                    ? timeValue
                                    : 0;
                            uint result = entry.TryGetProperty("result", out JsonElement resultElement) &&
                                resultElement.ValueKind == JsonValueKind.Number &&
                                resultElement.TryGetUInt32(out uint resultValue)
                                    ? resultValue
                                    : 0;
                            user.Errors[app] = new LastTransferError
                            {
                                TaskType = taskType,
                                Time = time,
                                Result = result,
                            };
                        }
                    }

                    if (userElement.TryGetProperty("series", out JsonElement series) &&
                        series.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty appProperty in series.EnumerateObject())
                        {
                            if (appProperty.Value.ValueKind != JsonValueKind.Array ||
                                appProperty.Value.GetArrayLength() != 2 ||
                                !TryHexApp(appProperty.Name, out ulong app))
                            {
                                continue;
                            }

                            JsonElement pair = appProperty.Value;
                            if (pair[0].ValueKind == JsonValueKind.Number &&
                                pair[1].ValueKind == JsonValueKind.Number &&
                                pair[0].TryGetUInt64(out ulong seriesId) &&
                                pair[1].TryGetUInt64(out ulong commitId))
                            {
                                user.Series[app] = new SeriesInfo { SeriesId = seriesId, CommitId = commitId };
                            }
                        }
                    }

                    if (userElement.TryGetProperty("auto_transfer", out JsonElement autoTransfer) &&
                        autoTransfer.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty appProperty in autoTransfer.EnumerateObject())
                        {
                            if ((appProperty.Value.ValueKind == JsonValueKind.True ||
                                 appProperty.Value.ValueKind == JsonValueKind.False) &&
                                TryHexApp(appProperty.Name, out ulong app))
                            {
                                user.AutoTransfer[app] = appProperty.Value.GetBoolean();
                            }
                        }
                    }

                    _users[userProperty.Name] = user;
                }

                Logger.Debug?.Print(LogClass.ServiceOlsc, $"olsc settings: {_users.Count} user(s) loaded");
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "olsc settings unreadable, starting from defaults");
            }
        }

        private void Save()
        {
            try
            {
                string parent = Path.GetDirectoryName(_file);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                using MemoryStream stream = new();
                using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WriteStartObject("users");
                    foreach (KeyValuePair<string, UserEntry> userPair in _users)
                    {
                        writer.WriteStartObject(userPair.Key);
                        UserEntry user = userPair.Value;

                        writer.WriteStartObject("auto_transfer");
                        foreach (KeyValuePair<ulong, bool> entry in user.AutoTransfer)
                        {
                            writer.WriteBoolean(FormatApp(entry.Key), entry.Value);
                        }

                        writer.WriteEndObject();

                        writer.WriteStartObject("series");
                        foreach (KeyValuePair<ulong, SeriesInfo> entry in user.Series)
                        {
                            writer.WriteStartArray(FormatApp(entry.Key));
                            writer.WriteNumberValue(entry.Value.SeriesId);
                            writer.WriteNumberValue(entry.Value.CommitId);
                            writer.WriteEndArray();
                        }

                        writer.WriteEndObject();

                        writer.WriteStartObject("errors");
                        foreach (KeyValuePair<ulong, LastTransferError> entry in user.Errors)
                        {
                            writer.WriteStartObject(FormatApp(entry.Key));
                            writer.WriteNumber("task_type", entry.Value.TaskType);
                            writer.WriteNumber("time", entry.Value.Time);
                            writer.WriteNumber("result", entry.Value.Result);
                            writer.WriteEndObject();
                        }

                        writer.WriteEndObject();

                        writer.WriteStartObject("backups");
                        foreach (KeyValuePair<ulong, BackupSetting> entry in user.Backups)
                        {
                            writer.WriteStartObject(FormatApp(entry.Key));
                            writer.WriteBoolean("enabled", entry.Value.Enabled);
                            writer.WriteString("desc", entry.Value.Desc ?? string.Empty);
                            writer.WriteNumber("touched", entry.Value.Touched);
                            writer.WriteEndObject();
                        }

                        writer.WriteEndObject();

                        if (user.AutoUpload.HasValue)
                        {
                            writer.WriteBoolean("auto_upload", user.AutoUpload.Value);
                        }

                        if (user.AutoDownload.HasValue)
                        {
                            writer.WriteBoolean("auto_download", user.AutoDownload.Value);
                        }

                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                string temporary = _file + ".tmp";
                File.WriteAllBytes(temporary, stream.ToArray());
                File.Move(temporary, _file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "olsc settings could not be written");
            }
        }

        public bool GlobalAutoUpload(string uid)
        {
            lock (_lock)
            {
                return _users.TryGetValue(uid, out UserEntry user)
                    ? user.AutoUpload ?? DefaultAutoUpload
                    : DefaultAutoUpload;
            }
        }

        public void SetGlobalAutoUpload(string uid, bool enabled)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user))
                {
                    user = new UserEntry();
                    _users[uid] = user;
                }

                user.AutoUpload = enabled;
                Save();
            }
        }

        public bool GlobalAutoDownload(string uid)
        {
            lock (_lock)
            {
                return _users.TryGetValue(uid, out UserEntry user)
                    ? user.AutoDownload ?? DefaultAutoDownload
                    : DefaultAutoDownload;
            }
        }

        public void SetGlobalAutoDownload(string uid, bool enabled)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user))
                {
                    user = new UserEntry();
                    _users[uid] = user;
                }

                user.AutoDownload = enabled;
                Save();
            }
        }

        public bool ApplicationAutoTransfer(string uid, ulong applicationId)
        {
            lock (_lock)
            {
                if (_users.TryGetValue(uid, out UserEntry user) &&
                    user.AutoTransfer.TryGetValue(applicationId, out bool value))
                {
                    return value;
                }
            }

            return GlobalAutoUpload(uid) || GlobalAutoDownload(uid);
        }

        public void SetApplicationAutoTransfer(string uid, ulong applicationId, bool enabled)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user))
                {
                    user = new UserEntry();
                    _users[uid] = user;
                }

                user.AutoTransfer[applicationId] = enabled;
                Save();
            }
        }

        public BackupSetting Backup(string uid, ulong app)
        {
            lock (_lock)
            {
                if (_users.TryGetValue(uid, out UserEntry user) &&
                    user.Backups.TryGetValue(app, out BackupSetting setting))
                {
                    return new BackupSetting
                    {
                        Enabled = setting.Enabled,
                        Desc = setting.Desc,
                        Touched = setting.Touched,
                    };
                }

                return null;
            }
        }

        public void SetBackup(string uid, ulong app, bool enabled)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user))
                {
                    user = new UserEntry();
                    _users[uid] = user;
                }

                ulong touched = user.Backups.Count == 0 ? 0 : user.Backups.Values.Max(b => b.Touched);
                if (!user.Backups.ContainsKey(app) && user.Backups.Count >= 16)
                {
                    KeyValuePair<ulong, BackupSetting> oldest = user.Backups
                        .OrderBy(pair => pair.Value.Touched)
                        .First();
                    user.Backups.Remove(oldest.Key);
                }

                if (!user.Backups.TryGetValue(app, out BackupSetting entry))
                {
                    entry = new BackupSetting();
                    user.Backups[app] = entry;
                }

                entry.Enabled = enabled;
                entry.Touched = touched + 1;
                Save();
            }
        }

        public bool SetBackupCustomData(string uid, ulong app, string desc)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user) ||
                    !user.Backups.TryGetValue(app, out BackupSetting entry) ||
                    desc.Length >= 0x400)
                {
                    return false;
                }

                entry.Desc = desc;
                Save();
                return true;
            }
        }

        public void RemoveBackup(string uid, ulong app)
        {
            lock (_lock)
            {
                if (_users.TryGetValue(uid, out UserEntry user) && user.Backups.Remove(app))
                {
                    Save();
                }
            }
        }

        public List<ulong> EnabledBackups(string uid)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user))
                {
                    return [];
                }

                return user.Backups
                    .Where(pair => pair.Value.Enabled)
                    .OrderBy(pair => pair.Key)
                    .Select(pair => pair.Key)
                    .ToList();
            }
        }

        public SeriesInfo? Series(string uid, ulong applicationId)
        {
            lock (_lock)
            {
                if (_users.TryGetValue(uid, out UserEntry user) &&
                    user.Series.TryGetValue(applicationId, out SeriesInfo info))
                {
                    return info;
                }

                return null;
            }
        }

        public void SetSeries(string uid, ulong applicationId, SeriesInfo info)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user))
                {
                    user = new UserEntry();
                    _users[uid] = user;
                }

                user.Series[applicationId] = info;
                Save();
            }
        }

        public LastTransferError LastErrorOf(string uid, ulong applicationId)
        {
            lock (_lock)
            {
                if (_users.TryGetValue(uid, out UserEntry user) &&
                    user.Errors.TryGetValue(applicationId, out LastTransferError error))
                {
                    return new LastTransferError
                    {
                        TaskType = error.TaskType,
                        Time = error.Time,
                        Result = error.Result,
                    };
                }

                return null;
            }
        }

        public void SetLastError(string uid, ulong applicationId, LastTransferError error)
        {
            lock (_lock)
            {
                if (!_users.TryGetValue(uid, out UserEntry user))
                {
                    user = new UserEntry();
                    _users[uid] = user;
                }

                user.Errors[applicationId] = new LastTransferError
                {
                    TaskType = error.TaskType,
                    Time = error.Time,
                    Result = error.Result,
                };
                Save();
            }
        }

        public void RemoveLastError(string uid, ulong applicationId)
        {
            lock (_lock)
            {
                if (_users.TryGetValue(uid, out UserEntry user) && user.Errors.Remove(applicationId))
                {
                    Save();
                }
            }
        }
    }

    public sealed class ArchiveCache
    {
        public static ArchiveCache Instance { get; } = new();

        private sealed class Entry
        {
            public List<ArchiveInfo> Archives = [];
            public long FetchedAt;
            public bool Fetched;
            public bool InFlight;
        }

        private static long Now()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        private readonly object _lock = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        public string Store { get; private set; } = string.Empty;
        public Func<string, byte, List<ArchiveInfo>> Fetcher { get; set; }
        public Action<string, byte> Updated { get; set; }

        public static string EntryKey(string uid, byte datatype)
        {
            return datatype == 0 ? uid : uid + "#" + datatype.ToString(CultureInfo.InvariantCulture);
        }

        public void SetStore(string file)
        {
            lock (_lock)
            {
                if (string.Equals(file ?? string.Empty, Store, StringComparison.Ordinal))
                {
                    return;
                }

                _entries.Clear();
                Store = file ?? string.Empty;
                LoadLocked();
            }
        }

        private void LoadLocked()
        {
            if (string.IsNullOrEmpty(Store) || !File.Exists(Store))
            {
                return;
            }

            try
            {
                string text = File.ReadAllText(Store);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                using JsonDocument document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("users", out JsonElement users) ||
                    users.ValueKind != JsonValueKind.Object)
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc, "save data cloud: the stored archive lists are unreadable");
                    return;
                }

                foreach (JsonProperty userProperty in users.EnumerateObject())
                {
                    if (userProperty.Value.ValueKind != JsonValueKind.Object ||
                        !userProperty.Value.TryGetProperty("archives", out JsonElement archives) ||
                        archives.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    List<ArchiveInfo> list = OlscModels.DeserializeArchives(archives.GetRawText());
                    if (list == null)
                    {
                        continue;
                    }

                    _entries[userProperty.Name] = new Entry
                    {
                        Archives = list,
                        Fetched = true,
                        FetchedAt = 0,
                    };
                }

                Logger.Debug?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: stored archive lists for {_entries.Count} user(s)");
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save data cloud: the stored archive lists are unreadable");
            }
        }

        private void SaveLocked()
        {
            if (string.IsNullOrEmpty(Store))
            {
                return;
            }

            try
            {
                string parent = Path.GetDirectoryName(Store);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                using MemoryStream stream = new();
                using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WriteStartObject("users");
                    foreach (KeyValuePair<string, Entry> pair in _entries)
                    {
                        if (!pair.Value.Fetched)
                        {
                            continue;
                        }

                        writer.WriteStartObject(pair.Key);
                        writer.WritePropertyName("archives");
                        writer.WriteRawValue(OlscModels.SerializeArchives(pair.Value.Archives), skipInputValidation: true);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                string temporary = Store + ".tmp";
                File.WriteAllBytes(temporary, stream.ToArray());
                File.Move(temporary, Store, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save data cloud: the archive lists could not be stored");
            }
        }

        public void Refresh(string uid, int maxAgeSeconds = 30, byte datatype = 0)
        {
            if (string.IsNullOrEmpty(uid))
            {
                return;
            }

            string key = EntryKey(uid, datatype);
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out Entry entry))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }

                if (entry.InFlight || (entry.Fetched && Now() - entry.FetchedAt < maxAgeSeconds))
                {
                    return;
                }

                entry.InFlight = true;
            }

            Func<string, byte, List<ArchiveInfo>> fetcher = Fetcher;
            _ = Task.Run(() =>
            {
                List<ArchiveInfo> archives = null;
                try
                {
                    archives = fetcher?.Invoke(uid, datatype);
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc,
                        $"save data cloud: archive list fetch failed ({ex.Message})");
                }

                bool updated = false;
                lock (_lock)
                {
                    if (!_entries.TryGetValue(key, out Entry entry))
                    {
                        return;
                    }

                    entry.InFlight = false;
                    if (archives != null)
                    {
                        entry.Archives = archives;
                        entry.Fetched = true;
                        entry.FetchedAt = Now();
                        SaveLocked();
                        updated = true;
                    }
                }

                if (updated)
                {
                    Updated?.Invoke(uid, datatype);
                }
            });
        }

        public bool RefreshNow(string uid, byte datatype = 0)
        {
            if (string.IsNullOrEmpty(uid))
            {
                return false;
            }

            List<ArchiveInfo> archives = Fetcher?.Invoke(uid, datatype);
            if (archives == null)
            {
                return false;
            }

            Put(uid, archives, datatype);
            return true;
        }

        public List<ArchiveInfo> Get(string uid, byte datatype = 0)
        {
            string key = EntryKey(uid, datatype);
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out Entry entry) || !entry.Fetched)
                {
                    return null;
                }

                return [.. entry.Archives];
            }
        }

        public void Put(string uid, List<ArchiveInfo> archives, byte datatype = 0)
        {
            string key = EntryKey(uid, datatype);
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out Entry entry))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }

                entry.Archives = archives ?? [];
                entry.Fetched = true;
                entry.FetchedAt = Now();
                SaveLocked();
            }

            Updated?.Invoke(uid, datatype);
        }

        public void Clear()
        {
            lock (_lock)
            {
                _entries.Clear();
                Store = string.Empty;
            }
        }
    }
}
