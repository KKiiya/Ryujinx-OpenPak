using Ryujinx.Graphics.GAL;
using Ryujinx.Graphics.Gpu.Image;
using Ryujinx.Graphics.Gpu.Memory;
using Ryujinx.Graphics.Texture;
using Ryujinx.Memory.Range;
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Ryujinx.Graphics.Gpu
{
    /// <summary>
    /// GPU image presentation window.
    /// </summary>
    public class Window
    {
        private readonly GpuContext _context;

        /// <summary>
        /// Texture presented on the window.
        /// </summary>
        private readonly struct PresentationTexture
        {
            /// <summary>
            /// Texture cache where the texture might be located.
            /// </summary>
            public TextureCache Cache { get; }

            /// <summary>
            /// Texture information.
            /// </summary>
            public TextureInfo Info { get; }

            /// <summary>
            /// Physical memory locations where the texture data is located.
            /// </summary>
            public MultiRange Range { get; }

            /// <summary>
            /// Texture crop region.
            /// </summary>
            public ImageCrop Crop { get; }

            /// <summary>
            /// Texture acquire callback.
            /// </summary>
            public Action<GpuContext, object> AcquireCallback { get; }

            /// <summary>
            /// Texture release callback.
            /// </summary>
            public Action<object> ReleaseCallback { get; }

            /// <summary>
            /// User defined object, passed to the various callbacks.
            /// </summary>
            public object UserObj { get; }

            /// <summary>
            /// Indicates if the texture keeps its scale when its data is read back often.
            /// </summary>
            public bool KeepScale { get; }

            /// <summary>
            /// Creates a new instance of the presentation texture.
            /// </summary>
            /// <param name="cache">Texture cache used to look for the texture to be presented</param>
            /// <param name="info">Information of the texture to be presented</param>
            /// <param name="range">Physical memory locations where the texture data is located</param>
            /// <param name="crop">Texture crop region</param>
            /// <param name="acquireCallback">Texture acquire callback</param>
            /// <param name="releaseCallback">Texture release callback</param>
            /// <param name="userObj">User defined object passed to the release callback, can be used to identify the texture</param>
            /// <param name="keepScale">Indicates if the texture keeps its scale when its data is read back often</param>
            public PresentationTexture(
                TextureCache cache,
                TextureInfo info,
                MultiRange range,
                ImageCrop crop,
                Action<GpuContext, object> acquireCallback,
                Action<object> releaseCallback,
                object userObj,
                bool keepScale = false)
            {
                Cache = cache;
                Info = info;
                Range = range;
                Crop = crop;
                AcquireCallback = acquireCallback;
                ReleaseCallback = releaseCallback;
                UserObj = userObj;
                KeepScale = keepScale;
            }
        }

        private readonly ConcurrentQueue<PresentationTexture> _frameQueue;

        // [OpenPak, HOME Menu work] The picture of the overlay applet (notifications of the system),
        // laid over each frame until the next one comes (its buffer is held until then).
        private PresentationTexture? _overlay;
        private readonly object _overlayLock = new();
        private volatile bool _overlayRemoved;

        // [OpenPak] The notification of the emulator: its picture (RGBA, straight alpha), made a
        // texture on the next frame, and its place (parts of the picture).
        private byte[] _notificationPixels;
        private int _notificationPixelsWidth, _notificationPixelsHeight;
        private ITexture _notificationTexture;
        private volatile bool _notificationVisible;
        private float _notificationX, _notificationY, _notificationWidth, _notificationHeight;
        private readonly object _notificationLock = new();

        private int _framesAvailable;

        public bool IsFrameAvailable => _framesAvailable != 0;

        /// <summary>
        /// Creates a new instance of the GPU presentation window.
        /// </summary>
        /// <param name="context">GPU emulation context</param>
        public Window(GpuContext context)
        {
            _context = context;

            _frameQueue = new ConcurrentQueue<PresentationTexture>();
        }

        /// <summary>
        /// Enqueues a frame for presentation.
        /// This method is thread safe and can be called from any thread.
        /// When the texture is presented and not needed anymore, the release callback is called.
        /// It's an error to modify the texture after calling this method, before the release callback is called.
        /// </summary>
        /// <param name="pid">Process ID of the process that owns the texture pointed to by <paramref name="address"/></param>
        /// <param name="address">CPU virtual address of the texture data</param>
        /// <param name="width">Texture width</param>
        /// <param name="height">Texture height</param>
        /// <param name="stride">Texture stride for linear texture, should be zero otherwise</param>
        /// <param name="isLinear">Indicates if the texture is linear, normally false</param>
        /// <param name="gobBlocksInY">GOB blocks in the Y direction, for block linear textures</param>
        /// <param name="format">Texture format</param>
        /// <param name="bytesPerPixel">Texture format bytes per pixel (must match the format)</param>
        /// <param name="crop">Texture crop region</param>
        /// <param name="acquireCallback">Texture acquire callback</param>
        /// <param name="releaseCallback">Texture release callback</param>
        /// <param name="userObj">User defined object passed to the release callback</param>
        /// <param name="keepScale">Indicates if the texture keeps its scale when its data is read back often</param>
        /// <exception cref="ArgumentException">Thrown when <paramref name="pid"/> is invalid</exception>
        /// <returns>True if the frame was added to the queue, false otherwise</returns>
        public bool EnqueueFrameThreadSafe(
            ulong pid,
            ulong address,
            int width,
            int height,
            int stride,
            bool isLinear,
            int gobBlocksInY,
            Format format,
            byte bytesPerPixel,
            ImageCrop crop,
            Action<GpuContext, object> acquireCallback,
            Action<object> releaseCallback,
            object userObj,
            bool keepScale = false)
        {
            if (!_context.PhysicalMemoryRegistry.TryGetValue(pid, out PhysicalMemory physicalMemory))
            {
                return false;
            }

            FormatInfo formatInfo = new(format, 1, 1, bytesPerPixel, 4);

            TextureInfo info = new(
                0UL,
                width,
                height,
                1,
                1,
                1,
                1,
                stride,
                isLinear,
                gobBlocksInY,
                1,
                1,
                Target.Texture2D,
                formatInfo);

            int size = SizeCalculator.GetBlockLinearTextureSize(
                width,
                height,
                1,
                1,
                1,
                1,
                1,
                bytesPerPixel,
                gobBlocksInY,
                1,
                1).TotalSize;

            MultiRange range = new(address, (ulong)size);

            _frameQueue.Enqueue(new PresentationTexture(
                physicalMemory.TextureCache,
                info,
                range,
                crop,
                acquireCallback,
                releaseCallback,
                userObj,
                keepScale));

            return true;
        }

        /// <summary>
        /// [OpenPak, HOME Menu work] The new picture of the overlay applet, laid over the frames
        /// from now on; the one before goes back to the applet.
        /// </summary>
        public bool SetOverlayThreadSafe(
            ulong pid,
            ulong address,
            int width,
            int height,
            int gobBlocksInY,
            Format format,
            byte bytesPerPixel,
            Action<object> releaseCallback,
            object userObj)
        {
            if (!_context.PhysicalMemoryRegistry.TryGetValue(pid, out PhysicalMemory physicalMemory))
            {
                return false;
            }

            FormatInfo formatInfo = new(format, 1, 1, bytesPerPixel, 4);

            TextureInfo info = new(0UL, width, height, 1, 1, 1, 1, 0, false, gobBlocksInY, 1, 1, Target.Texture2D, formatInfo);

            int size = SizeCalculator.GetBlockLinearTextureSize(width, height, 1, 1, 1, 1, 1, bytesPerPixel, gobBlocksInY, 1, 1).TotalSize;

            PresentationTexture overlay = new(physicalMemory.TextureCache, info, new MultiRange(address, (ulong)size), default, null, releaseCallback, userObj);
            PresentationTexture? previous;

            lock (_overlayLock)
            {
                previous = _overlay;
                _overlay = overlay;
            }

            previous?.ReleaseCallback(previous.Value.UserObj);

            return true;
        }

        /// <summary>
        /// [OpenPak] Nothing is laid over the frames any more, the program that drew it is over.
        /// </summary>
        public void ClearOverlayThreadSafe()
        {
            PresentationTexture? previous;

            lock (_overlayLock)
            {
                previous = _overlay;
                _overlay = null;
                _overlayRemoved = true;
            }

            previous?.ReleaseCallback(previous.Value.UserObj);
        }

        /// <summary>[OpenPak] The picture of the notification of the emulator (RGBA, straight alpha).</summary>
        public void SetNotificationPicture(byte[] rgba, int width, int height)
        {
            lock (_notificationLock)
            {
                _notificationPixels = rgba;
                _notificationPixelsWidth = width;
                _notificationPixelsHeight = height;
            }
        }

        /// <summary>[OpenPak] Where the notification is (parts of the picture), or hidden.</summary>
        public void SetNotificationPlace(bool visible, float x, float y, float width, float height)
        {
            lock (_notificationLock)
            {
                _notificationX = x;
                _notificationY = y;
                _notificationWidth = width;
                _notificationHeight = height;
                _notificationVisible = visible;
            }
        }

        private void SetNotification()
        {
            byte[] pixels;
            int width, height;
            float x, y, w, h;
            bool visible;

            lock (_notificationLock)
            {
                pixels = _notificationPixels;
                width = _notificationPixelsWidth;
                height = _notificationPixelsHeight;
                _notificationPixels = null;
                (x, y, w, h, visible) = (_notificationX, _notificationY, _notificationWidth, _notificationHeight, _notificationVisible);
            }

            if (pixels != null)
            {
                _notificationTexture?.Release();

                TextureCreateInfo info = new(width, height, 1, 1, 1, 1, 1, 4, Format.R8G8B8A8Unorm, DepthStencilMode.Depth, Target.Texture2D,
                    SwizzleComponent.Red, SwizzleComponent.Green, SwizzleComponent.Blue, SwizzleComponent.Alpha);

                _notificationTexture = _context.Renderer.CreateTexture(info);
                _notificationTexture.SetData(Ryujinx.Common.Memory.MemoryOwner<byte>.RentCopy(pixels));
            }

            _context.Renderer.Window.SetNotification(visible ? _notificationTexture : null, x, y, w, h);
        }

        private void SetOverlay()
        {
            PresentationTexture? overlay;

            lock (_overlayLock)
            {
                overlay = _overlay;
            }

            if (overlay is not { } pt)
            {
                if (_overlayRemoved)
                {
                    _overlayRemoved = false;
                    _context.Renderer.Window.SetOverlay(null);
                }

                return;
            }

            try
            {
                Image.Texture texture = pt.Cache.FindOrCreateTexture(null, TextureSearchFlags.WithUpscale, pt.Info, 0, range: pt.Range);

                texture.SynchronizeMemory();

                _context.Renderer.Window.SetOverlay(texture.HostTexture);
            }
            catch (Exception e)
            {
                Ryujinx.Common.Logging.Logger.Warning?.Print(Ryujinx.Common.Logging.LogClass.Gpu, $"[overlay] not laid over the frame: {e.Message}");

                lock (_overlayLock)
                {
                    _overlay = null;
                }

                _context.Renderer.Window.SetOverlay(null);
            }
        }

        /// <summary>
        /// Presents a texture on the queue.
        /// If the queue is empty, then no texture is presented.
        /// </summary>
        /// <param name="swapBuffersCallback">Callback method to call when a new texture should be presented on the screen</param>
        public void Present(Action swapBuffersCallback)
        {
            _context.AdvanceSequence();

            if (_frameQueue.TryDequeue(out PresentationTexture pt))
            {
                pt.AcquireCallback(_context, pt.UserObj);

                Image.Texture texture = pt.Cache.FindOrCreateTexture(null, TextureSearchFlags.WithUpscale, pt.Info, 0, range: pt.Range);

                if (pt.KeepScale)
                {
                    texture.Group.Storage.KeepScale = true;
                }

                pt.Cache.Tick();

                texture.SynchronizeMemory();

                ImageCrop crop = new(
                    (int)(pt.Crop.Left * texture.ScaleFactor),
                    (int)MathF.Ceiling(pt.Crop.Right * texture.ScaleFactor),
                    (int)(pt.Crop.Top * texture.ScaleFactor),
                    (int)MathF.Ceiling(pt.Crop.Bottom * texture.ScaleFactor),
                    pt.Crop.FlipX,
                    pt.Crop.FlipY,
                    pt.Crop.IsStretched,
                    pt.Crop.AspectRatioX,
                    pt.Crop.AspectRatioY);

                if (texture.Info.Width > pt.Info.Width || texture.Info.Height > pt.Info.Height)
                {
                    int top = crop.Top;
                    int bottom = crop.Bottom;
                    int left = crop.Left;
                    int right = crop.Right;

                    if (top == 0 && bottom == 0)
                    {
                        bottom = Math.Min(texture.Info.Height, pt.Info.Height);
                    }

                    if (left == 0 && right == 0)
                    {
                        right = Math.Min(texture.Info.Width, pt.Info.Width);
                    }

                    crop = new ImageCrop(left, right, top, bottom, crop.FlipX, crop.FlipY, crop.IsStretched, crop.AspectRatioX, crop.AspectRatioY);
                }

                SetOverlay();
                SetNotification();

                _context.Renderer.Window.Present(texture.HostTexture, crop, swapBuffersCallback);

                pt.ReleaseCallback(pt.UserObj);
            }
        }

        /// <summary>
        /// Indicate that a frame on the queue is ready to be acquired.
        /// </summary>
        public void SignalFrameReady()
        {
            Interlocked.Increment(ref _framesAvailable);
        }

        /// <summary>
        /// Determine if any frames are available, and decrement the available count if there are.
        /// </summary>
        /// <returns>True if a frame is available, false otherwise</returns>
        public bool ConsumeFrameAvailable()
        {
            if (Interlocked.CompareExchange(ref _framesAvailable, 0, 0) != 0)
            {
                Interlocked.Decrement(ref _framesAvailable);

                return true;
            }

            return false;
        }
    }
}
