using LibHac.Common;
using LibHac.Fs.Fsa;
using LibHac.FsSystem;
using LibHac.Ncm;
using LibHac.Tools.FsSystem;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.FileSystem;
using Ryujinx.HLE.Loaders.Processes.Extensions;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Path = System.IO.Path;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    internal static class OlscRuntime
    {
        private static readonly object _lock = new();
        private static readonly List<(string Key, Action Signal)> _cacheSignals = [];
        private static DaemonSettings _settings;
        private static string _configuredNand = string.Empty;

        public static IDisposable RegisterCacheSignal(string key, Action signal)
        {
            (string, Action) entry = (key, signal);
            lock (_lock)
            {
                _cacheSignals.Add(entry);
            }

            return new CacheSignalRegistration(entry);
        }

        public static void SignalCacheUpdated(string key)
        {
            List<Action> signals = [];
            lock (_lock)
            {
                foreach ((string entryKey, Action signal) in _cacheSignals)
                {
                    if (entryKey == key)
                    {
                        signals.Add(signal);
                    }
                }
            }

            foreach (Action signal in signals)
            {
                try
                {
                    signal();
                }
                catch (Exception)
                {
                }
            }
        }

        private sealed class CacheSignalRegistration : IDisposable
        {
            private (string Key, Action Signal)? _entry;

            public CacheSignalRegistration((string Key, Action Signal) entry)
            {
                _entry = entry;
            }

            public void Dispose()
            {
                (string Key, Action Signal)? entry = _entry;
                _entry = null;
                if (!entry.HasValue)
                {
                    return;
                }

                lock (_lock)
                {
                    _cacheSignals.Remove(entry.Value);
                }
            }
        }

        public static void Ensure()
        {
            string nand = VirtualFileSystem.GetNandPath();
            lock (_lock)
            {
                if (string.Equals(_configuredNand, nand, StringComparison.Ordinal))
                {
                    return;
                }

                _configuredNand = nand;
                string directory = Path.Combine(nand, "system", "openpak");
                _settings = null;
                ArchiveCache.Instance.SetStore(Path.Combine(directory, "olsc-archives.json"));
                ArchiveCache.Instance.Fetcher = OlscRest.FetchArchives;
                ArchiveCache.Instance.Updated = (uid, datatype) =>
                    SignalCacheUpdated(ArchiveCache.EntryKey(uid, datatype));
            }
        }

        public static DaemonSettings Settings()
        {
            Ensure();
            lock (_lock)
            {
                _settings ??= new DaemonSettings(
                    Path.Combine(_configuredNand, "system", "openpak", "olsc-settings.json"));
                return _settings;
            }
        }

        public static int OlscDescription(ResultCode code)
        {
            return ((int)code & 0x3FFFFF) >> 9;
        }

        public static uint Raw(OlscResultDescription description)
        {
            return ((uint)description << 9) | 179u;
        }

        public static uint Raw(uint description)
        {
            return (description << 9) | 179u;
        }

        public static ResultCode CodeDesc(OlscResultDescription description)
        {
            return (ResultCode)Raw(description);
        }

        public static ResultCode Code(uint description)
        {
            return (ResultCode)Raw(description);
        }

        public static ResultCode FromTransferError(TransferError error)
        {
            return Code((uint)error);
        }

        public static string UidString(LibHac.Fs.UserId userId)
        {
            return userId.Id.High.ToString("x16") + userId.Id.Low.ToString("x16");
        }
    }

    internal enum OlscResultDescription : uint
    {
        Success = 0,
        Unavailable = 10,
        NullArgument = 100,
        NotInitialized = 101,
        NoErrorInfo = 1000,
        SaveDataBackupInfoCacheNotFound = 1200,
        SaveDataBackupInfoCacheNoLinkedAccount = 1210,
    }
}
