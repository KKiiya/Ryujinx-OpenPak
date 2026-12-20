using Ryujinx.Graphics.GAL.Multithreading.Model;
using Ryujinx.Graphics.GAL.Multithreading.Resources;

namespace Ryujinx.Graphics.GAL.Multithreading.Commands.Texture
{
    struct TextureCopyToSliceBatchCommand : IGALCommand, IGALCommand<TextureCopyToSliceBatchCommand>
    {
        public readonly CommandType CommandType => CommandType.TextureCopyToSliceBatch;
        private TableRef<ThreadedTexture> _texture;
        private TableRef<ThreadedTexture> _destination;
        private SpanRef<TextureCopySlice> _slices;

        public void Set(TableRef<ThreadedTexture> texture, TableRef<ThreadedTexture> destination, SpanRef<TextureCopySlice> slices)
        {
            _texture = texture;
            _destination = destination;
            _slices = slices;
        }

        public static void Run(ref TextureCopyToSliceBatchCommand command, ThreadedRenderer threaded, IRenderer renderer)
        {
            ThreadedTexture source = command._texture.Get(threaded);

            source.Base.CopyTo(command._destination.Get(threaded).Base, command._slices.Get(threaded));
            command._slices.Dispose(threaded);
        }
    }
}
