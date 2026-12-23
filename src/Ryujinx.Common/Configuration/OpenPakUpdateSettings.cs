using System;
using System.IO;

namespace Ryujinx.Common.Configuration
{
    /// <summary>The GitHub release channel an OpenPak build follows.</summary>
    public enum OpenPakUpdateChannel
    {
        Stable,
        Nightly,
    }

    /// <summary>
    /// Persisted manual override of the OpenPak update channel. When no override has been
    /// saved, a nightly build follows nightlies and a stable build follows stable releases.
    /// </summary>
    public static class OpenPakUpdateSettings
    {
        private const string FileName = "openpak_update_channel.txt";
        private static readonly object _lock = new();
        private static bool _loaded;
        private static OpenPakUpdateChannel? _override;

        private static string FilePath => Path.Combine(AppDataManager.BaseDirPath ?? ".", FileName);

        public static OpenPakUpdateChannel BuildChannel =>
            Ryujinx.Common.ReleaseInformation.IsNightlyBuild
                ? OpenPakUpdateChannel.Nightly
                : OpenPakUpdateChannel.Stable;

        public static OpenPakUpdateChannel? Override
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    return _override;
                }
            }
        }

        public static OpenPakUpdateChannel EffectiveChannel => Override ?? BuildChannel;

        public static void SetChannel(OpenPakUpdateChannel channel)
        {
            lock (_lock)
            {
                _loaded = true;
                _override = channel;

                try
                {
                    string directory = Path.GetDirectoryName(FilePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    string value = channel == OpenPakUpdateChannel.Nightly ? "nightly" : "stable";
                    File.WriteAllText(FilePath, value);
                }
                catch
                {
                }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            _override = null;

            try
            {
                if (!File.Exists(FilePath))
                {
                    return;
                }

                string value = File.ReadAllText(FilePath).Trim();

                if (value.Equals("nightly", StringComparison.OrdinalIgnoreCase))
                {
                    _override = OpenPakUpdateChannel.Nightly;
                }
                else if (value.Equals("stable", StringComparison.OrdinalIgnoreCase))
                {
                    _override = OpenPakUpdateChannel.Stable;
                }
            }
            catch
            {
                _override = null;
            }
        }
    }
}
