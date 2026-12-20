using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Silk.NET.Vulkan;
using System;
using System.Collections.Generic;
using System.IO;

namespace Ryujinx.Graphics.Vulkan
{
    /// <summary>
    /// A Vulkan pipeline cache shared by the programs of one application.
    /// </summary>
    sealed class VulkanPipelineCache : IDisposable
    {
        private readonly VulkanRenderer _gd;
        private readonly string _path;
        private bool _dirty;
        private bool _disposed;

        public readonly object SyncRoot = new();
        public PipelineCache Handle { get; private set; }

        public VulkanPipelineCache(VulkanRenderer gd, string path)
        {
            _gd = gd;
            _path = path;

            byte[] initialData = null;

            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    if (File.Exists(path))
                    {
                        initialData = File.ReadAllBytes(path);
                    }
                }
                catch (Exception e)
                {
                    Logger.Warning?.Print(LogClass.Gpu, $"Failed to read the pipeline cache \"{path}\": {e.Message}");
                }
            }

            try
            {
                Handle = CreateCache(initialData);

                if (!string.IsNullOrEmpty(path))
                {
                    nuint driverDataSize = 0;

                    unsafe
                    {
                        _gd.Api.GetPipelineCacheData(_gd.Device, Handle, ref driverDataSize, null);
                    }

                    // [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    // Logger.Info?.Print(LogClass.Gpu, $"[OpenPak][perf] Vulkan pipeline cache \"{path}\": input {(initialData?.Length ?? 0)} bytes, driver reports {driverDataSize} bytes.");
                }
            }
            catch (Exception e) when (initialData is { Length: > 0 })
            {
                Logger.Warning?.Print(LogClass.Gpu, $"Ignoring the incompatible pipeline cache \"{path}\": {e.Message}");

                try
                {
                    File.Delete(path);
                }
                catch
                {
                }

                Handle = CreateCache(null);
            }
        }

        private unsafe PipelineCache CreateCache(byte[] initialData)
        {
            PipelineCacheCreateInfo createInfo = new()
            {
                SType = StructureType.PipelineCacheCreateInfo,
            };

            PipelineCache cache;

            if (initialData is { Length: > 0 })
            {
                fixed (byte* data = initialData)
                {
                    createInfo.InitialDataSize = (nuint)initialData.Length;
                    createInfo.PInitialData = data;
                    _gd.Api.CreatePipelineCache(_gd.Device, in createInfo, null, out cache).ThrowOnError();
                }
            }
            else
            {
                _gd.Api.CreatePipelineCache(_gd.Device, in createInfo, null, out cache).ThrowOnError();
            }

            return cache;
        }

        public void MarkDirty()
        {
            _dirty = true;
        }

        public void Save()
        {
            lock (SyncRoot)
            {
                if (_disposed || !_dirty || string.IsNullOrEmpty(_path))
                {
                    return;
                }

                try
                {
                    nuint size = 0;
                    Result result;

                    unsafe
                    {
                        result = _gd.Api.GetPipelineCacheData(_gd.Device, Handle, ref size, null);
                    }

                    if (result != Result.Success || size == 0)
                    {
                        return;
                    }

                    byte[] data = new byte[(int)size];

                    unsafe
                    {
                        fixed (byte* ptr = data)
                        {
                            result = _gd.Api.GetPipelineCacheData(_gd.Device, Handle, ref size, ptr);
                        }
                    }

                    if (result != Result.Success || size == 0)
                    {
                        return;
                    }

                    string directory = Path.GetDirectoryName(_path);

                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    string temporaryPath = _path + ".tmp";
                    File.WriteAllBytes(temporaryPath, data.AsSpan(0, (int)size).ToArray());
                    File.Move(temporaryPath, _path, overwrite: true);

                    _dirty = false;

                    Logger.Info?.Print(LogClass.Gpu, $"Saved {size} bytes of Vulkan pipeline cache to \"{_path}\".");
                }
                catch (Exception e)
                {
                    Logger.Warning?.Print(LogClass.Gpu, $"Failed to save the Vulkan pipeline cache: {e.Message}");
                }
            }
        }

        public void Dispose()
        {
            lock (SyncRoot)
            {
                if (_disposed)
                {
                    return;
                }

                Save();

                unsafe
                {
                    _gd.Api.DestroyPipelineCache(_gd.Device, Handle, null);
                }

                Handle = default;
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// Keeps one persistent Vulkan pipeline cache per application shader cache directory.
    /// </summary>
    sealed class VulkanPipelineCacheManager : IDisposable
    {
        private readonly VulkanRenderer _gd;
        private readonly Dictionary<string, VulkanPipelineCache> _caches = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();
        private bool _disposed;

        public VulkanPipelineCacheManager(VulkanRenderer gd)
        {
            _gd = gd;
        }

        public VulkanPipelineCache Get(string tag)
        {
            tag ??= string.Empty;

            lock (_lock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(VulkanPipelineCacheManager));
                }

                if (_caches.TryGetValue(tag, out VulkanPipelineCache cache))
                {
                    return cache;
                }

                string path = null;

                if (!string.IsNullOrEmpty(tag))
                {
                    path = Path.Combine(AppDataManager.GamesDirPath, tag.ToLowerInvariant(), "cache", "shader", "pipeline.cache");
                }

                cache = new VulkanPipelineCache(_gd, path);
                _caches[tag] = cache;

                return cache;
            }
        }

        public void Flush(string tag)
        {
            if (string.IsNullOrEmpty(tag))
            {
                return;
            }

            VulkanPipelineCache cache;

            lock (_lock)
            {
                if (_disposed || !_caches.TryGetValue(tag.ToLowerInvariant(), out cache))
                {
                    return;
                }
            }

            cache.Save();
        }

        public void Dispose()
        {
            List<VulkanPipelineCache> caches;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                caches = new List<VulkanPipelineCache>(_caches.Values);
                _caches.Clear();
            }

            foreach (VulkanPipelineCache cache in caches)
            {
                cache.Dispose();
            }
        }
    }
}
