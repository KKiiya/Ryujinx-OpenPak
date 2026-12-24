using Ryujinx.HLE.HOS.Kernel.Memory;
using System.Runtime.CompilerServices;

namespace Ryujinx.HLE.HOS.Services.Am.AppletAE
{
    class IStorage : IpcService
    {
        public bool IsReadOnly { get; private set; }
        public byte[] Data { get; private set; }

        public IStorage(byte[] data, bool isReadOnly = false)
        {
            IsReadOnly = isReadOnly;
            Data = data;
        }

        // The shared memory behind the data of a handle storage. Only the data goes through the channels
        // of an applet: the program that gets it finds the memory again from it.
        private static readonly ConditionalWeakTable<byte[], KTransferMemory> _memories = new();

        /// <summary>
        /// Keeps the shared memory of a handle storage, until <see cref="ReleaseMemory"/>.
        /// </summary>
        public static void KeepMemory(byte[] data, KTransferMemory memory)
        {
            memory.IncrementReferenceCount();
            _memories.Add(data, memory);
        }

        public static void ReleaseMemory(byte[] data)
        {
            if (_memories.TryGetValue(data, out KTransferMemory memory) && _memories.Remove(data))
            {
                memory.DecrementReferenceCount();
            }
        }

        [CommandCmif(0)]
        // Open() -> object<nn::am::service::IStorageAccessor>
        public ResultCode Open(ServiceCtx context)
        {
            MakeObject(context, new IStorageAccessor(this));

            return ResultCode.Success;
        }

        [CommandCmif(1)] // 2.0.0+
        // OpenTransferStorage() -> object<nn::am::service::ITransferStorageAccessor>
        public ResultCode OpenTransferStorage(ServiceCtx context)
        {
            if (!_memories.TryGetValue(Data, out KTransferMemory memory))
            {
                // A storage of plain data. The software keyboard tries this first on everything it gets, and
                // stops with any other error.
                return ResultCode.OpenedAsWrongType;
            }

            MakeObject(context, new ITransferStorageAccessor(memory));

            return ResultCode.Success;
        }
    }
}
