using Ryujinx.Common;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Kernel.Memory;
using Ryujinx.HLE.HOS.Services.Account.Acc;
using Ryujinx.OpenPak;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    [Service("olsc:u")] // 10.0.0+
    class IOlscServiceForApplication : IpcService
    {
        private const byte RankBasic = OlscTransferQueue.RankBasic;

        private readonly OlscTransferQueue _queue;
        private bool _initialized;
        private ulong _applicationId;

        public IOlscServiceForApplication(ServiceCtx context)
        {
            OlscRuntime.Ensure();
            _queue = OlscTransferQueue.For(context.Device);
        }

        private static string UidOf(UserId userId)
        {
            return userId.ToString();
        }

        private static bool IsValid(UserId userId)
        {
            return !userId.IsNull;
        }

        [CommandCmif(0)]
        // Initialize(pid)
        public ResultCode Initialize(ServiceCtx context)
        {
            ulong pid = 0;
            if (context.RequestData.BaseStream.Length >= 8)
            {
                pid = context.RequestData.ReadUInt64();
            }

            if (pid == 0)
            {
                pid = context.ClientProcessId;
            }

            _applicationId = context.Device.Processes.GetProcess(pid)?.ProgramId ?? 0;
            if (_applicationId == 0)
            {
                _applicationId = context.Device.Processes.ActiveApplication?.ProgramId ?? 0;
            }

            if (_applicationId == 0)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            _initialized = true;
            OlscLaunchVersion.Remember(context.Device, _applicationId);
            return ResultCode.Success;
        }

        [CommandCmif(10)]
        // VerifySaveDataBackupLicenseAsync(nn::account::Uid) -> object<IAsyncResult>
        public ResultCode VerifySaveDataBackupLicenseAsync(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            MakeObject(context, new IOlscAsyncResult(context, _ =>
            {
                bool ok = OpenPakSession.Enabled && OpenPakSession.Ensure(uid) &&
                    OpenPakSession.HasDeviceAccount(uid) && OpenPakSession.Linked(uid);
                return Task.FromResult(ok ? ResultCode.Success : OlscRuntime.Code(10));
            }));

            return ResultCode.Success;
        }

        [CommandCmif(13)]
        // GetSaveDataBackupSetting(nn::account::Uid) -> u8
        public ResultCode GetSaveDataBackupSetting(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            byte setting = 0;
            if (OpenPakSession.Linked(uid))
            {
                BackupSetting record = _queue.Settings().Backup(uid, _applicationId);
                if (record != null)
                {
                    setting = record.Enabled ? (byte)1 : (byte)2;
                }
            }

            context.ResponseData.Write(setting);
            return ResultCode.Success;
        }

        [CommandCmif(14)]
        // SetSaveDataBackupSettingEnabled(bool, nn::account::Uid)
        public ResultCode SetSaveDataBackupSettingEnabled(ServiceCtx context)
        {
            bool enabled = context.RequestData.ReadUInt64() != 0;
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            if (OpenPakSession.Linked(uid))
            {
                _queue.Settings().SetBackup(uid, _applicationId, enabled);
                _queue.MakeDue(uid);
            }

            return ResultCode.Success;
        }

        [CommandCmif(15)]
        // SetCustomData(nn::account::Uid, buffer<bytes, 5>)
        public ResultCode SetCustomData(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            ulong size = context.Request.SendBuff.Count > 0 ? context.Request.SendBuff[0].Size : 0;
            if (size > 0x400)
            {
                return (ResultCode)0x60a;
            }

            byte[] data = size > 0 ? new byte[size] : [];
            if (data.Length > 0)
            {
                context.Memory.Read(context.Request.SendBuff[0].Position, data);
            }

            int nul = Array.IndexOf(data, (byte)0);
            if (data.Length > 0 && nul < 0)
            {
                return (ResultCode)0x60a;
            }

            string uid = UidOf(userId);
            if (!OpenPakSession.Linked(uid))
            {
                return ResultCode.Success;
            }

            string desc = data.Length == 0 ? string.Empty : Encoding.UTF8.GetString(data, 0, nul);
            if (!_queue.Settings().SetBackupCustomData(uid, _applicationId, desc))
            {
                return OlscRuntime.Code(1000);
            }

            return ResultCode.Success;
        }

        [CommandCmif(16)]
        // DeleteSaveDataBackupSetting(nn::account::Uid)
        public ResultCode DeleteSaveDataBackupSetting(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            if (OpenPakSession.Linked(uid))
            {
                _queue.Settings().RemoveBackup(uid, _applicationId);
            }

            return ResultCode.Success;
        }

        [CommandCmif(18)]
        // GetSaveDataBackupInfoCache(nn::account::Uid, buffer<SaveDataBackupInfo, 0x16>)
        public ResultCode GetSaveDataBackupInfoCache(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            if (!OpenPakSession.Linked(uid))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.SaveDataBackupInfoCacheNoLinkedAccount);
            }

            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(uid, 3);
            ArchiveInfo archive = archives != null
                ? OlscModels.LatestFor(archives, _applicationId)
                : null;
            if (archive == null)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.SaveDataBackupInfoCacheNotFound);
            }

            if (context.Request.ReceiveBuff.Count == 0 ||
                context.Request.ReceiveBuff[0].Size < OlscModels.BackupInfoSize)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            context.Memory.Write(context.Request.ReceiveBuff[0].Position, OlscModels.PackBackupInfo(archive));
            return ResultCode.Success;
        }

        [CommandCmif(19)]
        // UpdateSaveDataBackupInfoCacheAsync(nn::account::Uid) -> object<IAsyncResult>
        public ResultCode UpdateSaveDataBackupInfoCacheAsync(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            MakeObject(context, new IOlscAsyncResult(context, _ =>
            {
                if (!OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid))
                {
                    return Task.FromResult(OlscRuntime.Code(10));
                }

                bool refreshed = ArchiveCache.Instance.RefreshNow(uid, 3);
                return Task.FromResult(refreshed
                    ? ResultCode.Success
                    : OlscRuntime.Code(9000));
            }));

            return ResultCode.Success;
        }

        [CommandCmif(22)]
        // DeleteSaveDataBackupAsync(nn::account::Uid) -> object<IAsyncResult>
        public ResultCode DeleteSaveDataBackupAsync(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            MakeObject(context, new IOlscAsyncResult(context, _ => Task.FromResult(ResultCode.Success)));
            return ResultCode.Success;
        }

        [CommandCmif(25)]
        // ListDownloadableSaveDataBackupInfoAsync(u32 size, nn::account::Uid, handle<copy, transfer_memory>) -> object<IAsyncResult>
        public ResultCode ListDownloadableSaveDataBackupInfoAsync(ServiceCtx context)
        {
            uint memorySize = context.RequestData.ReadUInt32();
            context.RequestData.ReadUInt32();
            UserId userId = context.RequestData.ReadStruct<UserId>();
            KTransferMemory memory = null;
            if (context.Request.HandleDesc?.ToCopy.Length > 0)
            {
                memory = context.Process.HandleTable.GetObject<KTransferMemory>(context.Request.HandleDesc.ToCopy[0]);
            }

            CloseReceivedHandles(context);

            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId) || memory == null || (memorySize & 0xfff) != 0 || memorySize > memory.Size)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            long capacity = memorySize / 0x438;
            MakeObject(context, new IAsyncListDownloadableSaveDataBackupInfo(context, token =>
            {
                if (!OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid) || !OpenPakSession.HasDeviceAccount(uid))
                {
                    return Task.FromResult<(ResultCode, byte[])>( (OlscRuntime.Code(10), []) );
                }

                BackupList list = _queue.DeviceBackups(uid, _applicationId, capacity);
                if (list.Error != TransferError.None)
                {
                    return Task.FromResult<(ResultCode, byte[])>( (OlscRuntime.Code((uint)list.Error), []) );
                }

                if (token.IsCancellationRequested)
                {
                    return Task.FromResult<(ResultCode, byte[])>( (OlscRuntime.Code(0), []) );
                }

                byte[] value = new byte[list.Archives.Count * OlscModels.BackupInfoSize];
                for (int i = 0; i < list.Archives.Count; i++)
                {
                    byte[] info = OlscModels.PackBackupInfo(list.Archives[i]);
                    Buffer.BlockCopy(info, 0, value, i * OlscModels.BackupInfoSize, info.Length);
                }

                return Task.FromResult<(ResultCode, byte[])>( (ResultCode.Success, value) );
            }));

            return ResultCode.Success;
        }

        private sealed class TransferState
        {
            public readonly object Lock = new();
            public readonly byte[] Bytes = new byte[0x30];

            public byte[] Snapshot()
            {
                lock (Lock)
                {
                    return (byte[])Bytes.Clone();
                }
            }
        }

        [CommandCmif(26)]
        // DownloadSaveDataBackupAsync(nn::account::Uid, u64 id) -> object<IAsyncTransferSaveDataBackup>
        public ResultCode DownloadSaveDataBackupAsync(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            ulong archiveId = context.RequestData.ReadUInt64();
            return TransferBackupAsync(context, userId, archiveId, true);
        }

        [CommandCmif(27)]
        // UploadSaveDataBackupAsync(nn::account::Uid) -> object<IAsyncTransferSaveDataBackup>
        public ResultCode UploadSaveDataBackupAsync(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            return TransferBackupAsync(context, userId, 0, false);
        }

        private ResultCode TransferBackupAsync(ServiceCtx context, UserId userId, ulong archiveId, bool download)
        {
            if (!_initialized)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NotInitialized);
            }

            if (!IsValid(userId))
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            string uid = UidOf(userId);
            ulong applicationId = _applicationId;
            TransferState state = new();
            MakeObject(context, new IAsyncTransferSaveDataBackup(context, token =>
            {
                if (!OpenPakSession.Ensure(uid) || !OpenPakSession.Linked(uid) || !OpenPakSession.HasDeviceAccount(uid))
                {
                    return Task.FromResult(OlscRuntime.Code(10));
                }

                if (token.IsCancellationRequested)
                {
                    return Task.FromResult(OlscRuntime.Code(0));
                }

                TransferProgress progress = new();
                bool executionHeld = true;
                _queue.HoldAutonomy(true);
                _queue.HoldExecution(true);
                try
                {
                    OlscTransferTask current = _queue.Current();
                    if (current != null)
                    {
                        _queue.Cancel(current.Id);
                        while (_queue.Current() != null)
                        {
                            if (token.IsCancellationRequested)
                            {
                                return Task.FromResult(OlscRuntime.Code(0));
                            }

                            Thread.Sleep(200);
                        }
                    }

                    ResultCode result;
                    ulong id;
                    if (download)
                    {
                        result = _queue.RegisterDeviceDownload(out id, uid, applicationId, archiveId, progress);
                    }
                    else
                    {
                        result = _queue.RegisterDeviceUpload(out id, uid, applicationId, true, RankBasic, progress);
                    }

                    if (result != ResultCode.Success)
                    {
                        return Task.FromResult(result);
                    }

                    _queue.HoldExecution(false);
                    executionHeld = false;
                    using CancellationTokenRegistration registration =
                        token.Register(() => _queue.Cancel(id));

                    long deadline = Environment.TickCount64 + 300_000;
                    bool started = false;
                    while (!token.IsCancellationRequested)
                    {
                        List<OlscTransferTask> tasks = _queue.Tasks();
                        OlscTransferTask task = tasks.Find(candidate => candidate.Id == id);
                        if (task == null)
                        {
                            return Task.FromResult(OlscRuntime.Code(2801));
                        }

                        (ulong Total, ulong Done, ulong _)? progressOf = _queue.ProgressOf(id, 1);
                        lock (state.Lock)
                        {
                            const ulong registered = 1;
                            BitConverter.TryWriteBytes(state.Bytes.AsSpan(0x10, 8), registered);
                            if (progressOf.HasValue)
                            {
                                BitConverter.TryWriteBytes(state.Bytes.AsSpan(0x08, 8), progressOf.Value.Total);
                                BitConverter.TryWriteBytes(state.Bytes.AsSpan(0x18, 8), progressOf.Value.Done);
                            }

                            if (task.Running)
                            {
                                started = true;
                                BitConverter.TryWriteBytes(state.Bytes.AsSpan(0x20, 8), registered);
                            }

                            if (task.State == 2 || task.State == 3)
                            {
                                state.Bytes[0] = 1;
                                BitConverter.TryWriteBytes(state.Bytes.AsSpan(0x28, 4), task.LastResult);
                            }
                        }

                        if (task.State == 2 || task.State == 3)
                        {
                            uint last = task.LastResult;
                            _queue.Delete(id);
                            return Task.FromResult((ResultCode)last);
                        }

                        if (!started && Environment.TickCount64 >= deadline)
                        {
                            _queue.Cancel(id);
                            return Task.FromResult(OlscRuntime.Code(2800));
                        }

                        token.WaitHandle.WaitOne(200);
                    }

                    _queue.Cancel(id);
                    DateTime waitUntil = DateTime.UtcNow.AddSeconds(5);
                    while (_queue.Current()?.Id == id && DateTime.UtcNow < waitUntil)
                    {
                        Thread.Sleep(100);
                    }

                    _queue.Delete(id);
                    return Task.FromResult(OlscRuntime.Code(0));
                }
                finally
                {
                    if (executionHeld)
                    {
                        _queue.HoldExecution(false);
                    }

                    _queue.HoldAutonomy(false);
                }
            }, state.Snapshot));

            return ResultCode.Success;
        }
    }
}
