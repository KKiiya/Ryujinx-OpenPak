using Ryujinx.Graphics.GAL;
using System;
using System.Buffers;

namespace Ryujinx.Graphics.Gpu.Image
{
    /// <summary>
    /// Collects consecutive slice copies between the same pair of textures into one command.
    /// </summary>
    sealed class TextureCopyBatch : IDisposable
    {
        private const int MaxSlicesPerCommand = 256;

        private TextureCopySlice[] _slices;
        private int _count;
        private long _bytes;
        private ITexture _source;
        private ITexture _destination;

        public TextureCopyBatch()
        {
            _slices = ArrayPool<TextureCopySlice>.Shared.Rent(MaxSlicesPerCommand);
        }

        public void Add(ITexture source, ITexture destination, int srcLayer, int dstLayer, int srcLevel, int dstLevel, long bytes)
        {
            if (_count > 0 && (_source != source || _destination != destination))
            {
                Flush();
            }

            _source = source;
            _destination = destination;
            _slices[_count++] = new TextureCopySlice(srcLayer, dstLayer, srcLevel, dstLevel);
            _bytes += bytes;

            if (_count >= MaxSlicesPerCommand)
            {
                Flush();
            }
        }

        public void Flush()
        {
            if (_count == 0)
            {
                return;
            }

            Ryujinx.Common.Diagnostics.RuntimeDiagnostics.RecordTextureCopyBatch(_count);
            Ryujinx.Common.Diagnostics.RuntimeDiagnostics.RecordTextureCopyBytes(_bytes);

            if (_count == 1)
            {
                TextureCopySlice slice = _slices[0];

                _source.CopyTo(_destination, slice.SourceLayer, slice.DestinationLayer, slice.SourceLevel, slice.DestinationLevel);
            }
            else
            {
                _source.CopyTo(_destination, _slices.AsSpan(0, _count));
            }

            _count = 0;
            _bytes = 0;
            _source = null;
            _destination = null;
        }

        public void Dispose()
        {
            TextureCopySlice[] slices = _slices;

            if (slices != null)
            {
                _slices = null;
                ArrayPool<TextureCopySlice>.Shared.Return(slices);
            }
        }
    }
}
