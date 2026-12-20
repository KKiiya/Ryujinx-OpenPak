using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using System;
using System.IO;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Common
{
    public static class OpenPakCacheSync
    {
        private static string SkipFilePath => Path.Combine(AppDataManager.BaseDirPath, "openpak_cache_skip.txt");

        public static bool IsSkipped(string idString)
        {
            try
            {
                if (File.Exists(SkipFilePath))
                {
                    foreach (string line in File.ReadAllLines(SkipFilePath))
                    {
                        if (string.Equals(line.Trim(), idString, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] cache skip read failed: {ex.Message}");
            }

            return false;
        }

        public static void MarkSkipped(string idString)
        {
            try
            {
                File.AppendAllText(SkipFilePath, idString + Environment.NewLine);
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] cache skip persist failed: {ex.Message}");
            }
        }

        public static string ShaderInstallPath(ApplicationData app)
            => Path.Combine(AppDataManager.GamesDirPath, app.IdString, "cache", "shader");

        public static Task<long> ShaderAvailableAsync(ApplicationData app)
        {
            return Task.FromResult(0L);
        }

        public static Task<string> DownloadAndInstallShaderAsync(ApplicationData app)
        {
            return Task.FromResult<string>(null);
        }
    }
}
