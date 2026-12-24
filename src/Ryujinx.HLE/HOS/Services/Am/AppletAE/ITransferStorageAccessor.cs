using Ryujinx.HLE.HOS.Ipc;
using Ryujinx.HLE.HOS.Kernel.Memory;
using Ryujinx.Horizon.Common;
using System;

namespace Ryujinx.HLE.HOS.Services.Am.AppletAE
{
    class ITransferStorageAccessor : IpcService
    {
        private readonly KTransferMemory _memory;

        public ITransferStorageAccessor(KTransferMemory memory)
        {
            _memory = memory;
        }

        [CommandCmif(0)]
        // GetSize() -> u64
        public ResultCode GetSize(ServiceCtx context)
        {
            context.ResponseData.Write(_memory.Size);

            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // GetHandle() -> (u64, handle<copy>)
        public ResultCode GetHandle(ServiceCtx context)
        {
            if (context.Process.HandleTable.GenerateHandle(_memory, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeCopy(handle);
            context.ResponseData.Write(_memory.Size);

            return ResultCode.Success;
        }
    }
}
