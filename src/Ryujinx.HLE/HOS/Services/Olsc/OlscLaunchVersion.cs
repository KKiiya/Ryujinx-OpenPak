using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.Ncm;
using LibHac.Tools.FsSystem;
using Ryujinx.Common.Configuration;
using Ryujinx.HLE.FileSystem;
using Ryujinx.HLE.Loaders.Processes;
using Ryujinx.HLE.Loaders.Processes.Extensions;
using Ryujinx.HLE.Utilities;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    internal static class OlscLaunchVersion
    {
        private static readonly ConcurrentDictionary<ulong, uint> _cache = new();

        public static void Remember(Switch device, ulong applicationId)
        {
            uint version = Find(device, applicationId);
            if (version != 0)
            {
                _cache[applicationId] = version;
            }
        }

        public static uint Query(Switch device, ulong applicationId)
        {
            if (_cache.TryGetValue(applicationId, out uint remembered) && remembered != 0)
            {
                return remembered;
            }

            uint version = Find(device, applicationId);
            if (version != 0)
            {
                _cache[applicationId] = version;
                return version;
            }

            return _cache.TryGetValue(applicationId, out uint cached) ? cached : 0;
        }

        public static uint Query(VirtualFileSystem fileSystem, ulong applicationId)
        {
            if (_cache.TryGetValue(applicationId, out uint remembered) && remembered != 0)
            {
                return remembered;
            }

            uint version = FindWithoutActive(fileSystem, applicationId, IntegrityCheckLevel.None);
            if (version != 0)
            {
                _cache[applicationId] = version;
                return version;
            }

            return _cache.TryGetValue(applicationId, out uint cached) ? cached : 0;
        }

        private static uint Find(Switch device, ulong applicationId)
        {
            ProcessResult active = device.Processes.ActiveApplication;
            if (active != null && (active.ProgramId == applicationId ||
                (active.ProgramId & ~0x1FFFUL) == applicationId))
            {
                uint parsed = FromDisplay(active.DisplayVersion);
                if (parsed != 0)
                {
                    return parsed;
                }
            }

            return FindWithoutActive(device.FileSystem, applicationId, device.System.FsIntegrityCheckLevel);
        }

        private static uint FindWithoutActive(VirtualFileSystem fileSystem, ulong applicationId, IntegrityCheckLevel integrityCheckLevel)
        {
            if (fileSystem == null)
            {
                return 0;
            }

            HomeMenuTitle title = HomeMenuLibrary.Find(applicationId);
            if (title != null)
            {
                if (!string.IsNullOrEmpty(title.UpdatePath))
                {
                    uint updated = FromUpdate(fileSystem, applicationId, title.UpdatePath, integrityCheckLevel);
                    if (updated != 0)
                    {
                        return updated;
                    }
                }

                if (title.Nacp != null && title.Nacp.Length >= 0x3070)
                {
                    string text = System.Text.Encoding.ASCII.GetString(title.Nacp, 0x3060, 0x10).TrimEnd('\0');
                    uint parsed = FromDisplay(text);
                    if (parsed != 0)
                    {
                        return parsed;
                    }
                }
            }

            string metadataPath = System.IO.Path.Combine(
                AppDataManager.GamesDirPath, applicationId.ToString("x16"), "updates.json");
            if (File.Exists(metadataPath))
            {
                try
                {
                    using JsonDocument document = JsonDocument.Parse(File.ReadAllText(metadataPath));
                    if (document.RootElement.TryGetProperty("Selected", out JsonElement selected) &&
                        selected.ValueKind == JsonValueKind.String)
                    {
                        uint updated = FromUpdate(fileSystem, applicationId, selected.GetString(), integrityCheckLevel);
                        if (updated != 0)
                        {
                            return updated;
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            return 0;
        }

        private static uint FromUpdate(VirtualFileSystem fileSystem, ulong applicationId, string path, IntegrityCheckLevel integrityCheckLevel)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    return 0;
                }

                using IFileSystem pfs = PartitionFileSystemUtils.OpenApplicationFileSystem(path, fileSystem);
                System.Collections.Generic.Dictionary<ulong, ContentMetaData> content =
                    pfs.GetContentData(ContentMetaType.Patch, fileSystem, integrityCheckLevel);
                foreach ((ulong id, ContentMetaData meta) in content)
                {
                    if ((id & ~0x1FFFUL) == applicationId)
                    {
                        return (uint)(meta.Version.Version >> 16);
                    }
                }
            }
            catch (Exception)
            {
            }

            return 0;
        }

        public static uint FromDisplay(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0;
            }

            string value = text.Trim();
            if (value.Length > 1 && (value[0] == 'v' || value[0] == 'V'))
            {
                value = value[1..];
            }

            int dot = value.IndexOf('.');
            string major = dot < 0 ? value : value[..dot];
            return uint.TryParse(major, NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed)
                ? parsed
                : 0;
        }
    }
}
