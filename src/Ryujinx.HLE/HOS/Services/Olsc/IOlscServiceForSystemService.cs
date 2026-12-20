using Ryujinx.Common;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Ipc;
using Ryujinx.HLE.HOS.Kernel.Threading;
using Ryujinx.HLE.HOS.Services.Account.Acc;
using Ryujinx.Horizon.Common;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    [Service("olsc:s")] // 4.0.0+
    class IOlscServiceForSystemService : IpcService
    {
        private readonly OlscTransferQueue _queue;

        public IOlscServiceForSystemService(ServiceCtx context)
        {
            OlscRuntime.Ensure();
            _queue = OlscTransferQueue.For(context.Device);
        }

        [CommandCmif(0)]
        // GetTransferTaskListController() -> object<nn::olsc::srv::ITransferTaskListController>
        public ResultCode GetTransferTaskListController(ServiceCtx context)
        {
            MakeObject(context, new ITransferTaskListController(context, _queue));
            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // GetRemoteStorageController(nn::account::Uid) -> object<nn::olsc::srv::IRemoteStorageController>
        public ResultCode GetRemoteStorageController(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            MakeObject(context, new IRemoteStorageController(context, _queue, userId));
            return ResultCode.Success;
        }

        [CommandCmif(2)]
        // GetDaemonController() -> object<nn::olsc::srv::IDaemonController>
        public ResultCode GetDaemonController(ServiceCtx context)
        {
            MakeObject(context, new IDaemonController(context, _queue));
            return ResultCode.Success;
        }

        [CommandCmif(102)]
        // RemoveLastErrorInfoOld(nn::account::Uid, u64 application_id)
        public ResultCode RemoveLastErrorInfoOld(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            ulong applicationId = context.RequestData.ReadUInt64();
            _queue.Settings().RemoveLastError(userId.ToString(), applicationId);
            return ResultCode.Success;
        }

        [CommandCmif(103)]
        // GetLastErrorInfo(nn::account::Uid, u64 application_id) -> TransferTaskErrorInfo
        public ResultCode GetLastErrorInfo(ServiceCtx context)
        {
            return GetTransferTaskErrorInfo(context);
        }

        [CommandCmif(105)]
        // GetTransferTaskErrorInfo(nn::account::Uid, u64 application_id) -> TransferTaskErrorInfo
        public ResultCode GetTransferTaskErrorInfo(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            ulong applicationId = context.RequestData.ReadUInt64();
            LastTransferError error = _queue.Settings().LastErrorOf(userId.ToString(), applicationId);
            if (error == null)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NoErrorInfo);
            }

            byte[] info = new byte[0x30];
            LibHac.Fs.UserId libUserId = OlscSaveAccess.ParseUserId(userId.ToString());
            libUserId.ToBytes(info.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x10), applicationId);
            info[0x18] = error.TaskType;
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x20), unchecked((ulong)error.Time));
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x28), error.Result & 0x3fffff);
            context.ResponseData.Write(info);
            return ResultCode.Success;
        }

        [CommandCmif(200)]
        // GetDataTransferPolicy(u64 application_id) -> (u8, u8)
        public ResultCode GetDataTransferPolicy(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            context.ResponseData.Write((byte)0);
            context.ResponseData.Write((byte)0);
            return ResultCode.Success;
        }

        [CommandCmif(201)]
        // DeleteDataTransferPolicyCache(u64 application_id)
        public ResultCode DeleteDataTransferPolicyCache(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            return ResultCode.Success;
        }

        [CommandCmif(203)]
        // RequestUpdateDataTransferPolicyCacheAsync(buffer<bytes, 5>) -> object<IAsyncResult>
        public ResultCode RequestUpdateDataTransferPolicyCacheAsync(ServiceCtx context)
        {
            MakeObject(context, new IOlscAsyncResult(context, _ => Task.FromResult(ResultCode.Success)));
            return ResultCode.Success;
        }

        [CommandCmif(204)]
        // ClearDataTransferPolicyCache()
        public ResultCode ClearDataTransferPolicyCache(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(205)]
        // RequestGetDataTransferPolicyAsync() -> object<IAsyncDataTransferPolicyRequest>
        public ResultCode RequestGetDataTransferPolicyAsync(ServiceCtx context)
        {
            MakeObject(context, new IAsyncDataTransferPolicyRequest(context));
            return ResultCode.Success;
        }

        [CommandCmif(209)]
        // Unknown209(u64 application_id) -> (u8, u8)
        public ResultCode GetDataTransferPolicy209(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            context.ResponseData.Write((byte)0);
            context.ResponseData.Write((byte)0);
            return ResultCode.Success;
        }

        [CommandCmif(100)]
        // ListTransferTaskErrorInfo(u32 offset, buffer<TransferTaskErrorInfo, 6>) -> u32 count
        public ResultCode ListTransferTaskErrorInfo(ServiceCtx context)
        {
            if (context.RequestData.BaseStream.Length >= 4)
            {
                context.RequestData.ReadUInt32();
            }

            context.ResponseData.Write(0u);
            return ResultCode.Success;
        }

        [CommandCmif(101)]
        // GetTransferTaskErrorInfoCount() -> u32 count
        public ResultCode GetTransferTaskErrorInfoCount(ServiceCtx context)
        {
            context.ResponseData.Write(0u);
            return ResultCode.Success;
        }

        [CommandCmif(104)]
        // GetTransferTaskErrorInfoUpdateNativeHandleHolder() -> object<INativeHandleHolder>
        public ResultCode GetTransferTaskErrorInfoUpdateNativeHandleHolder(ServiceCtx context)
        {
            MakeObject(context, new IOlscReadyHandleHolder(context));
            return ResultCode.Success;
        }

        [CommandCmif(1000)]
        // RequestPlayablePlatforms(buffer<u64, 5>) -> object<IAsyncPlayablePlatformRequest>
        public ResultCode RequestPlayablePlatforms(ServiceCtx context)
        {
            int applications = 1;
            if (context.Request.SendBuff.Count > 0 && context.Request.SendBuff[0].Size >= 8)
            {
                applications = (int)Math.Max(1, context.Request.SendBuff[0].Size / 8);
            }

            MakeObject(context, new IAsyncPlayablePlatformRequest(context, applications));
            return ResultCode.Success;
        }

        [CommandCmif(1001)]
        // RequestLatestVersionPlayablePlatforms(u64 application_id) -> object<IAsyncLatestVersionPlayablePlatformsRequest>
        public ResultCode RequestLatestVersionPlayablePlatforms(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            MakeObject(context, new IAsyncLatestVersionPlayablePlatformsRequest(context));
            return ResultCode.Success;
        }

        [CommandCmif(10000)]
        // GetOlscServiceForSystemService() -> object<nn::olsc::srv::IOlscServiceForSystemService>
        public ResultCode GetOlscServiceForSystemService(ServiceCtx context)
        {
            MakeObject(context, new IOlscServiceForSystemService(context));
            return ResultCode.Success;
        }
    }

    class IForbiddenSaveDataIndication : IpcService
    {
        [CommandCmif(0)]
        // Update()
        public ResultCode Update(ServiceCtx context)
        {
            return ResultCode.Success;
        }
    }

    class IRateLimiter : IpcService
    {
        [CommandCmif(100)]
        public ResultCode Command100(ServiceCtx context)
        {
            return ResultCode.Success;
        }
    }

    class IAsyncDataTransferPolicyRequest : IpcService
    {
        private readonly KEvent _event;

        public IAsyncDataTransferPolicyRequest(ServiceCtx context)
        {
            _event = new KEvent(context.Device.System.KernelContext);
            _event.ReadableEvent.Signal();
        }

        [CommandCmif(0)]
        // GetResult()
        public ResultCode GetResult(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // Cancel()
        public ResultCode Cancel(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(2)]
        // IsAvailable() -> b8
        public ResultCode IsAvailable(ServiceCtx context)
        {
            context.ResponseData.Write(true);
            return ResultCode.Success;
        }

        [CommandCmif(3)]
        // GetSystemEvent() -> handle<copy>
        public ResultCode GetSystemEvent(ServiceCtx context)
        {
            if (context.Process.HandleTable.GenerateHandle(_event.ReadableEvent, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeCopy(handle);
            return ResultCode.Success;
        }

        [CommandCmif(100)]
        // GetDataTransferPolicy() -> (u8 upload_policy, u8 download_policy)
        public ResultCode GetDataTransferPolicy(ServiceCtx context)
        {
            context.ResponseData.Write((byte)0);
            context.ResponseData.Write((byte)0);
            return ResultCode.Success;
        }
    }

    class IAsyncPlayablePlatformRequest : IpcService
    {
        private readonly KEvent _event;
        private readonly int _applications;

        public IAsyncPlayablePlatformRequest(ServiceCtx context, int applications)
        {
            _event = new KEvent(context.Device.System.KernelContext);
            _event.ReadableEvent.Signal();
            _applications = Math.Max(1, applications);
        }

        [CommandCmif(0)]
        // GetResult()
        public ResultCode GetResult(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // Cancel()
        public ResultCode Cancel(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(2)]
        // HasDone() -> b8
        public ResultCode HasDone(ServiceCtx context)
        {
            context.ResponseData.Write(true);
            return ResultCode.Success;
        }

        [CommandCmif(3)]
        // GetSystemEvent() -> handle<copy>
        public ResultCode GetSystemEvent(ServiceCtx context)
        {
            if (context.Process.HandleTable.GenerateHandle(_event.ReadableEvent, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeCopy(handle);
            return ResultCode.Success;
        }

        [CommandCmif(100)]
        // GetPlayablePlatforms(buffer<u32, 6>) -> u32 count
        public ResultCode GetPlayablePlatforms(ServiceCtx context)
        {
            int capacity = 0;
            ulong position = 0;
            if (context.Request.ReceiveBuff.Count > 0)
            {
                position = context.Request.ReceiveBuff[0].Position;
                capacity = (int)(context.Request.ReceiveBuff[0].Size / 4);
            }

            int count = Math.Min(capacity, _applications);
            for (int i = 0; i < count; i++)
            {
                context.Memory.Write(position + (ulong)i * 4, 1u);
            }

            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save data cloud: {count} playable platform entry(ies) returned (capacity {capacity})");
            context.ResponseData.Write((uint)count);
            return ResultCode.Success;
        }
    }

    class IAsyncLatestVersionPlayablePlatformsRequest : IpcService
    {
        private readonly KEvent _event;

        public IAsyncLatestVersionPlayablePlatformsRequest(ServiceCtx context)
        {
            _event = new KEvent(context.Device.System.KernelContext);
            _event.ReadableEvent.Signal();
        }

        [CommandCmif(0)]
        // GetResult()
        public ResultCode GetResult(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // Cancel()
        public ResultCode Cancel(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(2)]
        // HasDone() -> b8
        public ResultCode HasDone(ServiceCtx context)
        {
            context.ResponseData.Write(true);
            return ResultCode.Success;
        }

        [CommandCmif(3)]
        // GetSystemEvent() -> handle<copy>
        public ResultCode GetSystemEvent(ServiceCtx context)
        {
            if (context.Process.HandleTable.GenerateHandle(_event.ReadableEvent, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeCopy(handle);
            return ResultCode.Success;
        }

        [CommandCmif(100)]
        // GetPlayablePlatforms() -> u32
        public ResultCode GetPlayablePlatforms(ServiceCtx context)
        {
            context.ResponseData.Write(1u);
            return ResultCode.Success;
        }
    }

    class ITransferTaskListController : IpcService
    {
        private readonly ServiceCtx _context;
        private readonly OlscTransferQueue _queue;

        public ITransferTaskListController(ServiceCtx context, OlscTransferQueue queue)
        {
            _context = context;
            _queue = queue;
        }

        private static ulong ReadFilterAndTaskId(ServiceCtx context, out byte filter)
        {
            filter = context.RequestData.ReadByte();
            context.RequestData.ReadBytes(7);
            return context.RequestData.ReadUInt64();
        }

        private static int ReadOffset(ServiceCtx context, out byte filter)
        {
            filter = context.RequestData.ReadByte();
            context.RequestData.ReadBytes(3);
            return context.RequestData.ReadInt32();
        }

        [CommandCmif(5)]
        // GetTransferTaskEndEventNativeHandleHolder() -> object<INativeHandleHolder>
        public ResultCode GetTransferTaskEndEventNativeHandleHolder(ServiceCtx context)
        {
            MakeObject(context, new INativeHandleHolder(_context, _queue, false));
            return ResultCode.Success;
        }

        [CommandCmif(8)]
        // StopNextTransferTaskExecution() -> object<IStopperObject>
        public ResultCode StopNextTransferTaskExecution(ServiceCtx context)
        {
            _queue.HoldExecution(true);
            MakeObject(context, new IStopperObject(() => _queue.HoldExecution(false)));
            return ResultCode.Success;
        }

        [CommandCmif(9)]
        // GetTransferTaskStartEventNativeHandleHolder() -> object<INativeHandleHolder>
        public ResultCode GetTransferTaskStartEventNativeHandleHolder(ServiceCtx context)
        {
            MakeObject(context, new INativeHandleHolder(_context, _queue, true));
            return ResultCode.Success;
        }

        [CommandCmif(16)]
        // GetTransferTaskCount(u8 filter) -> u32
        public ResultCode GetTransferTaskCount(ServiceCtx context)
        {
            byte filter = context.RequestData.ReadByte();
            uint count = 0;
            foreach (OlscTransferTask task in _queue.Tasks())
            {
                if (OlscTransferQueue.MatchesFilter(task, filter))
                {
                    count++;
                }
            }

            context.ResponseData.Write(count);
            return ResultCode.Success;
        }

        [CommandCmif(17)]
        // GetTransferTaskInfo(u8 filter, u64 task_id) -> TransferTaskInfo
        public ResultCode GetTransferTaskInfo(ServiceCtx context)
        {
            ulong taskId = ReadFilterAndTaskId(context, out byte filter);
            foreach (OlscTransferTask task in _queue.Tasks())
            {
                if (task.Id == taskId && OlscTransferQueue.MatchesFilter(task, filter))
                {
                    context.ResponseData.Write(OlscTransferQueue.PackTaskInfo(task));
                    return ResultCode.Success;
                }
            }

            return OlscRuntime.Code(1102);
        }

        [CommandCmif(18)]
        // ListTransferTaskInfo(u8 filter, s32 offset, buffer<TransferTaskInfo, 6>) -> s32 count
        public ResultCode ListTransferTaskInfo(ServiceCtx context)
        {
            int offset = ReadOffset(context, out byte filter);
            List<OlscTransferTask> matching = [];
            foreach (OlscTransferTask task in _queue.Tasks())
            {
                if (OlscTransferQueue.MatchesFilter(task, filter))
                {
                    matching.Add(task);
                }
            }

            ulong position = context.Request.ReceiveBuff.Count > 0 ? context.Request.ReceiveBuff[0].Position : 0;
            ulong size = context.Request.ReceiveBuff.Count > 0 ? context.Request.ReceiveBuff[0].Size : 0;
            int capacity = (int)(size / 0x30);
            int written = 0;
            for (int i = Math.Max(offset, 0); i < matching.Count && written < capacity; i++, written++)
            {
                context.Memory.Write(position + (ulong)written * 0x30,
                    OlscTransferQueue.PackTaskInfo(matching[i]));
            }

            context.ResponseData.Write(written);
            return ResultCode.Success;
        }

        [CommandCmif(19)]
        // DeleteTransferTask(u8 filter, u64 task_id)
        public ResultCode DeleteTransferTask(ServiceCtx context)
        {
            ulong taskId = ReadFilterAndTaskId(context, out byte filter);
            foreach (OlscTransferTask task in _queue.Tasks())
            {
                if (task.Id == taskId && OlscTransferQueue.MatchesFilter(task, filter))
                {
                    _queue.Delete(taskId);
                }
            }

            return ResultCode.Success;
        }

        [CommandCmif(20)]
        // RaiseTransferTaskPriority(u8 filter, u64 task_id)
        public ResultCode RaiseTransferTaskPriority(ServiceCtx context)
        {
            ulong taskId = ReadFilterAndTaskId(context, out byte filter);
            foreach (OlscTransferTask task in _queue.Tasks())
            {
                if (task.Id == taskId && OlscTransferQueue.MatchesFilter(task, filter))
                {
                    _queue.Raise(taskId);
                }
            }

            return ResultCode.Success;
        }

        [CommandCmif(21)]
        // GetTransferTaskProgress(u8 filter, u64 task_id) -> bytes<0x18>
        public ResultCode GetTransferTaskProgress(ServiceCtx context)
        {
            ulong taskId = ReadFilterAndTaskId(context, out byte filter);
            (ulong Total, ulong Done, ulong Throughput)? progress = _queue.ProgressOf(taskId, filter);
            if (!progress.HasValue)
            {
                return OlscRuntime.Code(1102);
            }

            context.ResponseData.Write(progress.Value.Total);
            context.ResponseData.Write(progress.Value.Done);
            context.ResponseData.Write(progress.Value.Throughput);
            return ResultCode.Success;
        }

        [CommandCmif(22)]
        // GetTransferTaskLastResult(u8 filter, u64 task_id)
        public ResultCode GetTransferTaskLastResult(ServiceCtx context)
        {
            ulong taskId = ReadFilterAndTaskId(context, out byte filter);
            foreach (OlscTransferTask task in _queue.Tasks())
            {
                if (task.Id == taskId && OlscTransferQueue.MatchesFilter(task, filter) &&
                    task.LastResult != 0)
                {
                    return (ResultCode)task.LastResult;
                }
            }

            return ResultCode.Success;
        }

        [CommandCmif(23)]
        // SuspendTransferTask(u8 filter, u64 task_id)
        public ResultCode SuspendTransferTask(ServiceCtx context)
        {
            ReadFilterAndTaskId(context, out _);
            return ResultCode.Success;
        }

        [CommandCmif(24)]
        // GetCurrentTransferTaskInfo(u8 filter) -> TransferTaskInfo
        public ResultCode GetCurrentTransferTaskInfo(ServiceCtx context)
        {
            byte filter = context.RequestData.ReadByte();
            OlscTransferTask current = _queue.Current();
            if (current == null || !OlscTransferQueue.MatchesFilter(current, filter))
            {
                return OlscRuntime.Code(1103);
            }

            context.ResponseData.Write(OlscTransferQueue.PackTaskInfo(current));
            return ResultCode.Success;
        }

        [CommandCmif(25)]
        // FindTransferTaskInfo(TransferTaskQuery query) -> TransferTaskInfo
        public ResultCode FindTransferTaskInfo(ServiceCtx context)
        {
            ulong query0 = context.RequestData.ReadUInt64();
            ulong query1 = context.RequestData.ReadUInt64();
            ulong query2 = context.RequestData.ReadUInt64();
            ulong query3 = context.RequestData.ReadUInt64();
            byte filter = (byte)query0;
            byte[] userBytes = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(userBytes.AsSpan(0), query1);
            BinaryPrimitives.WriteUInt64LittleEndian(userBytes.AsSpan(8), query2);
            string uid = OlscRuntime.UidString(new LibHac.Fs.UserId(userBytes));
            foreach (OlscTransferTask task in _queue.Tasks())
            {
                if (string.Equals(task.User, uid, StringComparison.OrdinalIgnoreCase) &&
                    task.ApplicationId == query3 &&
                    OlscTransferQueue.MatchesFilter(task, filter))
                {
                    context.ResponseData.Write(OlscTransferQueue.PackTaskInfo(task));
                    return ResultCode.Success;
                }
            }

            return OlscRuntime.Code(1102);
        }
    }

    class INativeHandleHolder : IpcService, IDisposable
    {
        private readonly KEvent _event;
        private readonly OlscTransferQueue _queue;
        private readonly OlscEventSink _sink;

        public INativeHandleHolder(ServiceCtx context, OlscTransferQueue queue, bool start)
        {
            _event = new KEvent(context.Device.System.KernelContext);
            _queue = queue;
            _sink = new OlscEventSink(() =>
            {
                try
                {
                    _event.ReadableEvent.Signal();
                }
                catch (Exception)
                {
                }
            });

            if (start)
            {
                _queue.AddStartEvent(_sink);
            }
            else
            {
                _queue.AddEndEvent(_sink);
            }
        }

        [CommandCmif(0)]
        // GetNativeHandle() -> handle<copy>
        public ResultCode GetNativeHandle(ServiceCtx context)
        {
            if (context.Process.HandleTable.GenerateHandle(_event.ReadableEvent, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeCopy(handle);
            return ResultCode.Success;
        }

        public void Dispose()
        {
            _sink.Detach();
            _queue.RemoveStartEvent(_sink);
            _queue.RemoveEndEvent(_sink);
        }
    }

    class IStopperObject : IpcService, IDisposable
    {
        private Action _release;

        public IStopperObject(Action release)
        {
            _release = release;
        }

        public void Dispose()
        {
            Action release = _release;
            _release = null;
            release?.Invoke();
        }
    }

    class IOlscReadyHandleHolder : IpcService
    {
        private readonly KEvent _event;

        public IOlscReadyHandleHolder(ServiceCtx context)
        {
            _event = new KEvent(context.Device.System.KernelContext);
            _event.ReadableEvent.Signal();
        }

        [CommandCmif(0)]
        // GetNativeHandle() -> handle<copy>
        public ResultCode GetNativeHandle(ServiceCtx context)
        {
            if (context.Process.HandleTable.GenerateHandle(_event.ReadableEvent, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeCopy(handle);
            return ResultCode.Success;
        }
    }

    class IOlscCacheUpdateHandleHolder : IpcService, IDisposable
    {
        private readonly KEvent _event;
        private readonly IDisposable _registration;

        public IOlscCacheUpdateHandleHolder(ServiceCtx context, string uid, bool cached)
        {
            _event = new KEvent(context.Device.System.KernelContext);
            _registration = OlscRuntime.RegisterCacheSignal(ArchiveCache.EntryKey(uid, 0), () =>
            {
                try
                {
                    _event.ReadableEvent.Signal();
                }
                catch (Exception)
                {
                }
            });

            if (cached)
            {
                _event.ReadableEvent.Signal();
            }
        }

        [CommandCmif(0)]
        // GetNativeHandle() -> handle<copy>
        public ResultCode GetNativeHandle(ServiceCtx context)
        {
            if (context.Process.HandleTable.GenerateHandle(_event.ReadableEvent, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeCopy(handle);
            return ResultCode.Success;
        }

        public void Dispose()
        {
            _registration.Dispose();
        }
    }

    class IRemoteStorageController : IpcService
    {
        private readonly ServiceCtx _context;
        private readonly OlscTransferQueue _queue;
        private readonly UserId _userId;
        private readonly string _uid;

        public IRemoteStorageController(ServiceCtx context, OlscTransferQueue queue, UserId userId)
        {
            _context = context;
            _queue = queue;
            _userId = userId;
            _uid = userId.IsNull ? string.Empty : userId.ToString();
            OlscRuntime.Ensure();
            ArchiveCache.Instance.Refresh(_uid);
        }

        private static ulong ReadTrailingU64(ServiceCtx context)
        {
            long length = context.RequestData.BaseStream.Length;
            if (length < 8)
            {
                return 0;
            }

            context.RequestData.BaseStream.Seek(length - 8, SeekOrigin.Begin);
            return context.RequestData.ReadUInt64();
        }

        private ResultCode CreateCacheUpdateTask(ServiceCtx context)
        {
            MakeObject(context, new IOlscAsyncResult(context, _ =>
            {
                if (ArchiveCache.Instance.RefreshNow(_uid))
                {
                    _queue.Repair(_uid);
                }

                OlscRuntime.SignalCacheUpdated(ArchiveCache.EntryKey(_uid, 0));
                return Task.FromResult(ResultCode.Success);
            }));

            return ResultCode.Success;
        }

        [CommandCmif(0)]
        // RegisterUploadTask(nn::ncm::ApplicationId) -> u64 task_id
        public ResultCode RegisterUploadTaskForApplication(ServiceCtx context)
        {
            ulong applicationId = context.RequestData.ReadUInt64();
            context.ResponseData.Write(_queue.RegisterUpload(_uid, applicationId, false));
            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // RegisterDownloadTask(u64 archive_id) -> u64 task_id
        public ResultCode RegisterDownloadTask(ServiceCtx context)
        {
            ulong archiveId = context.RequestData.ReadUInt64();
            ulong? taskId = _queue.RegisterDownload(_uid, archiveId);
            if (!taskId.HasValue)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: download of archive {archiveId} refused, archive is not in the cache");
                return OlscRuntime.CodeDesc(OlscResultDescription.SaveDataBackupInfoCacheNotFound);
            }

            context.ResponseData.Write(taskId.Value);
            return ResultCode.Success;
        }

        [CommandCmif(7)]
        // CreateSaveDataArchiveCacheUpdationTask() -> object<IAsyncResult>
        public ResultCode CreateSaveDataArchiveCacheUpdationTask(ServiceCtx context)
        {
            return CreateCacheUpdateTask(context);
        }

        [CommandCmif(8)]
        // CreateSaveDataArchiveCacheUpdationForSpecifiedApplicationTask(u64 application_id) -> object<IAsyncResult>
        public ResultCode CreateSaveDataArchiveCacheUpdationForSpecifiedApplicationTask(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            return CreateCacheUpdateTask(context);
        }

        [CommandCmif(12)]
        // RegisterUploadTask(u8 rank, bool flag, u64 application_id) -> u64 task_id
        public ResultCode RegisterUploadTask(ServiceCtx context)
        {
            byte rank = context.RequestData.ReadByte();
            bool flag = context.RequestData.ReadBoolean();
            context.RequestData.ReadBytes(6);
            ulong applicationId = context.RequestData.ReadUInt64();
            context.ResponseData.Write(_queue.RegisterUpload(_uid, applicationId, flag, rank));
            return ResultCode.Success;
        }

        [CommandCmif(13)]
        // CreateRegisterNotificationTokenTask() -> object<IAsyncResult>
        public ResultCode CreateRegisterNotificationTokenTask(ServiceCtx context)
        {
            MakeObject(context, new IOlscAsyncResult(context, _ => Task.FromResult(ResultCode.Success)));
            return ResultCode.Success;
        }

        [CommandCmif(14)]
        // GetDataNewnessByApplicationId(u64 application_id) -> u8
        public ResultCode GetDataNewnessByApplicationId(ServiceCtx context)
        {
            ulong applicationId = context.RequestData.ReadUInt64();
            byte newness = _queue.Newness(_uid, applicationId);
            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save data cloud: newness of {applicationId:x16} is {newness}");
            context.ResponseData.Write(newness);
            return ResultCode.Success;
        }

        [CommandCmif(17)]
        // ListDataInfo(s32 count, s32 offset) -> (s32 count, buffer<DataInfo, 6>)
        public ResultCode ListDataInfo(ServiceCtx context)
        {
            context.RequestData.ReadInt32();
            context.RequestData.ReadInt32();
            context.ResponseData.Write(0);
            return ResultCode.Success;
        }

        [CommandCmif(18)]
        // GetDataInfoV1(u64 application_id) -> bytes<0x30>
        public ResultCode GetDataInfoV1(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            context.ResponseData.Write(new byte[0x30]);
            return OlscRuntime.CodeDesc(OlscResultDescription.SaveDataBackupInfoCacheNotFound);
        }

        [CommandCmif(22)]
        // GetSecondarySave(u64 application_id) -> (bool, u64[3])
        public ResultCode GetSecondarySave(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            context.ResponseData.Write(new byte[0x20]);
            return ResultCode.Success;
        }

        [CommandCmif(26)]
        // ListDataInfoV2(s32 count, s32 offset) -> (s32 count, buffer<DataInfo, 6>)
        public ResultCode ListDataInfoV2(ServiceCtx context)
        {
            int count = context.RequestData.ReadInt32();
            int offset = context.RequestData.ReadInt32();
            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(_uid);
            if (archives == null || offset < 0 || count <= 0)
            {
                context.ResponseData.Write(0);
                return ResultCode.Success;
            }

            List<ArchiveInfo> listed = OlscModels.LatestPerApplication(archives);
            ulong position = context.Request.ReceiveBuff.Count > 0 ? context.Request.ReceiveBuff[0].Position : 0;
            ulong size = context.Request.ReceiveBuff.Count > 0 ? context.Request.ReceiveBuff[0].Size : 0;
            int capacity = (int)(size / OlscModels.DataInfoSize);
            int wanted = Math.Min(count, capacity);
            int written = 0;
            for (int i = offset; i < listed.Count && written < wanted; i++, written++)
            {
                context.Memory.Write(position + (ulong)written * OlscModels.DataInfoSize,
                    OlscModels.PackDataInfo(listed[i]));
            }

            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save data cloud: {written} of {listed.Count} title(s) listed for count {count} offset {offset}");
            context.ResponseData.Write(written);
            return ResultCode.Success;
        }

        [CommandCmif(27)]
        // GetDataInfoV2(u64 application_id) -> bytes<0x38>
        public ResultCode GetDataInfo(ServiceCtx context)
        {
            ulong applicationId = context.RequestData.ReadUInt64();
            ArchiveCache.Instance.Refresh(_uid);
            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(_uid);
            ArchiveInfo archive = archives != null
                ? OlscModels.LatestFor(archives, applicationId)
                : null;
            if (archive == null)
            {
                Logger.Info?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: no archive cached for {applicationId:x16}");
                context.ResponseData.Write(new byte[OlscModels.DataInfoSize]);
                return OlscRuntime.CodeDesc(OlscResultDescription.SaveDataBackupInfoCacheNotFound);
            }

            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save data cloud: archive {archive.Id} of {applicationId:x16}, {archive.DataSize} bytes");
            context.ResponseData.Write(OlscModels.PackDataInfo(archive));
            return ResultCode.Success;
        }

        private static ResultCode ZeroReply(ServiceCtx context)
        {
            context.ResponseData.Write(new byte[0x40]);
            return ResultCode.Success;
        }

        [CommandCmif(3)]
        // GetSaveDataArchiveCount() -> u32 count
        public ResultCode GetSaveDataArchiveCount(ServiceCtx context)
        {
            List<ArchiveInfo> archives = ArchiveCache.Instance.Get(_uid);
            uint count = archives != null ? (uint)OlscModels.LatestPerApplication(archives).Count : 0u;
            Logger.Info?.Print(LogClass.ServiceOlsc, $"save data cloud: {count} title(s) in the archive cache");
            context.ResponseData.Write(count);
            return ResultCode.Success;
        }

        [CommandCmif(6)]
        // ClearDataInfoCache()
        public ResultCode ClearDataInfoCache(ServiceCtx context) => ResultCode.Success;

        [CommandCmif(9)]
        // DeleteDataInfoCache()
        public ResultCode DeleteDataInfoCache(ServiceCtx context) => ResultCode.Success;

        [CommandCmif(10)]
        // GetDataNewness()
        public ResultCode GetDataNewness(ServiceCtx context)
        {
            ulong applicationId = ReadTrailingU64(context);
            byte newness = applicationId != 0 ? _queue.Newness(_uid, applicationId) : (byte)0;
            context.ResponseData.Write(newness);
            return ResultCode.Success;
        }

        [CommandCmif(11)]
        // RequestDeleteDataAsync() -> object<IAsyncResult>
        public ResultCode RequestDeleteDataAsync(ServiceCtx context)
        {
            MakeObject(context, new IOlscAsyncResult(context, _ => Task.FromResult(ResultCode.Success)));
            return ResultCode.Success;
        }

        [CommandCmif(15)]
        // RegisterUploadSaveDataTransferTaskForAutonomyRegistration() -> u64 task_id
        public ResultCode RegisterUploadSaveDataTransferTaskForAutonomyRegistration(ServiceCtx context)
        {
            ulong applicationId = ReadTrailingU64(context);
            context.ResponseData.Write(_queue.RegisterUpload(_uid, applicationId, false));
            return ResultCode.Success;
        }

        [CommandCmif(16)]
        // RequestCleanupToDeleteSaveDataArchiveAsync() -> object<IAsyncResult>
        public ResultCode RequestCleanupToDeleteSaveDataArchiveAsync(ServiceCtx context)
        {
            MakeObject(context, new IOlscAsyncResult(context, _ => Task.FromResult(ResultCode.Success)));
            return ResultCode.Success;
        }

        [CommandCmif(19)]
        // GetDataInfoCacheUpdateNativeHandleHolder() -> object<INativeHandleHolder>
        public ResultCode GetDataInfoCacheUpdateNativeHandleHolder(ServiceCtx context)
        {
            MakeObject(context, new IOlscCacheUpdateHandleHolder(context, _uid, ArchiveCache.Instance.Get(_uid) != null));
            return ResultCode.Success;
        }

        [CommandCmif(20)]
        // RequestUpdateSaveDataBackupInfoCacheAsync() -> object<IAsyncResult>
        public ResultCode RequestUpdateSaveDataBackupInfoCacheAsync(ServiceCtx context)
        {
            MakeObject(context, new IOlscAsyncResult(context, _ =>
            {
                ArchiveCache.Instance.RefreshNow(_uid, 3);
                OlscRuntime.SignalCacheUpdated(ArchiveCache.EntryKey(_uid, 3));
                return Task.FromResult(ResultCode.Success);
            }));
            return ResultCode.Success;
        }

        [CommandCmif(21)]
        // ListLoadedDataInfo(s32 count, s32 offset) -> s32 count
        public ResultCode ListLoadedDataInfo(ServiceCtx context)
        {
            if (context.RequestData.BaseStream.Length >= 8)
            {
                context.RequestData.ReadInt32();
                context.RequestData.ReadInt32();
            }

            context.ResponseData.Write(0);
            return ResultCode.Success;
        }

        [CommandCmif(23)]
        // ApplyLoadedData()
        public ResultCode ApplyLoadedData(ServiceCtx context) => ZeroReply(context);

        [CommandCmif(24)]
        // DeleteLoadedData()
        public ResultCode DeleteLoadedData(ServiceCtx context) => ZeroReply(context);

        [CommandCmif(25)]
        // RegisterDownloadSaveDataTransferTaskForAutonomyRegistration() -> u64 task_id
        public ResultCode RegisterDownloadSaveDataTransferTaskForAutonomyRegistration(ServiceCtx context)
        {
            ulong archiveId = ReadTrailingU64(context);
            ulong? taskId = _queue.RegisterDownload(_uid, archiveId);
            if (!taskId.HasValue)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.SaveDataBackupInfoCacheNotFound);
            }

            context.ResponseData.Write(taskId.Value);
            return ResultCode.Success;
        }

        [CommandCmif(28)]
        // Unknown28()
        public ResultCode Unknown28(ServiceCtx context) => ZeroReply(context);

        [CommandCmif(29)]
        // Unknown29()
        public ResultCode Unknown29(ServiceCtx context) => ZeroReply(context);

        [CommandCmif(800)]
        // RequestPlayablePlatforms(buffer<u64, 5>) -> object<IAsyncPlayablePlatformRequest>
        public ResultCode RequestPlayablePlatforms(ServiceCtx context)
        {
            int applications = 1;
            if (context.Request.SendBuff.Count > 0 && context.Request.SendBuff[0].Size >= 8)
            {
                applications = (int)Math.Max(1, context.Request.SendBuff[0].Size / 8);
            }

            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save data cloud: playable platforms of {applications} application(s) requested");
            MakeObject(context, new IAsyncPlayablePlatformRequest(context, applications));
            return ResultCode.Success;
        }

        [CommandCmif(900)]
        // SetLoadedDataMissing()
        public ResultCode SetLoadedDataMissing(ServiceCtx context) => ZeroReply(context);

        [CommandCmif(901)]
        // Unknown901()
        public ResultCode Unknown901(ServiceCtx context) => ZeroReply(context);
    }

    class IDaemonController : IpcService
    {
        private readonly ServiceCtx _context;
        private readonly OlscTransferQueue _queue;
        private readonly DaemonSettings _settings;

        public IDaemonController(ServiceCtx context, OlscTransferQueue queue)
        {
            _context = context;
            _queue = queue;
            _settings = queue.Settings();
        }

        private static void ReadBoolAndUser(ServiceCtx context, out bool enabled, out UserId userId)
        {
            enabled = context.RequestData.ReadBoolean();
            context.RequestData.ReadBytes(7);
            userId = context.RequestData.ReadStruct<UserId>();
        }

        [CommandCmif(0)]
        // GetApplicationAutoTransferSetting(nn::account::Uid, u64 application_id) -> bool
        public ResultCode GetApplicationAutoTransferSetting(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            ulong applicationId = context.RequestData.ReadUInt64();
            context.ResponseData.Write(_settings.ApplicationAutoTransfer(userId.ToString(), applicationId));
            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // SetApplicationAutoTransferSetting(bool, nn::account::Uid, u64 application_id)
        public ResultCode SetApplicationAutoTransferSetting(ServiceCtx context)
        {
            ReadBoolAndUser(context, out bool enabled, out UserId userId);
            ulong applicationId = context.RequestData.ReadUInt64();
            string uid = userId.ToString();
            _settings.SetApplicationAutoTransfer(uid, applicationId, enabled);
            if (!enabled)
            {
                _queue.RemoveQueued(uid, applicationId, 0);
                _queue.RemoveQueued(uid, applicationId, 1);
            }

            return ResultCode.Success;
        }

        [CommandCmif(2)]
        // GetGlobalAutoUploadSetting(nn::account::Uid) -> bool
        public ResultCode GetGlobalAutoUploadSetting(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            context.ResponseData.Write(_settings.GlobalAutoUpload(userId.ToString()));
            return ResultCode.Success;
        }

        [CommandCmif(3)]
        // SetGlobalAutoUploadSetting(bool, nn::account::Uid)
        public ResultCode SetGlobalAutoUploadSetting(ServiceCtx context)
        {
            ReadBoolAndUser(context, out bool enabled, out UserId userId);
            string uid = userId.ToString();
            _settings.SetGlobalAutoUpload(uid, enabled);
            if (!enabled)
            {
                _queue.RemoveQueued(uid, null, 0);
            }

            return ResultCode.Success;
        }

        [CommandCmif(4)]
        // RunTransferTaskAutonomyRegistration(nn::account::Uid, u64 application_id)
        public ResultCode RunTransferTaskAutonomyRegistration(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            context.RequestData.ReadUInt64();
            _queue.MakeDue(userId.ToString());
            return ResultCode.Success;
        }

        [CommandCmif(5)]
        // GetGlobalAutoDownloadSetting(nn::account::Uid) -> bool
        public ResultCode GetGlobalAutoDownloadSetting(ServiceCtx context)
        {
            UserId userId = context.RequestData.ReadStruct<UserId>();
            context.ResponseData.Write(_settings.GlobalAutoDownload(userId.ToString()));
            return ResultCode.Success;
        }

        [CommandCmif(6)]
        // SetGlobalAutoDownloadSetting(bool, nn::account::Uid)
        public ResultCode SetGlobalAutoDownloadSetting(ServiceCtx context)
        {
            ReadBoolAndUser(context, out bool enabled, out UserId userId);
            string uid = userId.ToString();
            _settings.SetGlobalAutoDownload(uid, enabled);
            if (!enabled)
            {
                _queue.RemoveQueued(uid, null, 1);
            }

            return ResultCode.Success;
        }

        [CommandCmif(10)]
        // CreateForbiddenSaveDataInidication(u64 application_id) -> object<IForbiddenSaveDataIndication>
        public ResultCode CreateForbiddenSaveDataInidication(ServiceCtx context)
        {
            context.RequestData.ReadUInt64();
            MakeObject(context, new IForbiddenSaveDataIndication());
            return ResultCode.Success;
        }

        [CommandCmif(11)]
        // StopAutonomyTaskExecution() -> object<IStopperObject>
        public ResultCode StopAutonomyTaskExecution(ServiceCtx context)
        {
            _queue.HoldAutonomy(true);
            MakeObject(context, new IStopperObject(() => _queue.HoldAutonomy(false)));
            return ResultCode.Success;
        }

        [CommandCmif(13)]
        // Unknown13() -> (object<IRateLimiter>, object<IRateLimiter>)
        public ResultCode Unknown13(ServiceCtx context)
        {
            MakeObject(context, new IRateLimiter());
            MakeObject(context, new IRateLimiter());
            return ResultCode.Success;
        }

        [CommandCmif(12)]
        // GetAutonomyTaskStatus(nn::account::Uid) -> u8
        public ResultCode GetAutonomyTaskStatus(ServiceCtx context)
        {
            context.RequestData.ReadStruct<UserId>();
            context.ResponseData.Write((byte)0);
            return ResultCode.Success;
        }
    }
}
