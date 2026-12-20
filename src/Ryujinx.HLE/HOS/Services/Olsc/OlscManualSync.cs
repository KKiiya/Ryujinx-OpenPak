using LibHac;
using LibHac.Fs;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.FileSystem;
using Ryujinx.OpenPak;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    public enum OlscManualSyncResult
    {
        Success,
        Unavailable,
        NotLinked,
        NoLocalSave,
        NoCloudSave,
        Failed,
    }

    public sealed class OlscManualSyncOutcome
    {
        public OlscManualSyncResult Result { get; init; }
        public TransferError Error { get; init; }
        public string Detail { get; init; } = string.Empty;
        public ulong ArchiveId { get; init; }
        public ulong SavedAt { get; init; }

        public bool Success => Result == OlscManualSyncResult.Success;
    }

    /// <summary>
    /// Explicit backup/download of a local save through the console OLSC protocol.
    /// Used by the launcher's per-game menu when no game is running.
    /// </summary>
    public static class OlscManualSync
    {
        public static OlscManualSyncOutcome Upload(
            string uid,
            ulong applicationId,
            HorizonClient client,
            VirtualFileSystem fileSystem,
            ContentManager contentManager,
            TransferProgress progress = null)
        {
            if (!IsEligible(uid, out OlscManualSyncOutcome refusal))
            {
                return refusal;
            }

            if (client == null || fileSystem == null || contentManager == null)
            {
                return new OlscManualSyncOutcome { Result = OlscManualSyncResult.Unavailable };
            }

            try
            {
                OlscRuntime.Ensure();
                bool deviceSave = UseDeviceBackup(applicationId);
                if (!OlscSaveAccess.TryReadLocalSave(client, uid, applicationId, deviceSave,
                        out SaveDataInfo info, out LocalSave save, out _))
                {
                    return new OlscManualSyncOutcome
                    {
                        Result = OlscManualSyncResult.NoLocalSave,
                        Detail = "no local save",
                    };
                }

                if (deviceSave)
                {
                    BackupSetting setting = OlscRuntime.Settings().Backup(uid, applicationId);
                    save.Desc = setting?.Desc ?? string.Empty;
                }

                save.LaunchRequiredVersion = OlscLaunchVersion.Query(fileSystem, applicationId);
                OlscSaveSession fs = new(client, fileSystem, contentManager, contentManager, uid, info.SaveDataId);
                TransferOutcome outcome = OlscTransferProtocol.Upload(
                    new OlscSessionRest(uid),
                    fs,
                    save,
                    0,
                    progress ?? new TransferProgress());

                if (outcome.Error != TransferError.None)
                {
                    RecordFailure(uid, applicationId, 0, outcome);
                    return new OlscManualSyncOutcome
                    {
                        Result = OlscManualSyncResult.Failed,
                        Error = outcome.Error,
                        Detail = outcome.Detail,
                        ArchiveId = outcome.ArchiveId,
                    };
                }

                RecordSuccess(uid, applicationId, deviceSave, outcome);
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: manual upload of {applicationId:x16} done");
                return new OlscManualSyncOutcome
                {
                    Result = OlscManualSyncResult.Success,
                    ArchiveId = outcome.ArchiveId,
                };
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: manual upload of {applicationId:x16} failed ({ex.Message})");
                return new OlscManualSyncOutcome
                {
                    Result = OlscManualSyncResult.Failed,
                    Error = TransferError.Fs,
                    Detail = ex.Message,
                };
            }
        }

        public static OlscManualSyncOutcome Download(
            string uid,
            ulong applicationId,
            HorizonClient client,
            VirtualFileSystem fileSystem,
            ContentManager contentManager,
            TransferProgress progress = null)
        {
            if (!IsEligible(uid, out OlscManualSyncOutcome refusal))
            {
                return refusal;
            }

            if (client == null || fileSystem == null || contentManager == null)
            {
                return new OlscManualSyncOutcome { Result = OlscManualSyncResult.Unavailable };
            }

            try
            {
                OlscRuntime.Ensure();
                bool deviceSave = UseDeviceBackup(applicationId);
                OlscSessionRest rest = new(uid);
                ArchiveInfo cloud = null;

                if (deviceSave)
                {
                    BackupList list = OlscTransferProtocol.ListDeviceBackups(rest, applicationId, 16);
                    if (list.Error != TransferError.None)
                    {
                        return new OlscManualSyncOutcome
                        {
                            Result = OlscManualSyncResult.Failed,
                            Error = list.Error,
                            Detail = "backup list unavailable",
                        };
                    }

                    cloud = list.Archives
                        .Where(a => a.ApplicationId == applicationId && a.Status == OlscModels.StatusFixed)
                        .OrderByDescending(a => a.SavedAt)
                        .ThenByDescending(a => a.Id)
                        .FirstOrDefault();
                }
                else
                {
                    List<ArchiveInfo> archives = OlscRest.FetchArchives(uid, 0);
                    cloud = archives != null ? OlscModels.LatestFor(archives, applicationId) : null;
                }

                if (cloud == null)
                {
                    return new OlscManualSyncOutcome { Result = OlscManualSyncResult.NoCloudSave };
                }

                ulong saveId = OlscSaveAccess.TryFindSaveInfo(client, uid, applicationId, deviceSave,
                    out SaveDataInfo info)
                    ? info.SaveDataId
                    : 0;
                OlscSaveSession fs = new(client, fileSystem, contentManager, contentManager, uid, saveId);
                TransferOutcome outcome = OlscTransferProtocol.Download(
                    rest,
                    fs,
                    applicationId,
                    cloud.Id,
                    OlscLaunchVersion.Query(fileSystem, applicationId),
                    progress ?? new TransferProgress(),
                    deviceSave ? (byte)3 : (byte)0);

                if (outcome.Error != TransferError.None)
                {
                    RecordFailure(uid, applicationId, 1, outcome);
                    return new OlscManualSyncOutcome
                    {
                        Result = OlscManualSyncResult.Failed,
                        Error = outcome.Error,
                        Detail = outcome.Detail,
                        ArchiveId = cloud.Id,
                    };
                }

                if (deviceSave &&
                    OlscSaveAccess.TryFindSaveInfo(client, uid, applicationId, true, out SaveDataInfo restored) &&
                    OlscSaveAccess.ReadExtraData(client, restored.SaveDataId, out SaveDataExtraData extra))
                {
                    extra.Flags |= SaveDataFlags.Restore;
                    OlscSaveAccess.WriteExtraData(client, restored.SaveDataId, in extra);
                }

                RecordSuccess(uid, applicationId, deviceSave, outcome);
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: manual download of {applicationId:x16} done");
                return new OlscManualSyncOutcome
                {
                    Result = OlscManualSyncResult.Success,
                    ArchiveId = cloud.Id,
                    SavedAt = cloud.SavedAt,
                };
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: manual download of {applicationId:x16} failed ({ex.Message})");
                return new OlscManualSyncOutcome
                {
                    Result = OlscManualSyncResult.Failed,
                    Error = TransferError.Fs,
                    Detail = ex.Message,
                };
            }
        }

        private static bool IsEligible(string uid, out OlscManualSyncOutcome refusal)
        {
            refusal = null;
            if (!OpenPakSession.Enabled || !OpenPakNetwork.Enabled)
            {
                refusal = new OlscManualSyncOutcome { Result = OlscManualSyncResult.Unavailable };
                return false;
            }

            if (string.IsNullOrEmpty(uid) || !OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid) ||
                !OpenPakSession.HasDeviceAccount(uid))
            {
                refusal = new OlscManualSyncOutcome { Result = OlscManualSyncResult.NotLinked };
                return false;
            }

            return true;
        }

        private static bool UseDeviceBackup(ulong applicationId)
        {
            return OlscModels.IsDeviceBackupTitle(applicationId);
        }

        private static void RecordSuccess(string uid, ulong applicationId, bool deviceSave, TransferOutcome outcome)
        {
            string seriesKey = deviceSave ? uid + "#device" : uid;
            OlscRuntime.Settings().SetSeries(seriesKey, applicationId, new SeriesInfo
            {
                SeriesId = outcome.SeriesId,
                CommitId = outcome.CommitId,
            });
            OlscRuntime.Settings().RemoveLastError(uid, applicationId);
            ArchiveCache.Instance.RefreshNow(uid, deviceSave ? (byte)3 : (byte)0);
        }

        private static void RecordFailure(string uid, ulong applicationId, byte taskType, TransferOutcome outcome)
        {
            OlscRuntime.Settings().SetLastError(uid, applicationId, new LastTransferError
            {
                TaskType = taskType,
                Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Result = OlscRuntime.Raw((uint)outcome.Error),
            });
        }
    }
}
