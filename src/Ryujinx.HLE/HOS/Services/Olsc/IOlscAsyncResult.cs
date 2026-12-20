using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Ipc;
using Ryujinx.HLE.HOS.Kernel.Threading;
using Ryujinx.Horizon.Common;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    class IOlscAsyncResult : IpcService, IDisposable
    {
        private readonly KEvent _event;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();
        protected readonly Func<byte[]> _progress;
        private bool _done;
        private bool _detached;
        private ResultCode _result = OlscRuntime.CodeDesc(OlscResultDescription.Success);
        protected byte[] _value = [];

        public IOlscAsyncResult(ServiceCtx context, Func<CancellationToken, Task<ResultCode>> work)
            : this(context, work, null)
        {
        }

        protected IOlscAsyncResult(
            ServiceCtx context,
            Func<CancellationToken, Task<ResultCode>> work,
            Func<byte[]> progress)
            : this(context, async token =>
            {
                ResultCode result = await work(token);
                return (result, Array.Empty<byte>());
            }, progress)
        {
        }

        public IOlscAsyncResult(
            ServiceCtx context,
            Func<CancellationToken, Task<(ResultCode Result, byte[] Value)>> work,
            Func<byte[]> progress)
        {
            _event = new KEvent(context.Device.System.KernelContext);
            _progress = progress;

            _ = Task.Run(async () =>
            {
                ResultCode result;
                byte[] value = [];
                try
                {
                    (result, value) = await work(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    result = OlscRuntime.Code(0);
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc, $"olsc: async work failed ({ex.Message})");
                    result = OlscRuntime.Code(9000);
                }

                lock (_lock)
                {
                    if (_done)
                    {
                        return;
                    }

                    _result = result;
                    _value = value ?? [];
                    _done = true;
                }

                if (!_detached)
                {
                    _event.ReadableEvent.Signal();
                }
            });
        }

        protected bool IsDone
        {
            get
            {
                lock (_lock)
                {
                    return _done;
                }
            }
        }

        protected ResultCode TaskResult
        {
            get
            {
                lock (_lock)
                {
                    return _result;
                }
            }
        }

        [CommandCmif(0)]
        // Get()
        public ResultCode Get(ServiceCtx context)
        {
            lock (_lock)
            {
                return _done ? _result : OlscRuntime.Code(101);
            }
        }

        [CommandCmif(1)]
        // Cancel()
        public ResultCode Cancel(ServiceCtx context)
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            bool signal = false;
            lock (_lock)
            {
                if (!_done)
                {
                    _done = true;
                    _result = OlscRuntime.Code(0);
                    signal = true;
                }
            }

            if (signal && !_detached)
            {
                _event.ReadableEvent.Signal();
            }

            return ResultCode.Success;
        }

        [CommandCmif(2)]
        // HasDone() -> b8
        public ResultCode HasDone(ServiceCtx context)
        {
            context.ResponseData.Write(IsDone);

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

        public virtual void Dispose()
        {
            _detached = true;
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _cts.Dispose();
        }
    }

    class IAsyncListDownloadableSaveDataBackupInfo : IOlscAsyncResult
    {
        private const int BackupInfoSize = OlscModels.BackupInfoSize;

        public IAsyncListDownloadableSaveDataBackupInfo(
            ServiceCtx context,
            Func<CancellationToken, Task<(ResultCode Result, byte[] Value)>> work)
            : base(context, work, null)
        {
        }

        [CommandCmif(100)]
        // GetListSize() -> u32
        public ResultCode GetListSize(ServiceCtx context)
        {
            if (!IsDone || TaskResult != ResultCode.Success)
            {
                return OlscRuntime.Code(101);
            }

            context.ResponseData.Write((uint)(_value.Length / BackupInfoSize));

            return ResultCode.Success;
        }

        [CommandCmif(101)]
        // GetListData(s32 offset, buffer<bytes, 6>) -> u32 count
        public ResultCode GetListData(ServiceCtx context)
        {
            if (!IsDone || TaskResult != ResultCode.Success)
            {
                return OlscRuntime.Code(101);
            }

            int offset = context.RequestData.ReadInt32();
            if (offset < 0)
            {
                return OlscRuntime.CodeDesc(OlscResultDescription.NullArgument);
            }

            int count = _value.Length / BackupInfoSize;
            int start = Math.Min(offset, count);
            ulong position = context.Request.ReceiveBuff.Count > 0 ? context.Request.ReceiveBuff[0].Position : 0;
            ulong size = context.Request.ReceiveBuff.Count > 0 ? context.Request.ReceiveBuff[0].Size : 0;
            int copied = (int)Math.Min(count - start, (long)(size / BackupInfoSize));
            if (copied > 0)
            {
                byte[] slice = new byte[copied * BackupInfoSize];
                Buffer.BlockCopy(_value, start * BackupInfoSize, slice, 0, slice.Length);
                context.Memory.Write(position, slice);
            }

            context.ResponseData.Write((uint)copied);

            return ResultCode.Success;
        }
    }

    class IAsyncTransferSaveDataBackup : IOlscAsyncResult
    {
        public IAsyncTransferSaveDataBackup(
            ServiceCtx context,
            Func<CancellationToken, Task<ResultCode>> work,
            Func<byte[]> progress) : base(context, work, progress)
        {
        }

        [CommandCmif(100)]
        // GetProgress() -> bytes<0x30>
        public ResultCode GetProgress(ServiceCtx context)
        {
            context.ResponseData.Write(_progress?.Invoke() ?? new byte[0x30]);

            return ResultCode.Success;
        }
    }
}
