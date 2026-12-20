using LibHac;
using LibHac.Fs;
using Ryujinx.Common.Logging;
using Ryujinx.OpenPak;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    internal sealed class OlscTransferTask
    {
        public ulong Id;
        public string User = string.Empty;
        public ulong ApplicationId;
        public byte Type;
        public byte Flag;
        public byte Rank = OlscTransferQueue.RankBasic;
        public byte State;
        public bool Running;
        public ulong ArchiveId;
        public TransferProgress Progress = new();
        public uint LastResult;

        public OlscTransferTask Clone()
        {
            return new OlscTransferTask
            {
                Id = Id,
                User = User,
                ApplicationId = ApplicationId,
                Type = Type,
                Flag = Flag,
                Rank = Rank,
                State = State,
                Running = Running,
                ArchiveId = ArchiveId,
                Progress = Progress,
                LastResult = LastResult,
            };
        }
    }

    internal sealed class OlscEventSink
    {
        private readonly Action _signal;
        private volatile bool _detached;

        public OlscEventSink(Action signal)
        {
            _signal = signal;
        }

        public void Raise()
        {
            if (!_detached)
            {
                _signal();
            }
        }

        public void Detach()
        {
            _detached = true;
        }
    }

    internal struct LocalSaveState
    {
        public ulong CommitId;
        public long Timestamp;
    }

    internal sealed class OlscTransferQueue
    {
        public const byte RankBasic = 0x7f;
        public const byte RankPostponed = 0xbf;

        private const long AutonomyIntervalMs = 46800 * 1000L;
        private const long PostponedIntervalMs = 46800 * 1000L;

        private static readonly object RegistryLock = new();
        private static WeakReference<OlscTransferQueue> _current;
        private static Switch _owner;

        private Switch _device;
        private readonly object _lock = new();
        private readonly List<OlscTransferTask> _tasks = [];
        private readonly List<OlscEventSink> _startEvents = [];
        private readonly List<OlscEventSink> _endEvents = [];
        private readonly HashSet<ulong> _runningApplications = [];
        private readonly Queue<ulong> _exitedApplications = new();
        private readonly Dictionary<string, long> _nextSweep = new(StringComparer.Ordinal);
        private readonly Thread _thread;

        private ulong _nextId = 1;
        private bool _stopped;
        private long _postponedGate;
        private long _retryAt = long.MaxValue;
        private long _liveStarted;
        private int _executionHolds;
        private int _autonomyHolds;
        private string _waitingLogged = string.Empty;

        private OlscTransferQueue(Switch device, bool held = false)
        {
            _device = device;
            if (held)
            {
                _executionHolds = 1;
                _autonomyHolds = 1;
            }

            OlscRuntime.Ensure();
            _thread = new Thread(Run)
            {
                Name = "HLE.Olsc.TransferQueue",
                IsBackground = true,
            };
            _thread.Start();
        }

        public static OlscTransferQueue For(Switch device)
        {
            lock (RegistryLock)
            {
                if (_current != null && _current.TryGetTarget(out OlscTransferQueue existing) &&
                    _owner != null && ReferenceEquals(_owner.FileSystem, device.FileSystem))
                {
                    existing.Rebind(device);
                    _owner = device;
                    return existing;
                }

                OlscTransferQueue queue = new(device);
                _current = new WeakReference<OlscTransferQueue>(queue);
                _owner = device;
                return queue;
            }
        }

        public static OlscTransferQueue Existing(Switch device)
        {
            lock (RegistryLock)
            {
                return _owner != null && ReferenceEquals(_owner.FileSystem, device.FileSystem) &&
                    _current != null && _current.TryGetTarget(out OlscTransferQueue existing)
                    ? existing
                    : null;
            }
        }

        private void Rebind(Switch device)
        {
            _device = device;
        }

        public static void Shutdown(Switch device)
        {
            lock (RegistryLock)
            {
                if (_owner == null || !ReferenceEquals(_owner.FileSystem, device.FileSystem))
                {
                    return;
                }

                if (_current != null && _current.TryGetTarget(out OlscTransferQueue queue))
                {
                    queue.Stop();
                }

                _current = null;
                _owner = null;
            }
        }

        public static bool RestoreBeforeLaunch(Switch device, ulong applicationId)
        {
            if (applicationId < 0x0100000000010000)
            {
                return false;
            }

            string uid = device.System.AccountManager.LastOpenedUser?.UserId.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(uid) || !OpenPakSession.Enabled ||
                !OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid) ||
                !OpenPakSession.HasDeviceAccount(uid))
            {
                return false;
            }

            OlscTransferQueue queue = ForHeld(device);
            try
            {
                return queue.RestoreForLaunch(uid, applicationId);
            }
            finally
            {
                queue.HoldExecution(false);
                queue.HoldAutonomy(false);
            }
        }

        private static OlscTransferQueue ForHeld(Switch device)
        {
            lock (RegistryLock)
            {
                if (_current != null && _current.TryGetTarget(out OlscTransferQueue existing) &&
                    _owner != null && ReferenceEquals(_owner.FileSystem, device.FileSystem))
                {
                    existing.Rebind(device);
                    _owner = device;
                    existing.HoldAutonomy(true);
                    existing.HoldExecution(true);
                    return existing;
                }

                OlscTransferQueue queue = new(device, held: true);
                _current = new WeakReference<OlscTransferQueue>(queue);
                _owner = device;
                return queue;
            }
        }

        private bool RestoreForLaunch(string uid, ulong applicationId)
        {
            try
            {
                if (!ArchiveCache.Instance.RefreshNow(uid))
                {
                    Logger.Debug?.Print(LogClass.ServiceOlsc,
                        $"save data cloud: launch restore skipped for {applicationId:x16}, archive list unavailable");
                    return false;
                }

                List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid);
                ArchiveInfo cloud = archives != null ? OlscModels.LatestFor(archives, applicationId) : null;
                if (cloud == null)
                {
                    return false;
                }

                LocalSaveState? local = ReadLocalSave(uid, applicationId, false);
                SeriesInfo? synced = Settings().Series(uid, applicationId);
                if (!OlscModels.ShouldRestoreOnLaunch(synced, local?.CommitId, cloud))
                {
                    Logger.Debug?.Print(LogClass.ServiceOlsc,
                        $"save data cloud: launch restore skipped for {applicationId:x16}, local save is in sync or newer");
                    return false;
                }

                ulong saveDataId = 0;
                if (local != null &&
                    OlscSaveAccess.TryFindSaveInfo(_device, uid, applicationId, false, out SaveDataInfo info))
                {
                    saveDataId = info.SaveDataId;
                }

                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: restoring archive {cloud.Id} of {applicationId:x16} before launch");
                OlscSaveSession fs = new(_device, uid, saveDataId);
                TransferOutcome outcome = OlscTransferProtocol.Download(
                    new OlscSessionRest(uid),
                    fs,
                    applicationId,
                    cloud.Id,
                    OlscLaunchVersion.Query(_device, applicationId),
                    new TransferProgress(),
                    0);
                if (outcome.Error != TransferError.None)
                {
                    uint result = OlscRuntime.Raw((uint)outcome.Error);
                    Settings().SetLastError(uid, applicationId, new LastTransferError
                    {
                        TaskType = 1,
                        Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        Result = result,
                    });
                    Logger.Warning?.Print(LogClass.ServiceOlsc,
                        $"save data cloud: launch restore of {applicationId:x16} failed, 2179-{(uint)outcome.Error:0000}: {outcome.Detail}");
                    return false;
                }

                Settings().SetSeries(uid, applicationId, new SeriesInfo
                {
                    SeriesId = outcome.SeriesId,
                    CommitId = outcome.CommitId,
                });
                Settings().RemoveLastError(uid, applicationId);
                ArchiveCache.Instance.RefreshNow(uid);
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: archive {cloud.Id} of {applicationId:x16} restored before launch");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: launch restore of {applicationId:x16} failed ({ex.Message})");
                return false;
            }
        }

        public static void OnApplicationStarted(Switch device, ulong applicationId)
        {
            OlscLaunchVersion.Remember(device, applicationId);
            OlscTransferQueue queue = For(device);
            lock (queue._lock)
            {
                queue._runningApplications.Add(applicationId);
            }
        }

        public static bool WaitPending(System.TimeSpan timeout)
        {
            OlscTransferQueue queue;
            lock (RegistryLock)
            {
                if (_current == null || !_current.TryGetTarget(out queue))
                {
                    return true;
                }
            }

            DateTime until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                bool busy = queue.Current() != null ||
                    queue.Tasks().Any(task => task.State == 0 && task.Rank < RankPostponed);
                if (!busy)
                {
                    return true;
                }

                Thread.Sleep(200);
            }

            return false;
        }

        public static void OnApplicationExited(Switch device, ulong applicationId)
        {
            OlscTransferQueue queue = Existing(device);
            if (queue == null)
            {
                return;
            }

            lock (queue._lock)
            {
                queue._runningApplications.Remove(applicationId);
                queue._exitedApplications.Enqueue(applicationId);
                Monitor.PulseAll(queue._lock);
            }
        }

        public DaemonSettings Settings()
        {
            return OlscRuntime.Settings();
        }

        private void Stop()
        {
            lock (_lock)
            {
                _stopped = true;
                Monitor.PulseAll(_lock);
            }
        }

        private static long NowMs()
        {
            return Environment.TickCount64;
        }

        public ulong RegisterUpload(string uid, ulong applicationId, bool flag, byte rank = RankBasic)
        {
            lock (_lock)
            {
                OlscTransferTask task = new()
                {
                    Id = _nextId++,
                    User = uid,
                    ApplicationId = applicationId,
                    Type = 0,
                    Flag = flag ? (byte)1 : (byte)0,
                    Rank = rank,
                };
                _tasks.Add(task);
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: upload of {applicationId:x16} queued (task {task.Id}, rank {rank:x})");
                Monitor.PulseAll(_lock);
                return task.Id;
            }
        }

        public ulong? RegisterDownload(string uid, ulong archiveId, byte rank = RankBasic)
        {
            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid);
            if (archives == null)
            {
                return null;
            }

            ArchiveInfo archive = archives.FirstOrDefault(a => a.Id == archiveId);
            if (archive == null)
            {
                return null;
            }

            lock (_lock)
            {
                OlscTransferTask task = new()
                {
                    Id = _nextId++,
                    User = uid,
                    ApplicationId = archive.ApplicationId,
                    Type = 1,
                    Flag = 1,
                    Rank = rank,
                    ArchiveId = archiveId,
                };
                _tasks.Add(task);
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: download of {task.ApplicationId:x16} queued (task {task.Id}, rank {rank:x})");
                Monitor.PulseAll(_lock);
                return task.Id;
            }
        }

        private LocalSaveState? ReadLocalSave(string uid, ulong applicationId, bool deviceSave)
        {
            if (!OlscSaveAccess.TryFindSaveInfo(_device, uid, applicationId, deviceSave, out SaveDataInfo info) ||
                !OlscSaveAccess.ReadExtraData(_device, info.SaveDataId, out SaveDataExtraData extra))
            {
                return null;
            }

            byte[] raw = OlscSaveAccess.ExtraDataToBytes(in extra);
            ulong commit = unchecked((ulong)extra.CommitId);
            long timestamp = extra.TimeStamp;
            if (commit == 0)
            {
                byte[] digest = SHA256.HashData(raw);
                commit = BinaryPrimitives.ReadUInt64LittleEndian(digest);
                extra.CommitId = unchecked((long)commit);
                if (timestamp == 0)
                {
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    extra.TimeStamp = timestamp;
                }

                OlscSaveAccess.WriteExtraData(_device, info.SaveDataId, in extra);
            }

            return new LocalSaveState
            {
                CommitId = commit,
                Timestamp = timestamp,
            };
        }

        public byte Newness(string uid, ulong applicationId)
        {
            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid);
            ArchiveInfo cloud = archives != null ? OlscModels.LatestFor(archives, applicationId) : null;
            LocalSaveState? local = ReadLocalSave(uid, applicationId, false);
            SeriesInfo? synced = Settings().Series(uid, applicationId);
            byte newness = OlscModels.Newness(synced, local?.CommitId, cloud);
            if (newness == 0)
            {
                lock (_lock)
                {
                    _tasks.RemoveAll(t => t.State == 3 && t.User == uid &&
                        t.ApplicationId == applicationId);
                }
            }

            return newness;
        }

        public void Repair(string uid)
        {
            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid);
            if (archives == null)
            {
                return;
            }

            DaemonSettings daemon = Settings();
            foreach (ulong title in AccountSaveTitles(uid))
            {
                ArchiveInfo cloud = OlscModels.LatestFor(archives, title);
                LocalSaveState? local = ReadLocalSave(uid, title, false);
                SeriesInfo? synced = daemon.Series(uid, title);
                if (cloud == null || local == null || cloud.CommitId != local.Value.CommitId ||
                    cloud.SavedAt != (ulong)local.Value.Timestamp ||
                    (synced.HasValue && synced.Value.SeriesId != cloud.SeriesId) ||
                    OlscModels.Newness(synced, local.Value.CommitId, cloud) != 3)
                {
                    continue;
                }

                daemon.SetSeries(uid, title, new SeriesInfo
                {
                    SeriesId = cloud.SeriesId,
                    CommitId = cloud.CommitId,
                });
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: {title:x16} is the cloud's archive, marked in sync");
            }
        }

        public ResultCode TryAutoUpload(string uid, ulong applicationId, byte rank)
        {
            DaemonSettings daemon = Settings();
            if (!daemon.GlobalAutoUpload(uid))
            {
                return OlscRuntime.Code(1600);
            }

            if (!daemon.ApplicationAutoTransfer(uid, applicationId))
            {
                return OlscRuntime.Code(1601);
            }

            byte newness = Newness(uid, applicationId);
            lock (_lock)
            {
                for (int i = 0; i < _tasks.Count; i++)
                {
                    OlscTransferTask task = _tasks[i];
                    bool same = task.User == uid && task.ApplicationId == applicationId && task.Type == 0;
                    if (same && (task.Running || (task.State == 0 && task.Rank <= rank)))
                    {
                        return OlscRuntime.Code(1603);
                    }

                    if (same && task.State == 0)
                    {
                        _tasks.RemoveAt(i--);
                    }
                }
            }

            switch (newness)
            {
                case 0:
                    return OlscRuntime.Code(1610);
                case 1:
                    return OlscRuntime.Code(1611);
                case 3:
                    return OlscRuntime.Code(1612);
            }

            RegisterUpload(uid, applicationId, false, rank);
            return ResultCode.Success;
        }

        public ResultCode TryAutoDownload(string uid, ulong applicationId, byte rank)
        {
            DaemonSettings daemon = Settings();
            if (!daemon.GlobalAutoDownload(uid))
            {
                return OlscRuntime.Code(1600);
            }

            if (!daemon.ApplicationAutoTransfer(uid, applicationId))
            {
                return OlscRuntime.Code(1601);
            }

            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid);
            ArchiveInfo cloud = archives != null ? OlscModels.LatestFor(archives, applicationId) : null;
            if (cloud == null)
            {
                return OlscRuntime.Code(1200);
            }

            byte newness = Newness(uid, applicationId);
            lock (_lock)
            {
                for (int i = 0; i < _tasks.Count; i++)
                {
                    OlscTransferTask task = _tasks[i];
                    bool same = task.User == uid && task.ApplicationId == applicationId && task.Type == 1;
                    if (same && (task.Running || (task.State == 0 && task.Rank <= rank)))
                    {
                        return OlscRuntime.Code(1603);
                    }

                    if (same && task.State == 0)
                    {
                        _tasks.RemoveAt(i--);
                    }
                }
            }

            switch (newness)
            {
                case 0:
                    return OlscRuntime.Code(1610);
                case 2:
                    return OlscRuntime.Code(1613);
                case 3:
                    return OlscRuntime.Code(1612);
            }

            return RegisterDownload(uid, cloud.Id, rank).HasValue
                ? ResultCode.Success
                : OlscRuntime.Code(1200);
        }

        public ResultCode RegisterDeviceUpload(
            out ulong id,
            string uid,
            ulong applicationId,
            bool manual,
            byte rank = RankBasic,
            TransferProgress progress = null)
        {
            id = 0;
            if (!OlscModels.IsDeviceBackupTitle(applicationId))
            {
                return OlscRuntime.Code(2001);
            }

            if (!OpenPakSession.Enabled || !OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid))
            {
                return OlscRuntime.Code(10);
            }

            DaemonSettings daemon = Settings();
            BackupSetting setting = daemon.Backup(uid, applicationId);
            if (!manual && (setting == null || !setting.Enabled))
            {
                return OlscRuntime.Code(1604);
            }

            LocalSaveState? local = ReadLocalSave(uid, applicationId, true);
            if (local == null)
            {
                return OlscRuntime.Code(2000);
            }

            if (!ArchiveCache.Instance.RefreshNow(uid, 3))
            {
                return OlscRuntime.Code(9000);
            }

            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid, 3);
            ArchiveInfo cloud = archives != null ? OlscModels.LatestFor(archives, applicationId) : null;
            if (OlscModels.Newness(daemon.Series(uid + "#device", applicationId),
                local.Value.CommitId, cloud) == 0)
            {
                return OlscRuntime.Code(1610);
            }

            lock (_lock)
            {
                if (progress?.IsCancelled == true)
                {
                    return OlscRuntime.Code(2801);
                }

                OlscTransferTask existing = _tasks.FirstOrDefault(task =>
                    task.Type == 2 && task.User == uid && task.ApplicationId == applicationId &&
                    (task.Running || task.State == 0));
                if (existing != null)
                {
                    if (existing.Running)
                    {
                        return OlscRuntime.Code(1603);
                    }

                    existing.Rank = Math.Min(existing.Rank, rank);
                    if (manual)
                    {
                        existing.Flag = 1;
                        if (progress != null)
                        {
                            existing.Progress = progress;
                        }
                    }

                    id = existing.Id;
                    _tasks.Remove(existing);
                    _tasks.Insert(0, existing);
                    Monitor.PulseAll(_lock);
                    return ResultCode.Success;
                }

                OlscTransferTask task = new()
                {
                    Id = _nextId++,
                    User = uid,
                    ApplicationId = applicationId,
                    Type = 2,
                    Flag = manual ? (byte)1 : (byte)0,
                    Rank = rank,
                    Progress = progress ?? new TransferProgress(),
                };
                id = task.Id;
                _tasks.Insert(0, task);
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"island backup: upload of {applicationId:x16} queued (task {task.Id})");
                Monitor.PulseAll(_lock);
                return ResultCode.Success;
            }
        }

        public BackupList DeviceBackups(string uid, ulong applicationId, long capacity)
        {
            if (!OpenPakSession.Enabled || !OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid))
            {
                return new BackupList { Error = TransferError.Http };
            }

            return OlscRest.ListDeviceBackups(uid, applicationId, capacity);
        }

        public ResultCode RegisterDeviceDownload(
            out ulong id,
            string uid,
            ulong applicationId,
            ulong archiveId,
            TransferProgress progress = null)
        {
            id = 0;
            if (!OpenPakSession.Enabled || !OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid))
            {
                return OlscRuntime.Code(10);
            }

            BackupList backups = DeviceBackups(uid, applicationId, 16);
            if (backups.Error != TransferError.None)
            {
                return OlscRuntime.Code((uint)backups.Error);
            }

            ArchiveInfo archive = backups.Archives.FirstOrDefault(a => a.Id == archiveId);
            if (archive == null)
            {
                return OlscRuntime.Code(2100);
            }

            if (OlscLaunchVersion.Query(_device, applicationId) < archive.LaunchRequiredVersion)
            {
                return OlscRuntime.Code(2802);
            }

            lock (_lock)
            {
                if (progress?.IsCancelled == true)
                {
                    return OlscRuntime.Code(2801);
                }

                if (_tasks.Any(t => t.User == uid && t.ApplicationId == applicationId &&
                    t.Type >= 2 && t.Running))
                {
                    return OlscRuntime.Code(1603);
                }

                _tasks.RemoveAll(t => t.User == uid && t.ApplicationId == applicationId &&
                    t.Type >= 2 && t.State == 0);
                OlscTransferTask task = new()
                {
                    Id = _nextId++,
                    User = uid,
                    ApplicationId = applicationId,
                    ArchiveId = archiveId,
                    Type = 3,
                    Flag = 1,
                    Rank = RankBasic,
                    Progress = progress ?? new TransferProgress(),
                };
                id = task.Id;
                _tasks.Insert(0, task);
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"island restore: download of {applicationId:x16} queued (task {task.Id})");
                Monitor.PulseAll(_lock);
                return ResultCode.Success;
            }
        }

        public void HoldExecution(bool hold)
        {
            lock (_lock)
            {
                _executionHolds += hold ? 1 : -1;
                Monitor.PulseAll(_lock);
            }
        }

        public void HoldAutonomy(bool hold)
        {
            lock (_lock)
            {
                _autonomyHolds += hold ? 1 : -1;
                Monitor.PulseAll(_lock);
            }
        }

        public void MakeDue(string uid)
        {
            lock (_lock)
            {
                _nextSweep[uid] = NowMs();
                Monitor.PulseAll(_lock);
            }
        }

        public void RemoveQueued(string uid, ulong? applicationId, byte type)
        {
            lock (_lock)
            {
                _tasks.RemoveAll(t => !t.Running && t.User == uid && t.Type == type &&
                    (!applicationId.HasValue || t.ApplicationId == applicationId.Value));
            }
        }

        public List<OlscTransferTask> Tasks()
        {
            lock (_lock)
            {
                return [.. _tasks];
            }
        }

        public OlscTransferTask Current()
        {
            lock (_lock)
            {
                return _tasks.FirstOrDefault(t => t.Running)?.Clone();
            }
        }

        public void Delete(ulong taskId)
        {
            lock (_lock)
            {
                _tasks.RemoveAll(t => t.Id == taskId && !t.Running);
            }
        }

        public void Cancel(ulong taskId)
        {
            lock (_lock)
            {
                OlscTransferTask running = _tasks.FirstOrDefault(t => t.Id == taskId && t.Running);
                running?.Progress.Cancel();
                _tasks.RemoveAll(t => t.Id == taskId && !t.Running);
            }
        }

        public void CancelCurrent()
        {
            lock (_lock)
            {
                OlscTransferTask running = _tasks.FirstOrDefault(t => t.Running);
                running?.Progress.Cancel();
            }
        }

        public void Raise(ulong taskId)
        {
            lock (_lock)
            {
                OlscTransferTask task = _tasks.FirstOrDefault(t => t.Id == taskId && !t.Running);
                if (task != null)
                {
                    _tasks.Remove(task);
                    _tasks.Insert(0, task);
                }
            }
        }

        public (ulong Total, ulong Done, ulong Throughput)? ProgressOf(ulong taskId, byte filter)
        {
            lock (_lock)
            {
                OlscTransferTask task = _tasks.FirstOrDefault(t => t.Id == taskId && MatchesFilter(t, filter));
                if (task == null)
                {
                    return null;
                }

                (ulong total, ulong done) = task.Progress.Snapshot();
                if (!task.Running)
                {
                    return (total, done, 0);
                }

                long elapsed = NowMs() - _liveStarted;
                ulong throughput = elapsed > 0 ? done * 8 * 1000 / (ulong)elapsed : 0;
                return (total, done, throughput);
            }
        }

        public void AddStartEvent(OlscEventSink sink)
        {
            lock (_lock)
            {
                _startEvents.Add(sink);
            }
        }

        public void AddEndEvent(OlscEventSink sink)
        {
            lock (_lock)
            {
                _endEvents.Add(sink);
            }
        }

        public void RemoveStartEvent(OlscEventSink sink)
        {
            lock (_lock)
            {
                _startEvents.Remove(sink);
            }
        }

        public void RemoveEndEvent(OlscEventSink sink)
        {
            lock (_lock)
            {
                _endEvents.Remove(sink);
            }
        }

        private void RaiseEvents(List<OlscEventSink> events)
        {
            foreach (OlscEventSink sink in events)
            {
                try
                {
                    sink.Raise();
                }
                catch (Exception)
                {
                }
            }
        }

        public static bool MatchesFilter(OlscTransferTask task, byte filter)
        {
            return filter switch
            {
                0 => task.Type <= 1,
                1 => task.Type >= 2,
                _ => true,
            };
        }

        public static byte[] PackTaskInfo(OlscTransferTask task)
        {
            byte[] output = new byte[0x30];
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0), task.Id);
            output[0x08] = task.Type;
            output[0x09] = task.Running ? (byte)1 : task.State;
            output[0x0a] = task.Rank;
            LibHac.Fs.UserId userId = OlscSaveAccess.ParseUserId(task.User);
            userId.ToBytes(output.AsSpan(0x18, 16));
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(0x28), task.ApplicationId);
            return output;
        }

        private List<ulong> AccountSaveTitles(string uid)
        {
            LibHac.Fs.UserId userId = OlscSaveAccess.ParseUserId(uid);
            HashSet<ulong> titles = [];
            foreach ((ulong _, SaveDataExtraData extra) in OlscSaveAccess.FindAllSaves())
            {
                if (extra.Attribute.Type == SaveDataType.Account &&
                    extra.Attribute.UserId == userId &&
                    extra.Attribute.Rank == SaveDataRank.Primary)
                {
                    titles.Add(extra.Attribute.ProgramId.Value);
                }
            }

            return [.. titles];
        }

        private void Autonomy()
        {
            List<ulong> exited = [];
            List<string> due = [];
            lock (_lock)
            {
                if (_autonomyHolds > 0)
                {
                    return;
                }

                while (_exitedApplications.Count > 0)
                {
                    exited.Add(_exitedApplications.Dequeue());
                }
            }

            long now = NowMs();
            if (!OpenPakSession.Enabled)
            {
                lock (_lock)
                {
                    _retryAt = now + 30000;
                }

                return;
            }

            List<string> users = [];
            foreach (HOS.Services.Account.Acc.UserProfile profile in _device.System.AccountManager.GetAllUsers())
            {
                string uid = profile.UserId.ToString();
                if (!string.IsNullOrEmpty(uid) && !users.Contains(uid))
                {
                    users.Add(uid);
                }
            }

            lock (_lock)
            {
                _retryAt = long.MaxValue;
                foreach (string uid in users)
                {
                    if (!_nextSweep.TryGetValue(uid, out long dueAt))
                    {
                        dueAt = now;
                        _nextSweep[uid] = now;
                    }

                    if (dueAt <= now)
                    {
                        due.Add(uid);
                        _nextSweep[uid] = now + AutonomyIntervalMs;
                    }
                }
            }

            foreach (ulong title in exited)
            {
                foreach (string uid in users)
                {
                    if (Settings().Backup(uid, title) != null &&
                        RegisterDeviceUpload(out _, uid, title, false) is ResultCode result &&
                        result != ResultCode.Success)
                    {
                        Logger.Debug?.Print(LogClass.ServiceOlsc,
                            $"save data cloud: no automatic island backup of {title:x16} (2179-{OlscRuntime.OlscDescription(result):0000})");
                    }

                    if (ReadLocalSave(uid, title, false) == null)
                    {
                        continue;
                    }

                    if (!ArchiveCache.Instance.RefreshNow(uid))
                    {
                        continue;
                    }

                    Repair(uid);
                    LogRefusal("backup", title, TryAutoUpload(uid, title, RankBasic));
                }
            }

            foreach (string uid in due)
            {
                foreach (ulong app in Settings().EnabledBackups(uid))
                {
                    LogRefusal("island backup", app, RegisterDeviceUpload(out _, uid, app, false, RankPostponed));
                }

                if (!ArchiveCache.Instance.RefreshNow(uid))
                {
                    continue;
                }

                Repair(uid);
                List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid);
                foreach (ulong title in AccountSaveTitles(uid))
                {
                    LogRefusal("backup", title, TryAutoUpload(uid, title, RankPostponed));
                    if (archives != null && OlscModels.LatestFor(archives, title) != null)
                    {
                        LogRefusal("download", title, TryAutoDownload(uid, title, RankPostponed));
                    }
                }
            }
        }

        private static void LogRefusal(string what, ulong title, ResultCode result)
        {
            if (result != ResultCode.Success)
            {
                Logger.Debug?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: no automatic {what} of {title:x16} (2179-{OlscRuntime.OlscDescription(result):0000})");
            }
        }

        private OlscTransferTask NextLocked(long now)
        {
            if (_executionHolds > 0)
            {
                return null;
            }

            bool Runnable(OlscTransferTask task)
            {
                return task.State == 0 && !task.Running &&
                    (!_runningApplications.Contains(task.ApplicationId) || (task.Type >= 2 && task.Flag != 0));
            }

            OlscTransferTask basic = _tasks.FirstOrDefault(t => Runnable(t) && t.Rank < RankPostponed);
            if (basic != null || now < _postponedGate)
            {
                return basic;
            }

            return _tasks.FirstOrDefault(Runnable);
        }

        private long NextWakeLocked()
        {
            long wake = _retryAt;
            foreach (long due in _nextSweep.Values)
            {
                wake = Math.Min(wake, due);
            }

            if (_tasks.Any(t => t.State == 0 && t.Rank >= RankPostponed))
            {
                wake = Math.Min(wake, _postponedGate);
            }

            return wake;
        }

        private void LogWaitingLocked()
        {
            List<string> parts = [];
            foreach (OlscTransferTask task in _tasks)
            {
                if (task.State != 0 || task.Running)
                {
                    continue;
                }

                string reason = "waiting";
                if (_executionHolds > 0)
                {
                    reason = "a stopper is open";
                }
                else if (_runningApplications.Contains(task.ApplicationId))
                {
                    reason = "its title is running";
                }
                else if (task.Rank >= RankPostponed)
                {
                    reason = "postponed";
                }

                parts.Add($"task {task.Id} ({task.ApplicationId:x16}, " +
                    $"{(task.Type == 1 ? "download" : "upload")}): {reason}");
            }

            string why = string.Join("; ", parts);
            if (why != _waitingLogged)
            {
                _waitingLogged = why;
                if (why.Length > 0)
                {
                    Logger.Info?.Print(LogClass.ServiceOlsc,
                        $"save data cloud: queued, not started: {why} (stoppers {_executionHolds})");
                }
            }
        }

        private void Run()
        {
            bool autonomyDue = true;
            while (true)
            {
                bool runnable;
                lock (_lock)
                {
                    if (_stopped)
                    {
                        return;
                    }

                    runnable = NextLocked(NowMs()) != null;
                }

                if (autonomyDue || !runnable)
                {
                    try
                    {
                        Autonomy();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning?.Print(LogClass.ServiceOlsc,
                            $"save data cloud: autonomy sweep failed ({ex.Message})");
                    }

                    autonomyDue = false;
                }

                OlscTransferTask task = null;
                lock (_lock)
                {
                    if (_stopped)
                    {
                        return;
                    }

                    OlscTransferTask next = NextLocked(NowMs());
                    if (next == null)
                    {
                        LogWaitingLocked();
                        long now = NowMs();
                        long wakeAt = NextWakeLocked();
                        int wait = wakeAt == long.MaxValue ? 60000 :
                            (int)Math.Clamp(wakeAt - now, 1, 60000);
                        Monitor.Wait(_lock, wait);
                        if (_stopped)
                        {
                            return;
                        }

                        autonomyDue = _exitedApplications.Count > 0 || NextLocked(NowMs()) == null;
                        continue;
                    }

                    _waitingLogged = string.Empty;
                    if (next.Rank >= RankPostponed)
                    {
                        _postponedGate = NowMs() + PostponedIntervalMs;
                    }

                    next.Running = true;
                    _liveStarted = NowMs();
                    task = next.Clone();
                    RaiseEvents(_startEvents);
                }

                try
                {
                    Execute(task);
                }
                catch (Exception ex)
                {
                    task.LastResult = OlscRuntime.Raw((uint)TransferError.Fs);
                    Logger.Warning?.Print(LogClass.ServiceOlsc,
                        $"save data cloud: task {task.Id} failed unexpectedly ({ex.Message})");
                }

                lock (_lock)
                {
                    OlscTransferTask stored = _tasks.FirstOrDefault(t => t.Id == task.Id);
                    if (stored != null)
                    {
                        stored.LastResult = task.LastResult;
                        stored.Running = false;
                        stored.State = task.LastResult == 0 ? (byte)3 : (byte)2;
                        stored.Progress = task.Progress;
                    }

                    RaiseEvents(_endEvents);
                }
            }
        }

        private void Execute(OlscTransferTask task)
        {
            string uid = task.User;
            OlscSessionRest rest = new(uid);
            TransferOutcome outcome;
            if (task.Type == 0 || task.Type == 2)
            {
                bool deviceSave = task.Type == 2;
                if (!OlscSaveAccess.TryFindSaveInfo(_device, uid, task.ApplicationId, deviceSave,
                        out SaveDataInfo info) ||
                    !OlscSaveAccess.TryReadLocalSave(_device, uid, task.ApplicationId, deviceSave,
                        out info, out LocalSave save, out _))
                {
                    outcome = new TransferOutcome
                    {
                        Error = TransferError.LocalSaveNotFound,
                        Detail = "no local save",
                    };
                }
                else
                {
                    if (deviceSave)
                    {
                        BackupSetting setting = Settings().Backup(uid, task.ApplicationId);
                        save.Desc = setting?.Desc ?? string.Empty;
                    }

                    save.LaunchRequiredVersion = OlscLaunchVersion.Query(_device, task.ApplicationId);
                    OlscSaveSession fs = new(_device, uid, info.SaveDataId);
                    outcome = OlscTransferProtocol.Upload(rest, fs, save, 0, task.Progress);
                }
            }
            else
            {
                bool deviceSave = task.Type == 3;
                ulong saveId = OlscSaveAccess.TryFindSaveInfo(_device, uid, task.ApplicationId,
                    deviceSave, out SaveDataInfo info)
                    ? info.SaveDataId
                    : 0;
                OlscSaveSession fs = new(_device, uid, saveId);
                outcome = OlscTransferProtocol.Download(
                    rest,
                    fs,
                    task.ApplicationId,
                    task.ArchiveId,
                    OlscLaunchVersion.Query(_device, task.ApplicationId),
                    task.Progress,
                    deviceSave ? (byte)3 : (byte)0);
                if (deviceSave && outcome.Error == TransferError.None)
                {
                    if (OlscSaveAccess.TryFindSaveInfo(_device, uid, task.ApplicationId, true,
                            out SaveDataInfo restoredInfo) &&
                        OlscSaveAccess.ReadExtraData(_device, restoredInfo.SaveDataId, out SaveDataExtraData extra))
                    {
                        extra.Flags |= SaveDataFlags.Restore;
                        if (!OlscSaveAccess.WriteExtraData(_device, restoredInfo.SaveDataId, in extra))
                        {
                            outcome = new TransferOutcome
                            {
                                Error = TransferError.Fs,
                                ArchiveId = task.ArchiveId,
                                Detail = "could not mark the restored island",
                            };
                        }
                    }
                }
            }

            task.LastResult = outcome.Error == TransferError.None
                ? 0u
                : OlscRuntime.Raw((uint)outcome.Error);
            if (outcome.Error == TransferError.None)
            {
                Settings().RemoveLastError(uid, task.ApplicationId);
                Logger.Info?.Print(LogClass.ServiceOlsc, $"save data cloud: task {task.Id} done");
            }
            else
            {
                Settings().SetLastError(uid, task.ApplicationId, new LastTransferError
                {
                    TaskType = task.Type,
                    Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Result = task.LastResult,
                });
                Logger.Warning?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: task {task.Id} failed, 2179-{(uint)outcome.Error:0000}: {outcome.Detail}");
            }

            if (outcome.Error == TransferError.None)
            {
                Settings().SetSeries(task.Type >= 2 ? uid + "#device" : uid, task.ApplicationId,
                    new SeriesInfo
                    {
                        SeriesId = outcome.SeriesId,
                        CommitId = outcome.CommitId,
                    });
            }

            ArchiveCache.Instance.RefreshNow(uid, task.Type >= 2 ? (byte)3 : (byte)0);
            if (task.Type < 2)
            {
                Repair(uid);
            }
        }
    }
}
