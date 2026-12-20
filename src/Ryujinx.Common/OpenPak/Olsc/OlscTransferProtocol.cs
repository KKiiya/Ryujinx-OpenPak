using Ryujinx.Common.Logging;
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
    public sealed class OlscHttpResponse
    {
        public int Status { get; init; }
        public byte[] BodyBytes { get; init; } = [];
        public string Body { get; init; } = string.Empty;
    }

    public interface IOlscRest
    {
        OlscHttpResponse Request(
            string method,
            string host,
            string path,
            string body,
            IEnumerable<KeyValuePair<string, string>> headers = null);

        ulong NetworkServiceAccountId { get; }
        string DeviceToken();
        OlscHttpResponse Blob(string method, string url, byte[] body);
    }

    public interface IOlscExporter
    {
        bool SetDivisionCount(int count);
        List<ushort> ChunkIds();
        byte[] Chunk(ushort id);
        void SetAad(byte[] aad);
        byte[] ImportAad();
        byte[] KeySeed();
        byte[] InitialDataMac();
        bool Finalize();
    }

    public interface IOlscImporter
    {
        byte[] ImportAad();
        List<ushort> ChunkIds();
        bool Push(ushort id, byte[] bytes);
        bool Finalize();
    }

    public interface IOlscFs
    {
        byte[] Challenge();
        bool SetKeySeedPackage(byte[] package);
        IOlscExporter OpenFullExporter();
        IOlscExporter OpenDiffExporter(byte[] meta);
        IOlscImporter OpenImporter(byte[] meta);
    }

    public static class OlscTransferProtocol
    {
        public const string Api = "/api/console/v3";
        public const string StorageHost = "storage.hac.lp1.scsi.srv.nintendo.net";
        public const string PolicyHost = "policy.hac.lp1.scsi.srv.nintendo.net";

        private sealed class Component
        {
            public ulong Id;
            public uint Index;
            public string Status = string.Empty;
            public long Size;
            public string PutUrl = string.Empty;
            public string GetUrl = string.Empty;
        }

        private sealed class Archive
        {
            public ulong Id;
            public string Status = string.Empty;
            public int NumOfPartitions;
            public ulong SeriesId;
            public ulong CommitId;
            public List<Component> Components = [];
        }

        private static TransferOutcome Fail(TransferError error, string detail, ulong archiveId = 0)
        {
            Logger.Warning?.Print(LogClass.ServiceOlsc,
                $"save data cloud transfer: {detail} (2179-{(int)error:0000})");
            return new TransferOutcome { Error = error, ArchiveId = archiveId, Detail = detail };
        }

        private static string CodeOf(OlscHttpResponse response)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(response.Body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("code", out JsonElement code) &&
                    code.ValueKind == JsonValueKind.String)
                {
                    return code.GetString() ?? string.Empty;
                }
            }
            catch (JsonException)
            {
            }

            return string.Empty;
        }

        private static TransferError ErrorOf(OlscHttpResponse response, out string detail)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(response.Body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("code", out JsonElement code) &&
                    code.ValueKind == JsonValueKind.String)
                {
                    detail = $"server code {code.GetString()}";
                    return TransferError.Server;
                }
            }
            catch (JsonException)
            {
            }

            if (response.Status >= 200 && response.Status < 300)
            {
                detail = string.Empty;
                return TransferError.None;
            }

            detail = $"HTTP {response.Status}";
            return TransferError.Http;
        }

        private static Component ParseComponent(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("id", out JsonElement idElement) ||
                !item.TryGetProperty("index", out JsonElement indexElement) ||
                idElement.ValueKind != JsonValueKind.Number ||
                indexElement.ValueKind != JsonValueKind.Number ||
                !idElement.TryGetUInt64(out ulong id) ||
                !indexElement.TryGetUInt64(out ulong index) ||
                index > uint.MaxValue)
            {
                return null;
            }

            Component component = new()
            {
                Id = id,
                Index = (uint)index,
            };

            if (item.TryGetProperty("status", out JsonElement status) && status.ValueKind == JsonValueKind.String)
            {
                component.Status = status.GetString() ?? string.Empty;
            }

            if (item.TryGetProperty("archive_size", out JsonElement size) && size.ValueKind == JsonValueKind.Number)
            {
                if (size.TryGetInt64(out long archiveSize))
                {
                    component.Size = archiveSize;
                }
            }

            if (item.TryGetProperty("put_url", out JsonElement putUrl) && putUrl.ValueKind == JsonValueKind.String)
            {
                component.PutUrl = putUrl.GetString() ?? string.Empty;
            }

            if (item.TryGetProperty("get_url", out JsonElement getUrl) && getUrl.ValueKind == JsonValueKind.String)
            {
                component.GetUrl = getUrl.GetString() ?? string.Empty;
            }

            return component;
        }

        private static Component ParseComponentReply(string body)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("component_file", out JsonElement component))
                {
                    return null;
                }

                return ParseComponent(component);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static Archive ParseArchive(string body)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("save_data_archive", out JsonElement archiveElement) ||
                    archiveElement.ValueKind != JsonValueKind.Object ||
                    !archiveElement.TryGetProperty("id", out JsonElement idElement) ||
                    idElement.ValueKind != JsonValueKind.Number ||
                    !idElement.TryGetUInt64(out ulong id))
                {
                    return null;
                }

                Archive archive = new() { Id = id };
                if (archiveElement.TryGetProperty("status", out JsonElement status) &&
                    status.ValueKind == JsonValueKind.String)
                {
                    archive.Status = status.GetString() ?? string.Empty;
                }

                if (archiveElement.TryGetProperty("num_of_partitions", out JsonElement partitions) &&
                    partitions.ValueKind == JsonValueKind.Number &&
                    partitions.TryGetInt32(out int partitionCount))
                {
                    archive.NumOfPartitions = partitionCount;
                }

                if (archiveElement.TryGetProperty("series_id", out JsonElement series) &&
                    series.ValueKind == JsonValueKind.Number &&
                    series.TryGetUInt64(out ulong seriesId))
                {
                    archive.SeriesId = seriesId;
                }

                if (archiveElement.TryGetProperty("encoded_digest", out JsonElement digest) &&
                    digest.ValueKind == JsonValueKind.String)
                {
                    byte[] bytes = OlscModels.FromBase64Url(digest.GetString());
                    if (bytes != null && bytes.Length >= 8)
                    {
                        archive.CommitId = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(0, 8));
                    }
                }

                if (archiveElement.TryGetProperty("component_files", out JsonElement components) &&
                    components.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in components.EnumerateArray())
                    {
                        Component component = ParseComponent(item);
                        if (component != null)
                        {
                            archive.Components.Add(component);
                        }
                    }
                }

                return archive;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static IEnumerable<KeyValuePair<string, string>> Sda(ulong archiveId)
        {
            return [new KeyValuePair<string, string>("X-SDA-ID", archiveId.ToString(CultureInfo.InvariantCulture))];
        }

        private static TransferOutcome CheckPolicy(IOlscRest rest, ulong applicationId, uint launchVersion)
        {
            string token = rest.DeviceToken();
            if (string.IsNullOrEmpty(token))
            {
                return Fail(TransferError.Http, "policy: no device token");
            }

            string path = $"/api/console/v2/application_policy/{applicationId:x16}/{launchVersion:00000}?dtoken={token}";
            OlscHttpResponse reply = rest.Request("GET", PolicyHost, path, string.Empty);
            if (ErrorOf(reply, out string detail) != TransferError.None)
            {
                return Fail(TransferError.PolicyForbidden, "policy: " + detail);
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(reply.Body);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("policy_type", out JsonElement policyType) ||
                    policyType.ValueKind != JsonValueKind.String ||
                    policyType.GetString() != "ALL_OK")
                {
                    return Fail(TransferError.PolicyForbidden, "policy is not ALL_OK");
                }
            }
            catch (JsonException)
            {
                return Fail(TransferError.PolicyForbidden, "policy is not ALL_OK");
            }

            return null;
        }

        private static TransferOutcome LoadKeySeedPackage(
            IOlscRest rest,
            IOlscFs fs,
            string archivePath,
            ulong archiveId)
        {
            byte[] challenge = fs.Challenge();
            string body = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["encoded_challenge"] = OlscModels.Base64Url(challenge),
            });
            OlscHttpResponse generated = rest.Request(
                "POST", StorageHost, archivePath + "/generate_key_seed_package", body, Sda(archiveId));
            if (ErrorOf(generated, out string detail) != TransferError.None)
            {
                return Fail(TransferError.Http, "generate_key_seed_package: " + detail, archiveId);
            }

            byte[] package = null;
            try
            {
                using JsonDocument document = JsonDocument.Parse(generated.Body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("encoded_key_seed_package", out JsonElement encoded) &&
                    encoded.ValueKind == JsonValueKind.String)
                {
                    package = OlscModels.FromBase64Url(encoded.GetString());
                }
            }
            catch (JsonException)
            {
            }

            if (package == null || package.Length != 0x200 || !fs.SetKeySeedPackage(package))
            {
                return Fail(TransferError.Fs, "key seed package refused", archiveId);
            }

            return null;
        }

        private static TransferOutcome ReadMeta(IOlscRest rest, Archive archive, out byte[] metaBytes)
        {
            metaBytes = null;
            Component meta = archive.Components.FirstOrDefault(c => c.Index == 0);
            if (meta == null || meta.Size != 0x2000)
            {
                return Fail(TransferError.MetaWrongSize, "meta component not 8 KiB", archive.Id);
            }

            string path = $"{Api}/component_files/{meta.Id}/signed_uri";
            OlscHttpResponse readable = rest.Request(
                "POST", StorageHost, path, "{\"permissions\": [\"read\"]}", Sda(archive.Id));
            Component metaUrl = ParseComponentReply(readable.Body);
            if (metaUrl == null || string.IsNullOrEmpty(metaUrl.GetUrl))
            {
                return Fail(TransferError.MetaWithoutUrl, "meta without get_url", archive.Id);
            }

            OlscHttpResponse bytes = rest.Blob("GET", metaUrl.GetUrl, []);
            byte[] body = bytes.BodyBytes ?? [];
            if (body.Length != 0x2000)
            {
                return Fail(TransferError.MetaWrongSize, "meta not 8 KiB", archive.Id);
            }

            metaBytes = body;
            return null;
        }

        private static string StartUploadBody(LocalSave save, ulong seriesId)
        {
            byte[] digest = new byte[32];
            BinaryPrimitives.WriteUInt64LittleEndian(digest.AsSpan(0, 8), save.CommitId);

            using System.IO.MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("application_id", save.ApplicationId.ToString("x16", CultureInfo.InvariantCulture));
                writer.WriteNumber("datatype", save.Datatype);
                writer.WriteNumber("data_size", save.DataSize);
                writer.WriteNumber("saved_at_as_unixtime", save.SavedAt);
                writer.WriteNumber("launch_required_version", save.LaunchRequiredVersion);
                writer.WriteNumber("series_id", seriesId);
                writer.WriteString("encoded_digest", OlscModels.Base64Url(digest));
                writer.WriteBoolean("has_thumbnail", false);
                if (save.Datatype == 3)
                {
                    writer.WriteString("desc", save.Desc ?? string.Empty);
                }
                else
                {
                    writer.WriteNull("desc");
                }

                writer.WriteBoolean("auto_backup", false);
                writer.WriteNumber("acd_index", save.AcdIndex);
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static string FinishComponentBody(byte[] bytes)
        {
            string digest = OlscModels.Base64Url(OlscModels.Md5(bytes));
            using System.IO.MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("archive_size", bytes.Length);
                writer.WriteString("encoded_archive_digest", digest);
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static string FinishArchiveBody(ArchiveWriterResult result)
        {
            using System.IO.MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                writer.WriteStartObject();
                if (!result.Delta)
                {
                    writer.WriteString("encoded_key_seed", OlscModels.Base64Url(result.KeySeed));
                }

                writer.WriteString("encoded_mac", OlscModels.Base64Url(result.Mac));
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private struct ArchiveWriterResult
        {
            public bool Delta;
            public byte[] KeySeed;
            public byte[] Mac;
        }

        private static string CreateComponentBody(uint index)
        {
            return $"{{\"index\": {index},\"datatype\": \"{(index == 0 ? "meta" : "save")}\"}}";
        }

        private static ulong RandomSeriesId()
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(8);
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            value &= 0x7fffffffffffffffUL;
            return value == 0 ? 1UL : value;
        }

        public static TransferOutcome Upload(
            IOlscRest rest,
            IOlscFs fs,
            LocalSave save,
            ulong seriesId,
            TransferProgress progress)
        {
            if (progress?.IsCancelled == true)
            {
                return Fail(TransferError.Cancelled, "upload cancelled");
            }

            if (save.Datatype == 3)
            {
                if (!OlscModels.IsDeviceBackupTitle(save.ApplicationId))
                {
                    return Fail(TransferError.PolicyForbidden, "device-backup title policy");
                }
            }
            else
            {
                TransferOutcome policyFailure = CheckPolicy(rest, save.ApplicationId, save.LaunchRequiredVersion);
                if (policyFailure != null)
                {
                    return policyFailure;
                }
            }

            string listPath = $"{Api}/save_data_archives?datatype={save.Datatype}&application_id={save.ApplicationId:x16}" +
                (save.Datatype == 3 ? "&device_id=me" : string.Empty);
            OlscHttpResponse list = rest.Request("GET", StorageHost, listPath, string.Empty);
            if (ErrorOf(list, out string detail) != TransferError.None)
            {
                return Fail(TransferError.Http, "archive list: " + detail);
            }

            ulong? baseId = null;
            try
            {
                using JsonDocument document = JsonDocument.Parse(list.Body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("save_data_archives", out JsonElement records) &&
                    records.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement record in records.EnumerateArray())
                    {
                        if (record.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string status = string.Empty;
                        if (record.TryGetProperty("status", out JsonElement statusElement) &&
                            statusElement.ValueKind == JsonValueKind.String)
                        {
                            status = statusElement.GetString() ?? string.Empty;
                        }

                        if (status == "uploading")
                        {
                            return Fail(TransferError.AlreadyUploading, "an archive of the title is uploading");
                        }

                        if (status == "fixed" &&
                            record.TryGetProperty("id", out JsonElement idElement) &&
                            idElement.ValueKind == JsonValueKind.Number &&
                            idElement.TryGetUInt64(out ulong id))
                        {
                            baseId = Math.Max(baseId ?? 0, id);
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            IOlscExporter exporter;
            Archive archive = null;
            Archive baseArchive = null;
            string archivePath;
            List<ushort> ids;

            if (baseId.HasValue)
            {
                string basePath = $"{Api}/save_data_archives/{baseId.Value}";
                OlscHttpResponse got = rest.Request("GET", StorageHost, basePath, string.Empty, Sda(baseId.Value));
                baseArchive = CodeOf(got) == "0001" ? null : ParseArchive(got.Body);
                if (baseArchive == null)
                {
                    return Fail(TransferError.SeriesBaseMissing, "the base archive is gone", baseId.Value);
                }

                TransferOutcome keyFailure = LoadKeySeedPackage(rest, fs, basePath, baseArchive.Id);
                if (keyFailure != null)
                {
                    return keyFailure;
                }

                TransferOutcome metaFailure = ReadMeta(rest, baseArchive, out byte[] meta);
                if (metaFailure != null)
                {
                    return metaFailure;
                }

                exporter = fs.OpenDiffExporter(meta);
                if (exporter == null)
                {
                    return Fail(TransferError.Fs, "the save could not be diff-exported", baseArchive.Id);
                }

                byte[] aad = exporter.ImportAad();
                byte[] expected = OlscTransferArchive.MakeAad(rest.NetworkServiceAccountId, baseArchive.Id);
                byte[] legacy = OlscTransferArchive.MakeAad(save.ApplicationId, baseArchive.Id);
                bool aadOk = aad != null &&
                    (aad.AsSpan(0, 16).SequenceEqual(expected.AsSpan(0, 16)) ||
                     aad.AsSpan(0, 16).SequenceEqual(legacy.AsSpan(0, 16)));
                if (!aadOk)
                {
                    return Fail(TransferError.AadMismatch, "base initial data AAD", baseArchive.Id);
                }

                OlscHttpResponse started = rest.Request(
                    "POST", StorageHost, basePath + "/start_upload", StartUploadBody(save, baseArchive.SeriesId),
                    Sda(baseArchive.Id));
                if (CodeOf(started) == "0010")
                {
                    return Fail(TransferError.AlreadyUploading, "start_upload: already uploading");
                }

                if (ErrorOf(started, out detail) != TransferError.None)
                {
                    return Fail(TransferError.Http, "start_upload: " + detail, baseArchive.Id);
                }

                archive = ParseArchive(started.Body);
                if (archive == null)
                {
                    return Fail(TransferError.ArchiveIncomplete, "start_upload reply has no archive");
                }

                if (archive.NumOfPartitions != baseArchive.NumOfPartitions)
                {
                    return Fail(TransferError.PartitionCountDiffers, "num_of_partitions differs from the base", archive.Id);
                }
            }
            else
            {
                if (seriesId == 0)
                {
                    seriesId = RandomSeriesId();
                }

                OlscHttpResponse started = rest.Request(
                    "POST", StorageHost, $"{Api}/save_data_archives/start_upload",
                    StartUploadBody(save, seriesId), []);
                if (CodeOf(started) == "0010")
                {
                    return Fail(TransferError.AlreadyUploading, "start_upload: already uploading");
                }

                if (ErrorOf(started, out detail) != TransferError.None)
                {
                    return Fail(TransferError.Http, "start_upload: " + detail);
                }

                archive = ParseArchive(started.Body);
                if (archive == null)
                {
                    return Fail(TransferError.ArchiveIncomplete, "start_upload reply has no archive");
                }

                archive.Components.Clear();
                exporter = fs.OpenFullExporter();
                if (exporter == null)
                {
                    return Fail(TransferError.Fs, "the save could not be exported", archive.Id);
                }

                if (!exporter.SetDivisionCount(archive.NumOfPartitions))
                {
                    return Fail(TransferError.Fs, $"SetDivisionCount({archive.NumOfPartitions}) refused", archive.Id);
                }
            }

            exporter.SetAad(OlscTransferArchive.MakeAad(rest.NetworkServiceAccountId, archive.Id));

            ids = exporter.ChunkIds();
            if (progress != null)
            {
                long total = 0;
                progress.Reset();
                foreach (ushort id in ids)
                {
                    byte[] chunk = exporter.Chunk(id);
                    if (chunk != null)
                    {
                        total += chunk.Length;
                    }
                }

                progress.SetTotal(total);
            }

            archivePath = $"{Api}/save_data_archives/{archive.Id}";
            List<KeyValuePair<string, string>> sda = [new("X-SDA-ID", archive.Id.ToString(CultureInfo.InvariantCulture))];
            int counter = 0;

            foreach (ushort id in ids)
            {
                if (progress?.IsCancelled == true)
                {
                    return Fail(TransferError.Cancelled, "upload cancelled", archive.Id);
                }

                List<KeyValuePair<string, string>> extendHeaders = [.. sda];
                extendHeaders.Add(new("X-Ignorable", $"counter={counter++}"));
                OlscHttpResponse extended = rest.Request(
                    "POST", StorageHost, archivePath + "/extend_upload_timeout", string.Empty, extendHeaders);
                if (ErrorOf(extended, out detail) != TransferError.None && CodeOf(extended) != "2000")
                {
                    return Fail(TransferError.Http, "extend_upload_timeout: " + detail, archive.Id);
                }

                Component component = archive.Components.FirstOrDefault(c => c.Index == id);
                if (component == null)
                {
                    OlscHttpResponse created = rest.Request(
                        "POST", StorageHost, archivePath + "/component_files/create",
                        CreateComponentBody(id), sda);
                    if (ErrorOf(created, out detail) != TransferError.None)
                    {
                        return Fail(TransferError.Http, "component create: " + detail, archive.Id);
                    }

                    component = ParseComponentReply(created.Body);
                }

                if (component == null)
                {
                    return Fail(TransferError.ArchiveIncomplete, "component create reply", archive.Id);
                }

                string componentPath = $"{Api}/component_files/{component.Id}";
                if (component.Status == "fixed")
                {
                    return Fail(TransferError.ComponentAlreadyFixed, "component already fixed", archive.Id);
                }

                OlscHttpResponse signedUri = component.Status == "hand_over"
                    ? rest.Request("POST", StorageHost, componentPath + "/update", string.Empty, sda)
                    : rest.Request("POST", StorageHost, componentPath + "/signed_uri",
                        "{\"permissions\": [\"write\"]}", sda);
                if (ErrorOf(signedUri, out detail) != TransferError.None)
                {
                    return Fail(TransferError.Http, "signed_uri: " + detail, archive.Id);
                }

                Component writable = ParseComponentReply(signedUri.Body);
                if (writable == null || !writable.PutUrl.StartsWith("https://", StringComparison.Ordinal))
                {
                    return Fail(TransferError.ArchiveIncomplete, "component without put_url", archive.Id);
                }

                byte[] bytes = exporter.Chunk(id);
                if (bytes == null)
                {
                    return Fail(TransferError.Fs, $"chunk {id:#x} unreadable", archive.Id);
                }

                OlscHttpResponse put = rest.Blob("PUT", writable.PutUrl, bytes);
                if (put.Status < 200 || put.Status >= 300)
                {
                    return Fail(TransferError.Http, $"blob PUT: HTTP {put.Status}", archive.Id);
                }

                OlscHttpResponse finished = rest.Request(
                    "POST", StorageHost, componentPath + "/finish_upload",
                    FinishComponentBody(bytes), sda);
                if (ErrorOf(finished, out detail) != TransferError.None)
                {
                    return Fail(TransferError.Http, "component finish_upload: " + detail, archive.Id);
                }

                progress?.AddDone(bytes.Length);
            }

            byte[] mac = exporter.InitialDataMac();
            if (mac == null)
            {
                return Fail(TransferError.Fs, "no initial-data MAC", archive.Id);
            }

            string finishBody = FinishArchiveBody(new ArchiveWriterResult
            {
                Delta = baseArchive != null,
                KeySeed = exporter.KeySeed(),
                Mac = mac,
            });
            if (progress?.IsCancelled == true)
            {
                return Fail(TransferError.Cancelled, "upload cancelled before finish", archive.Id);
            }

            OlscHttpResponse finishedArchive = rest.Request(
                "POST", StorageHost, archivePath + "/finish_upload", finishBody, sda);
            if (ErrorOf(finishedArchive, out detail) != TransferError.None)
            {
                return Fail(TransferError.Http, "finish_upload: " + detail, archive.Id);
            }

            exporter.Finalize();
            OlscHttpResponse check = rest.Request("GET", StorageHost, archivePath, string.Empty, sda);
            if (CodeOf(check) == "0001" || ParseArchive(check.Body) == null)
            {
                return Fail(TransferError.ArchiveMissingAfterFinish, "archive missing after finish", archive.Id);
            }

            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save data cloud: uploaded {ids.Count} chunk(s){(baseArchive != null ? " (delta)" : string.Empty)}");
            return new TransferOutcome
            {
                Error = TransferError.None,
                ArchiveId = archive.Id,
                SeriesId = baseArchive != null ? baseArchive.SeriesId : seriesId,
                CommitId = save.CommitId,
            };
        }

        public static BackupList ListDeviceBackups(IOlscRest rest, ulong applicationId, long capacity)
        {
            if (!OlscModels.IsDeviceBackupTitle(applicationId))
            {
                return new BackupList { Error = TransferError.PolicyForbidden };
            }

            OlscHttpResponse permissionReply = rest.Request(
                "GET", StorageHost, $"{Api}/permissions", string.Empty);
            TransferError permissionError = ErrorOf(permissionReply, out string detail);
            if (permissionError != TransferError.None)
            {
                Fail(permissionError, "permissions: " + detail);
                return new BackupList { Error = permissionError };
            }

            List<BackupPermission> permissions = OlscModels.ParseBackupPermissions(permissionReply.Body);
            if (permissions == null)
            {
                return new BackupList { Error = TransferError.PermissionIncomplete };
            }

            OlscHttpResponse reply = rest.Request(
                "GET", StorageHost,
                $"{Api}/save_data_archives?datatype=3&application_id={applicationId:x16}", string.Empty);
            TransferError error = ErrorOf(reply, out detail);
            if (error != TransferError.None)
            {
                Fail(error, "device backups: " + detail);
                return new BackupList { Error = error };
            }

            List<ArchiveInfo> archives = OlscModels.ParseArchiveList(reply.Body);
            if (archives == null)
            {
                return new BackupList { Error = TransferError.ArchiveIncomplete };
            }

            List<ArchiveInfo> downloadable =
                OlscModels.DownloadableBackups(archives, permissions, applicationId, rest.NetworkServiceAccountId);
            if (downloadable.Count > capacity)
            {
                return new BackupList { Error = TransferError.BackupListOverflow };
            }

            return new BackupList { Error = TransferError.None, Archives = downloadable };
        }

        public static TransferOutcome Download(
            IOlscRest rest,
            IOlscFs fs,
            ulong applicationId,
            ulong archiveId,
            uint launchVersion,
            TransferProgress progress,
            byte datatype = 0)
        {
            if (progress?.IsCancelled == true)
            {
                return Fail(TransferError.Cancelled, "download cancelled", archiveId);
            }

            if (datatype == 3 && !OlscModels.IsDeviceBackupTitle(applicationId))
            {
                return Fail(TransferError.PolicyForbidden, "device-backup title policy");
            }

            string archivePath = $"{Api}/save_data_archives/{archiveId}";
            List<KeyValuePair<string, string>> sda = [new("X-SDA-ID", archiveId.ToString(CultureInfo.InvariantCulture))];
            OlscHttpResponse got = rest.Request("GET", StorageHost, archivePath, string.Empty, sda);
            if (CodeOf(got) == "0001")
            {
                return Fail(TransferError.ArchiveGone, "archive gone", archiveId);
            }

            if (ErrorOf(got, out string detail) != TransferError.None)
            {
                return Fail(TransferError.Http, "archive: " + detail, archiveId);
            }

            Archive archive = ParseArchive(got.Body);
            if (archive == null)
            {
                return Fail(TransferError.ArchiveIncomplete, "archive reply", archiveId);
            }

            if (datatype == 3)
            {
                List<ArchiveInfo> records = OlscModels.ParseArchiveRecordForDeviceBackup(got.Body);
                if (records == null || records.Count != 1 ||
                    records[0].ApplicationId != applicationId || records[0].Datatype != 3 ||
                    records[0].Status != OlscModels.StatusFixed)
                {
                    return Fail(TransferError.ArchiveIncomplete,
                        "island archive does not match the requested title", archiveId);
                }

                if (launchVersion < records[0].LaunchRequiredVersion)
                {
                    return Fail(TransferError.ApplicationTooOld,
                        "update the game before restoring the island", archiveId);
                }
            }
            else
            {
                TransferOutcome policyFailure = CheckPolicy(rest, applicationId, launchVersion);
                if (policyFailure != null)
                {
                    return policyFailure;
                }
            }

            TransferOutcome keyFailure = LoadKeySeedPackage(rest, fs, archivePath, archiveId);
            if (keyFailure != null)
            {
                return keyFailure;
            }

            TransferOutcome metaFailure = ReadMeta(rest, archive, out byte[] meta);
            if (metaFailure != null)
            {
                return metaFailure;
            }

            if (progress?.IsCancelled == true)
            {
                return Fail(TransferError.Cancelled, "download cancelled before opening import", archiveId);
            }

            IOlscImporter importer = fs.OpenImporter(meta);
            if (importer == null)
            {
                return Fail(TransferError.Fs, "the archive could not be opened for import", archiveId);
            }

            byte[] aad = importer.ImportAad();
            byte[] expected = OlscTransferArchive.MakeAad(rest.NetworkServiceAccountId, archiveId);
            byte[] legacy = OlscTransferArchive.MakeAad(applicationId, archiveId);
            bool aadOk = aad != null &&
                (aad.AsSpan(0, 16).SequenceEqual(expected.AsSpan(0, 16)) ||
                 aad.AsSpan(0, 16).SequenceEqual(legacy.AsSpan(0, 16)));
            if (!aadOk)
            {
                return Fail(TransferError.AadMismatch, "initial data AAD", archiveId);
            }

            List<ushort> ids = importer.ChunkIds();
            OlscHttpResponse started = rest.Request(
                "POST", StorageHost, archivePath + "/start_download", string.Empty, sda);
            if (ErrorOf(started, out detail) != TransferError.None)
            {
                return Fail(TransferError.Http, "start_download: " + detail, archiveId);
            }

            Archive downloading = ParseArchive(started.Body);
            if (downloading == null)
            {
                return Fail(TransferError.ArchiveIncomplete, "start_download reply", archiveId);
            }

            if (progress != null)
            {
                long total = 0;
                foreach (Component component in downloading.Components)
                {
                    total += Math.Max(0, component.Size);
                }

                progress.Reset();
                progress.SetTotal(total);
            }

            foreach (ushort id in ids)
            {
                if (progress?.IsCancelled == true)
                {
                    return Fail(TransferError.Cancelled, "download cancelled", archiveId);
                }

                Component component = downloading.Components.FirstOrDefault(c => c.Index == id);
                if (component == null || string.IsNullOrEmpty(component.GetUrl))
                {
                    return Fail(TransferError.ChunkWithoutComponent, $"chunk {id:#x}", archiveId);
                }

                OlscHttpResponse blob = rest.Blob("GET", component.GetUrl, []);
                if (progress?.IsCancelled == true)
                {
                    return Fail(TransferError.Cancelled, "download cancelled during chunk request", archiveId);
                }

                if (blob.Status < 200 || blob.Status >= 300)
                {
                    return Fail(TransferError.Http, $"blob GET: HTTP {blob.Status}", archiveId);
                }

                byte[] bytes = blob.BodyBytes ?? [];
                if (!importer.Push(id, bytes))
                {
                    return Fail(TransferError.Fs, $"chunk {id:#x} refused", archiveId);
                }

                progress?.AddDone(bytes.Length);
            }

            if (progress?.IsCancelled == true)
            {
                return Fail(TransferError.Cancelled, "download cancelled before finish", archiveId);
            }

            OlscHttpResponse finished = rest.Request(
                "POST", StorageHost, archivePath + "/finish_download", string.Empty, sda);
            if (ErrorOf(finished, out detail) != TransferError.None)
            {
                return Fail(TransferError.Http, "finish_download: " + detail, archiveId);
            }

            if (progress?.IsCancelled == true)
            {
                return Fail(TransferError.Cancelled, "download cancelled before import", archiveId);
            }

            if (!importer.Finalize())
            {
                return Fail(TransferError.Fs, "the save could not be written", archiveId);
            }

            Logger.Info?.Print(LogClass.ServiceOlsc, $"save data cloud: downloaded {ids.Count} chunk(s)");
            return new TransferOutcome
            {
                Error = TransferError.None,
                ArchiveId = archiveId,
                SeriesId = archive.SeriesId,
                CommitId = archive.CommitId,
            };
        }
    }
}
