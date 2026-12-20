using Ryujinx.Common;
using Ryujinx.Graphics.GAL;
using System;
using System.Runtime.InteropServices;

namespace Ryujinx.Graphics.Gpu.Engine.Threed
{
    /// <summary>
    /// Holds inline index buffer state.
    /// The inline index buffer data is sent to the GPU through the command buffer.
    /// </summary>
    struct IbStreamer
    {
        private const int InitialBufferCapacity = 512;
        private const int RingSize = 16 * 1024 * 1024;
        private const int RingAlignment = 4096;

        private BufferHandle _inlineIndexBuffer;
        private int _inlineIndexCount;
        private int _currentOffset;
        private int _nextOffset;
        private uint[] _buffer;

        /// <summary>
        /// Indicates if any index buffer data has been pushed.
        /// </summary>
        public readonly bool HasInlineIndexData => _inlineIndexCount != 0;

        /// <summary>
        /// Total numbers of indices that have been pushed.
        /// </summary>
        public readonly int InlineIndexCount => _inlineIndexCount;

        /// <summary>
        /// Byte offset in the inline index buffer for the draw that was just prepared.
        /// </summary>
        public readonly int InlineIndexOffset => _currentOffset;

        /// <summary>
        /// Gets the handle for the host buffer currently holding the inline index buffer data.
        /// </summary>
        /// <returns>Host buffer handle</returns>
        public readonly BufferHandle GetInlineIndexBuffer()
        {
            return _inlineIndexBuffer;
        }

        /// <summary>
        /// Gets the number of elements on the current inline index buffer,
        /// while also resetting it to zero for the next draw.
        /// </summary>
        /// <param name="renderer">Host renderer</param>
        /// <returns>Inline index buffer count</returns>
        public int GetAndResetInlineIndexCount(IRenderer renderer)
        {
            UpdateRemaining(renderer);
            int temp = _inlineIndexCount;
            _inlineIndexCount = 0;
            return temp;
        }

        /// <summary>
        /// Pushes four 8-bit index buffer elements.
        /// </summary>
        /// <param name="argument">Method call argument</param>
        public void VbElementU8(int argument)
        {
            byte i0 = (byte)argument;
            byte i1 = (byte)(argument >> 8);
            byte i2 = (byte)(argument >> 16);
            byte i3 = (byte)(argument >> 24);

            int offset = _inlineIndexCount;

            PushData(offset, i0);
            PushData(offset + 1, i1);
            PushData(offset + 2, i2);
            PushData(offset + 3, i3);

            _inlineIndexCount += 4;
        }

        /// <summary>
        /// Pushes two 16-bit index buffer elements.
        /// </summary>
        /// <param name="argument">Method call argument</param>
        public void VbElementU16(int argument)
        {
            ushort i0 = (ushort)argument;
            ushort i1 = (ushort)(argument >> 16);

            int offset = _inlineIndexCount;

            PushData(offset, i0);
            PushData(offset + 1, i1);

            _inlineIndexCount += 2;
        }

        /// <summary>
        /// Pushes one 32-bit index buffer element.
        /// </summary>
        /// <param name="argument">Method call argument</param>
        public void VbElementU32(int argument)
        {
            uint i0 = (uint)argument;

            int offset = _inlineIndexCount++;

            PushData(offset, i0);
        }

        /// <summary>
        /// Pushes a 32-bit value to the index buffer.
        /// </summary>
        /// <param name="offset">Offset where the data should be written, in 32-bit words</param>
        /// <param name="value">Index value to be written</param>
        private void PushData(int offset, uint value)
        {
            uint[] buffer = _buffer;

            if (buffer == null || (uint)offset >= (uint)buffer.Length)
            {
                int newLength = Math.Max(InitialBufferCapacity, BitUtils.AlignUp(offset + 1, InitialBufferCapacity));
                Array.Resize(ref _buffer, newLength);
                buffer = _buffer;
            }

            buffer[offset] = value;
        }

        /// <summary>
        /// Makes sure that any pending data is submitted to the GPU before the index buffer is used.
        /// </summary>
        /// <param name="renderer">Host renderer</param>
        private void UpdateRemaining(IRenderer renderer)
        {
            int count = _inlineIndexCount;
            if (count == 0)
            {
                _currentOffset = 0;
                return;
            }

            int length = count * sizeof(uint);
            int offset = BitUtils.AlignUp(_nextOffset, RingAlignment);

            if (offset + length > RingSize)
            {
                offset = 0;
            }

            BufferHandle buffer = GetInlineIndexBuffer(renderer);
            renderer.SetBufferData(buffer, offset, MemoryMarshal.Cast<uint, byte>(_buffer.AsSpan(0, count)));

            _currentOffset = offset;
            _nextOffset = offset + length;
        }

        /// <summary>
        /// Gets the handle of the buffer that holds inline index data.
        /// </summary>
        /// <param name="renderer">Host renderer</param>
        /// <returns>Buffer handle</returns>
        private BufferHandle GetInlineIndexBuffer(IRenderer renderer)
        {
            if (_inlineIndexBuffer == BufferHandle.Null)
            {
                _inlineIndexBuffer = renderer.CreateBuffer(RingSize, BufferAccess.HostMemory);
            }

            return _inlineIndexBuffer;
        }
    }
}
