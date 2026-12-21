using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using System;
using System.IO;

namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// [OpenPak] Whether the pre-launch warning about network settings that prevent online play
    /// is shown. Persisted as a small flag file next to the other per-user OpenPak state.
    /// Enabled by default; the player can choose "Don't show again" on the warning.
    /// </summary>
    public static class OpenPakNetworkWarning
    {
        private const string FlagFileName = "openpak_network_warning_off";

        private static string FlagPath => Path.Combine(AppDataManager.BaseDirPath, FlagFileName);

        private static bool? _cached;

        public static bool Enabled
        {
            get
            {
                if (_cached is null)
                {
                    try
                    {
                        _cached = !File.Exists(FlagPath);
                    }
                    catch
                    {
                        _cached = true;
                    }
                }

                return _cached.Value;
            }
            set
            {
                _cached = value;

                try
                {
                    if (value)
                    {
                        if (File.Exists(FlagPath))
                        {
                            File.Delete(FlagPath);
                        }
                    }
                    else
                    {
                        File.WriteAllText(FlagPath, "1");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] could not persist network warning setting: {ex.Message}");
                }
            }
        }
    }
}
