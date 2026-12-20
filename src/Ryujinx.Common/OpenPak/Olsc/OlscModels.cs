using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ryujinx.OpenPak.Olsc
{
    public sealed class ArchiveInfo
    {
        public ulong Id { get; set; }
        public ulong NsaId { get; set; }
        public ulong ApplicationId { get; set; }
        public ulong DataSize { get; set; }
        public byte Status { get; set; }
        public byte Datatype { get; set; }
        public uint NumOfPartitions { get; set; }
        public uint LaunchRequiredVersion { get; set; }
        public ulong PreviousId { get; set; }
        public ulong SeriesId { get; set; }
        public ulong CommitId { get; set; }
        public ulong SavedAt { get; set; }
        public ulong FinishedAt { get; set; }
        public byte PlatformKeyGeneration { get; set; }
        public byte AcdIndex { get; set; }
        public string Desc { get; set; } = string.Empty;
    }

    public sealed class BackupPermission
    {
        public ulong Id { get; init; }
        public ulong ArchiveId { get; init; }
        public ulong NsaId { get; init; }
        public ulong ApplicationId { get; init; }
        public ulong CreatedAt { get; init; }
    }

    public struct SeriesInfo
    {
        public ulong SeriesId { get; set; }
        public ulong CommitId { get; set; }
    }

    public sealed class LocalSave
    {
        public ulong ApplicationId { get; set; }
        public long DataSize { get; set; }
        public long SavedAt { get; set; }
        public ulong CommitId { get; set; }
        public byte AcdIndex { get; set; }
        public uint LaunchRequiredVersion { get; set; }
        public byte Datatype { get; set; }
        public string Desc { get; set; } = string.Empty;
    }

    public enum TransferError
    {
        None = 0,
        PartitionCountDiffers = 301,
        LocalSaveNotFound = 2000,
        PolicyForbidden = 2001,
        LocalSaveChanged = 2021,
        ArchiveGone = 2100,
        ChunkWithoutComponent = 2101,
        AlreadyUploading = 2102,
        SeriesBaseMissing = 2123,
        ComponentAlreadyFixed = 2312,
        ArchiveMissingAfterFinish = 2400,
        Cancelled = 2801,
        ApplicationTooOld = 2802,
        BackupListOverflow = 3200,
        ArchiveIncomplete = 3201,
        AadMismatch = 3202,
        MetaWithoutUrl = 3221,
        MetaWrongSize = 3222,
        PermissionIncomplete = 3320,
        Server = 4000,
        Http = 9000,
        Fs = 9100,
    }

    public sealed class TransferOutcome
    {
        public TransferError Error { get; init; }
        public ulong ArchiveId { get; init; }
        public string Detail { get; init; } = string.Empty;
        public ulong SeriesId { get; init; }
        public ulong CommitId { get; init; }
    }

    public sealed class BackupList
    {
        public TransferError Error { get; init; }
        public List<ArchiveInfo> Archives { get; init; } = [];
    }

    public sealed class TransferProgress
    {
        private readonly object _lock = new();
        private long _total;
        private long _done;
        private bool _cancelled;

        public long Total
        {
            get { lock (_lock) { return _total; } }
        }

        public long Done
        {
            get { lock (_lock) { return _done; } }
        }

        public bool IsCancelled
        {
            get { lock (_lock) { return _cancelled; } }
        }

        public void SetTotal(long total)
        {
            lock (_lock) { _total = total; }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _total = 0;
                _done = 0;
            }
        }

        public void AddDone(long bytes)
        {
            lock (_lock) { _done += bytes; }
        }

        public void Cancel()
        {
            lock (_lock) { _cancelled = true; }
        }

        public void ClearCancel()
        {
            lock (_lock) { _cancelled = false; }
        }

        public void CopyFrom(TransferProgress other)
        {
            lock (_lock)
            {
                _total = other.Total;
                _done = other.Done;
                _cancelled = other.IsCancelled;
            }
        }

        public (ulong Total, ulong Done) Snapshot()
        {
            lock (_lock)
            {
                return ((ulong)Math.Max(0, _total), (ulong)Math.Max(0, _done));
            }
        }
    }

    public static class OlscModels
    {
        public const int BackupInfoSize = 0x410;
        public const int DataInfoSize = 0x38;
        public const byte StatusFixed = 0;
        public const byte StatusUploading = 2;
        public const int CustomDataSize = 0x400;

        public static bool IsDeviceBackupTitle(ulong applicationId)
        {
            return applicationId == 0x01006f8002326000UL || applicationId == 0x0100e6c01163c000UL;
        }

        public static bool TryNumber(JsonElement item, string key, out ulong value)
        {
            value = 0;
            if (!item.TryGetProperty(key, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
            {
                return false;
            }

            if (element.ValueKind == JsonValueKind.Number)
            {
                if (element.TryGetUInt64(out value))
                {
                    return true;
                }

                if (element.TryGetInt64(out long signed) && signed >= 0)
                {
                    value = (ulong)signed;
                    return true;
                }

                return false;
            }

            if (element.ValueKind == JsonValueKind.String)
            {
                string text = element.GetString();
                if (string.IsNullOrEmpty(text) || text.Length > 20 || !text.All(char.IsAsciiDigit))
                {
                    return false;
                }

                return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
            }

            return false;
        }

        public static bool TryHex(JsonElement item, string key, out ulong value)
        {
            value = 0;
            if (!item.TryGetProperty(key, out JsonElement element) || element.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            string text = element.GetString();
            if (string.IsNullOrEmpty(text) || text.Length > 16 || !text.All(char.IsAsciiHexDigit))
            {
                return false;
            }

            return ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private static bool IsDigest(string text)
        {
            if (text == null || text.Length != 43)
            {
                return false;
            }

            foreach (char c in text)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
                {
                    return false;
                }
            }

            return true;
        }

        public static string Base64Url(ReadOnlySpan<byte> data)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
            StringBuilder builder = new((data.Length * 4 + 2) / 3);
            int i = 0;
            for (; i + 2 < data.Length; i += 3)
            {
                uint v = (uint)(data[i] << 16 | data[i + 1] << 8 | data[i + 2]);
                builder.Append(alphabet[(int)(v >> 18 & 63)]);
                builder.Append(alphabet[(int)(v >> 12 & 63)]);
                builder.Append(alphabet[(int)(v >> 6 & 63)]);
                builder.Append(alphabet[(int)(v & 63)]);
            }

            if (data.Length - i == 1)
            {
                uint v = (uint)(data[i] << 16);
                builder.Append(alphabet[(int)(v >> 18 & 63)]);
                builder.Append(alphabet[(int)(v >> 12 & 63)]);
            }
            else if (data.Length - i == 2)
            {
                uint v = (uint)(data[i] << 16 | data[i + 1] << 8);
                builder.Append(alphabet[(int)(v >> 18 & 63)]);
                builder.Append(alphabet[(int)(v >> 12 & 63)]);
                builder.Append(alphabet[(int)(v >> 6 & 63)]);
            }

            return builder.ToString();
        }

        public static byte[] FromBase64Url(string text)
        {
            if (text == null)
            {
                return null;
            }

            static int Value(char c)
            {
                if (c >= 'A' && c <= 'Z') return c - 'A';
                if (c >= 'a' && c <= 'z') return c - 'a' + 26;
                if (c >= '0' && c <= '9') return c - '0' + 52;
                if (c == '-' || c == '+') return 62;
                if (c == '_' || c == '/') return 63;
                return -1;
            }

            int end = text.Length;
            while (end > 0 && text[end - 1] == '=')
            {
                end--;
            }

            List<byte> output = new(end * 3 / 4 + 1);
            uint buffer = 0;
            int bits = 0;
            for (int i = 0; i < end; i++)
            {
                int v = Value(text[i]);
                if (v < 0)
                {
                    return null;
                }

                buffer = (buffer << 6) | (uint)v;
                bits += 6;
                if (bits >= 8)
                {
                    bits -= 8;
                    output.Add((byte)(buffer >> bits & 0xff));
                }
            }

            return output.ToArray();
        }

        public static byte[] Md5(ReadOnlySpan<byte> data)
        {
            return MD5.HashData(data);
        }

        private static ArchiveInfo ParseArchive(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string[] required =
            [
                "id", "nsa_id", "application_id", "device_id", "datatype", "data_size", "status",
                "device_serial", "num_of_partitions", "launch_required_version", "series_id",
                "encoded_digest", "saved_at_as_unixtime",
            ];
            string[] nullable = ["desc", "previous_save_data_archive_id", "finished_at_as_unixtime"];

            foreach (string key in required)
            {
                if (!item.TryGetProperty(key, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
                {
                    return null;
                }
            }

            foreach (string key in nullable)
            {
                if (!item.TryGetProperty(key, out _))
                {
                    return null;
                }
            }

            if (!TryNumber(item, "id", out ulong id) || !TryHex(item, "application_id", out ulong applicationId))
            {
                return null;
            }

            if (!item.TryGetProperty("status", out JsonElement statusElement) ||
                statusElement.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("encoded_digest", out JsonElement digestElement) ||
                digestElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string status = statusElement.GetString();
            string digestText = digestElement.GetString();
            if (!IsDigest(digestText))
            {
                return null;
            }

            byte statusCode;
            if (status == "fixed")
            {
                statusCode = StatusFixed;
            }
            else if (status == "uploading")
            {
                statusCode = StatusUploading;
            }
            else
            {
                return null;
            }

            ArchiveInfo archive = new()
            {
                Id = id,
                ApplicationId = applicationId,
                Status = statusCode,
            };

            archive.NsaId = TryHex(item, "nsa_id", out ulong nsaId) ? nsaId : 0;
            archive.DataSize = TryNumber(item, "data_size", out ulong dataSize) ? dataSize : 0;
            archive.Datatype = TryNumber(item, "datatype", out ulong datatype) ? (byte)datatype : (byte)0;
            archive.NumOfPartitions = TryNumber(item, "num_of_partitions", out ulong partitions) ? (uint)partitions : 0;
            archive.LaunchRequiredVersion = TryNumber(item, "launch_required_version", out ulong launchVersion) ? (uint)launchVersion : 0;
            archive.PreviousId = TryNumber(item, "previous_save_data_archive_id", out ulong previousId) ? previousId : 0;
            archive.SeriesId = TryNumber(item, "series_id", out ulong seriesId) ? seriesId : 0;
            archive.SavedAt = TryNumber(item, "saved_at_as_unixtime", out ulong savedAt) ? savedAt : 0;
            archive.FinishedAt = TryNumber(item, "finished_at_as_unixtime", out ulong finishedAt) ? finishedAt : 0;
            archive.PlatformKeyGeneration = TryNumber(item, "platform_key_generation", out ulong keyGeneration) ? (byte)keyGeneration : (byte)0;
            archive.AcdIndex = TryNumber(item, "acd_index", out ulong acdIndex) ? (byte)acdIndex : (byte)0;

            byte[] digest = FromBase64Url(digestText);
            if (digest != null && digest.Length >= 8)
            {
                archive.CommitId = BinaryPrimitives.ReadUInt64LittleEndian(digest.AsSpan(0, 8));
            }

            if (item.TryGetProperty("desc", out JsonElement desc) && desc.ValueKind == JsonValueKind.String)
            {
                archive.Desc = desc.GetString() ?? string.Empty;
            }

            return archive;
        }

        public static List<ArchiveInfo> ParseArchiveList(string body)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("save_data_archives", out JsonElement list) ||
                    list.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                List<ArchiveInfo> archives = [];
                foreach (JsonElement item in list.EnumerateArray())
                {
                    ArchiveInfo archive = ParseArchive(item);
                    if (archive == null)
                    {
                        return null;
                    }

                    archives.Add(archive);
                }

                return archives;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static List<ArchiveInfo> ParseArchiveRecordForDeviceBackup(string body)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("save_data_archive", out JsonElement archive) ||
                    archive.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                string wrapped = "{\"save_data_archives\":[" + archive.GetRawText() + "]}";
                return ParseArchiveList(wrapped);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static byte[] PackBackupInfo(ArchiveInfo archive)
        {
            byte[] output = new byte[BackupInfoSize];
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0, 8), archive.Id);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(8, 8), archive.FinishedAt);
            byte[] desc = Encoding.UTF8.GetBytes(archive.Desc ?? string.Empty);
            int length = Math.Min(desc.Length, 0x3ff);
            if (length > 0)
            {
                desc.AsSpan(0, length).CopyTo(output.AsSpan(0x10));
            }

            return output;
        }

        public static byte[] PackDataInfo(ArchiveInfo archive)
        {
            byte[] output = new byte[DataInfoSize];
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0x00, 8), archive.Id);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0x08, 8), archive.ApplicationId);
            output[0x10] = archive.Status;
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0x18, 8), archive.DataSize);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0x20, 8), archive.SavedAt);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0x28, 8), archive.FinishedAt);
            output[0x30] = archive.AcdIndex;
            return output;
        }

        public static List<BackupPermission> ParseBackupPermissions(string body)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("permissions", out JsonElement list) ||
                    list.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                List<BackupPermission> output = [];
                foreach (JsonElement item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        return null;
                    }

                    if (!TryNumber(item, "id", out ulong id) ||
                        !TryNumber(item, "save_data_archive_id", out ulong archive) ||
                        !TryHex(item, "nsa_id", out ulong nsa) ||
                        !TryHex(item, "application_id", out ulong app) ||
                        !TryNumber(item, "created_at_as_unixtime", out ulong created) ||
                        id == 0 || archive == 0 || nsa == 0 || app == 0)
                    {
                        return null;
                    }

                    output.Add(new BackupPermission
                    {
                        Id = id,
                        ArchiveId = archive,
                        NsaId = nsa,
                        ApplicationId = app,
                        CreatedAt = created,
                    });
                }

                return output;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static List<ArchiveInfo> DownloadableBackups(
            List<ArchiveInfo> archives,
            List<BackupPermission> permissions,
            ulong applicationId,
            ulong nsaId)
        {
            List<ArchiveInfo> output = [];
            foreach (ArchiveInfo archive in archives)
            {
                if (archive.Datatype != 3 || archive.Status != StatusFixed ||
                    archive.ApplicationId != applicationId || archive.NsaId != nsaId)
                {
                    continue;
                }

                bool granted = permissions.Any(p =>
                    p.ArchiveId == archive.Id && p.ApplicationId == applicationId && p.NsaId == nsaId);
                if (granted)
                {
                    output.Add(archive);
                }
            }

            return output;
        }

        public static ArchiveInfo LatestFor(List<ArchiveInfo> archives, ulong applicationId)
        {
            ArchiveInfo latest = null;
            foreach (ArchiveInfo archive in archives)
            {
                if (archive.ApplicationId != applicationId || archive.Status != StatusFixed)
                {
                    continue;
                }

                if (latest == null || archive.SavedAt > latest.SavedAt ||
                    (archive.SavedAt == latest.SavedAt && archive.Id > latest.Id))
                {
                    latest = archive;
                }
            }

            return latest;
        }

        public static List<ArchiveInfo> LatestPerApplication(List<ArchiveInfo> archives)
        {
            Dictionary<ulong, ArchiveInfo> latest = [];
            foreach (ArchiveInfo archive in archives)
            {
                if (latest.ContainsKey(archive.ApplicationId))
                {
                    continue;
                }

                ArchiveInfo found = LatestFor(archives, archive.ApplicationId);
                if (found != null)
                {
                    latest[archive.ApplicationId] = found;
                }
            }

            return latest.Values
                .OrderByDescending(a => a.SavedAt)
                .ToList();
        }

        public static bool ShouldRestoreOnLaunch(SeriesInfo? synced, ulong? localCommit, ArchiveInfo cloud)
        {
            if (cloud == null)
            {
                return false;
            }

            byte newness = Newness(synced, localCommit, cloud);
            return newness == 1 || (newness == 3 && !synced.HasValue);
        }

        public static byte Newness(SeriesInfo? synced, ulong? localCommit, ArchiveInfo cloud)
        {
            if (cloud == null)
            {
                return localCommit.HasValue ? (byte)2 : (byte)3;
            }

            if (!localCommit.HasValue)
            {
                return 1;
            }

            SeriesInfo series = synced ?? default;
            if (cloud.SeriesId == series.SeriesId && cloud.CommitId == series.CommitId)
            {
                return localCommit.Value == series.CommitId ? (byte)0 : (byte)2;
            }

            return localCommit.Value == series.CommitId && cloud.SeriesId == series.SeriesId ? (byte)1 : (byte)3;
        }

        public static string SerializeArchives(List<ArchiveInfo> archives)
        {
            using System.IO.MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                writer.WriteStartArray();
                foreach (ArchiveInfo a in archives)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("id", a.Id);
                    writer.WriteNumber("nsa_id", a.NsaId);
                    writer.WriteNumber("application_id", a.ApplicationId);
                    writer.WriteNumber("data_size", a.DataSize);
                    writer.WriteNumber("status", a.Status);
                    writer.WriteNumber("datatype", a.Datatype);
                    writer.WriteNumber("num_of_partitions", a.NumOfPartitions);
                    writer.WriteNumber("launch_required_version", a.LaunchRequiredVersion);
                    writer.WriteNumber("previous_id", a.PreviousId);
                    writer.WriteNumber("series_id", a.SeriesId);
                    writer.WriteNumber("commit_id", a.CommitId);
                    writer.WriteNumber("saved_at", a.SavedAt);
                    writer.WriteNumber("finished_at", a.FinishedAt);
                    writer.WriteNumber("platform_key_generation", a.PlatformKeyGeneration);
                    writer.WriteNumber("acd_index", a.AcdIndex);
                    writer.WriteString("desc", a.Desc ?? string.Empty);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        public static List<ArchiveInfo> DeserializeArchives(string text)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                List<ArchiveInfo> archives = [];
                foreach (JsonElement item in root.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        return null;
                    }

                    static ulong ReadU64(JsonElement element, string key)
                    {
                        if (element.TryGetProperty(key, out JsonElement value) &&
                            value.ValueKind == JsonValueKind.Number &&
                            value.TryGetUInt64(out ulong result))
                        {
                            return result;
                        }

                        return 0;
                    }

                    ArchiveInfo a = new()
                    {
                        Id = ReadU64(item, "id"),
                        NsaId = ReadU64(item, "nsa_id"),
                        ApplicationId = ReadU64(item, "application_id"),
                        DataSize = ReadU64(item, "data_size"),
                        Status = (byte)ReadU64(item, "status"),
                        Datatype = (byte)ReadU64(item, "datatype"),
                        NumOfPartitions = (uint)ReadU64(item, "num_of_partitions"),
                        LaunchRequiredVersion = (uint)ReadU64(item, "launch_required_version"),
                        PreviousId = ReadU64(item, "previous_id"),
                        SeriesId = ReadU64(item, "series_id"),
                        CommitId = ReadU64(item, "commit_id"),
                        SavedAt = ReadU64(item, "saved_at"),
                        FinishedAt = ReadU64(item, "finished_at"),
                        PlatformKeyGeneration = (byte)ReadU64(item, "platform_key_generation"),
                        AcdIndex = (byte)ReadU64(item, "acd_index"),
                    };

                    if (item.TryGetProperty("desc", out JsonElement desc) && desc.ValueKind == JsonValueKind.String)
                    {
                        a.Desc = desc.GetString() ?? string.Empty;
                    }

                    if (a.Id == 0 || a.ApplicationId == 0 || (a.Status != StatusFixed && a.Status != StatusUploading))
                    {
                        continue;
                    }

                    archives.Add(a);
                }

                return archives;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
