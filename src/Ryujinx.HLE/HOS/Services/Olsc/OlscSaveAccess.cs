using LibHac;
using LibHac.Common;
using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.Fs.Shim;
using LibHac.FsSystem;
using LibHac.Ncm;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.FileSystem;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Path = System.IO.Path;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    public static class OlscSaveAccess
    {
        public static LibHac.Fs.UserId ParseUserId(string uid)
        {
            if (string.IsNullOrEmpty(uid) || uid.Length != 32)
            {
                return LibHac.Fs.UserId.InvalidId;
            }

            foreach (char c in uid)
            {
                if (!char.IsAsciiHexDigit(c))
                {
                    return LibHac.Fs.UserId.InvalidId;
                }
            }

            ulong high = ulong.Parse(uid.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            ulong low = ulong.Parse(uid.AsSpan(16), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new LibHac.Fs.UserId(high, low);
        }

        public static string SaveRoot(ulong saveDataId)
        {
            return Path.Combine(VirtualFileSystem.GetNandPath(), "user", "save", saveDataId.ToString("x16"));
        }

        public static string CommittedSaveDirectory(ulong saveDataId)
        {
            string root = SaveRoot(saveDataId);
            string committed = Path.Combine(root, "0");
            if (Directory.Exists(committed))
            {
                return committed;
            }

            string working = Path.Combine(root, "1");
            return Directory.Exists(working) ? working : null;
        }

        public static bool TryFindSaveInfo(Switch device, string uid, ulong applicationId, bool deviceSave, out SaveDataInfo info)
        {
            return TryFindSaveInfo(device.System.LibHacHorizonManager.RyujinxClient, uid, applicationId, deviceSave, out info);
        }

        public static bool TryFindSaveInfo(HorizonClient client, string uid, ulong applicationId, bool deviceSave, out SaveDataInfo info)
        {
            info = default;
            try
            {
                FileSystemClient fs = client.Fs;
                SaveDataFilter filter;
                if (deviceSave)
                {
                    SaveDataFilter.Make(out filter, applicationId, SaveDataType.Device, default, default, default);
                }
                else
                {
                    LibHac.Fs.UserId userId = ParseUserId(uid);
                    if (userId == LibHac.Fs.UserId.InvalidId)
                    {
                        return false;
                    }

                    SaveDataFilter.Make(out filter, applicationId, SaveDataType.Account, userId, default, default);
                }

                Result result = fs.FindSaveDataWithFilter(out info, SaveDataSpaceId.User, in filter);
                return result.IsSuccess();
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: local save lookup failed ({ex.Message})");
                return false;
            }
        }

        public static bool TryFindSaveInfoByAttribute(Switch device, SaveDataAttribute attribute, out SaveDataInfo info)
        {
            return TryFindSaveInfoByAttribute(device.System.LibHacHorizonManager.RyujinxClient, attribute, out info);
        }

        public static bool TryFindSaveInfoByAttribute(HorizonClient client, SaveDataAttribute attribute, out SaveDataInfo info)
        {
            info = default;
            try
            {
                FileSystemClient fs = client.Fs;
                SaveDataFilter filter;
                if (attribute.Type == SaveDataType.Account)
                {
                    SaveDataFilter.Make(out filter, attribute.ProgramId.Value, attribute.Type, attribute.UserId, default,
                        attribute.Index, attribute.Rank);
                }
                else
                {
                    SaveDataFilter.Make(out filter, attribute.ProgramId.Value, attribute.Type, default, default,
                        attribute.Index, attribute.Rank);
                }

                Result result = fs.FindSaveDataWithFilter(out info, SaveDataSpaceId.User, in filter);
                if (result.IsFailure())
                {
                    return false;
                }

                if (attribute.Type == SaveDataType.Account &&
                    info.UserId != attribute.UserId)
                {
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: local save lookup failed ({ex.Message})");
                return false;
            }
        }

        public static List<(ulong SaveDataId, SaveDataExtraData Extra)> FindAllSaves()
        {
            List<(ulong, SaveDataExtraData)> saves = [];
            try
            {
                string root = Path.Combine(VirtualFileSystem.GetNandPath(), "user", "save");
                if (!Directory.Exists(root))
                {
                    return saves;
                }

                foreach (string directory in Directory.EnumerateDirectories(root))
                {
                    string name = Path.GetFileName(directory);
                    if (name.Length != 16 ||
                        !ulong.TryParse(name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong id))
                    {
                        continue;
                    }

                    string extraPath = Path.Combine(directory, "ExtraData0");
                    if (!File.Exists(extraPath))
                    {
                        extraPath = Path.Combine(directory, "ExtraData1");
                    }

                    if (!File.Exists(extraPath))
                    {
                        continue;
                    }

                    try
                    {
                        byte[] raw = File.ReadAllBytes(extraPath);
                        if (raw.Length >= 0x200)
                        {
                            saves.Add((id, ExtraDataFromBytes(raw)));
                        }
                    }
                    catch (IOException)
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc,
                    $"save data cloud: local save scan failed ({ex.Message})");
            }

            return saves;
        }

        public static bool ReadExtraData(Switch device, ulong saveDataId, out SaveDataExtraData extraData)
        {
            return ReadExtraData(device.System.LibHacHorizonManager.RyujinxClient, saveDataId, out extraData);
        }

        public static bool ReadExtraData(HorizonClient client, ulong saveDataId, out SaveDataExtraData extraData)
        {
            extraData = default;
            try
            {
                FileSystemClient fs = client.Fs;
                Result result = fs.Impl.ReadSaveDataFileSystemExtraData(out extraData, SaveDataSpaceId.User, saveDataId);
                return result.IsSuccess();
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: extra data read failed ({ex.Message})");
                return false;
            }
        }

        public static bool WriteExtraData(Switch device, ulong saveDataId, in SaveDataExtraData extraData)
        {
            return WriteExtraData(device.System.LibHacHorizonManager.RyujinxClient, saveDataId, in extraData);
        }

        public static bool WriteExtraData(HorizonClient client, ulong saveDataId, in SaveDataExtraData extraData)
        {
            try
            {
                FileSystemClient fs = client.Fs;
                SaveDataExtraData mask = default;
                MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref mask, 1)).Fill(0xFF);
                Result result = fs.Impl.WriteSaveDataFileSystemExtraData(
                    SaveDataSpaceId.User, saveDataId, in extraData, in mask);
                if (result.IsFailure())
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: extra data write failed ({result})");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: extra data write failed ({ex.Message})");
                return false;
            }
        }

        public static byte[] ExtraDataToBytes(in SaveDataExtraData extraData)
        {
            SaveDataExtraData copy = extraData;
            return MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref copy, 1)).ToArray();
        }

        public static SaveDataExtraData ExtraDataFromBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 0x200)
            {
                return default;
            }

            return MemoryMarshal.Read<SaveDataExtraData>(bytes);
        }

        public static bool TryReadLocalSave(
            Switch device,
            string uid,
            ulong applicationId,
            bool deviceSave,
            out SaveDataInfo info,
            out LocalSave localSave,
            out SaveDataExtraData extraData)
        {
            return TryReadLocalSave(device.System.LibHacHorizonManager.RyujinxClient, uid, applicationId, deviceSave,
                out info, out localSave, out extraData);
        }

        public static bool TryReadLocalSave(
            HorizonClient client,
            string uid,
            ulong applicationId,
            bool deviceSave,
            out SaveDataInfo info,
            out LocalSave localSave,
            out SaveDataExtraData extraData)
        {
            localSave = null;
            extraData = default;
            if (!TryFindSaveInfo(client, uid, applicationId, deviceSave, out info))
            {
                return false;
            }

            if (!ReadExtraData(client, info.SaveDataId, out extraData))
            {
                return false;
            }

            byte[] rawExtra = ExtraDataToBytes(in extraData);
            if (extraData.CommitId == 0)
            {
                byte[] digest = SHA256.HashData(rawExtra);
                extraData.CommitId = BinaryPrimitives.ReadInt64LittleEndian(digest);
                if (extraData.TimeStamp == 0)
                {
                    extraData.TimeStamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }

                WriteExtraData(client, info.SaveDataId, in extraData);
                rawExtra = ExtraDataToBytes(in extraData);
            }

            long? imageSize = OlscSaveSize.Query(extraData.DataSize, extraData.JournalSize);
            localSave = new LocalSave
            {
                ApplicationId = applicationId,
                DataSize = imageSize ?? info.Size,
                SavedAt = extraData.TimeStamp,
                CommitId = unchecked((ulong)extraData.CommitId),
                AcdIndex = rawExtra.Length > 0x55 ? rawExtra[0x55] : (byte)0,
                Datatype = deviceSave ? (byte)3 : (byte)0,
            };
            return true;
        }

        public static bool EnsureSave(Switch device, SaveDataAttribute target, in SaveDataExtraData extra, out ulong saveDataId)
        {
            return EnsureSave(device.System.LibHacHorizonManager.RyujinxClient, target, in extra, out saveDataId);
        }

        public static bool EnsureSave(HorizonClient client, SaveDataAttribute target, in SaveDataExtraData extra, out ulong saveDataId)
        {
            saveDataId = 0;
            if (TryFindSaveInfoByAttribute(client, target, out SaveDataInfo info))
            {
                saveDataId = info.SaveDataId;
                return true;
            }

            try
            {
                FileSystemClient fs = client.Fs;
                Result result = SaveDataCreationInfo.Make(
                    out SaveDataCreationInfo creationInfo,
                    extra.DataSize,
                    extra.JournalSize,
                    extra.OwnerId,
                    extra.Flags,
                    SaveDataSpaceId.User);
                if (result.IsFailure())
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: invalid save geometry ({result})");
                    return false;
                }

                bool hasThumbnail = target.Type is SaveDataType.Account or SaveDataType.Device;
                SaveDataMetaInfo metaInfo = new()
                {
                    Type = hasThumbnail ? SaveDataMetaType.Thumbnail : SaveDataMetaType.None,
                    Size = hasThumbnail ? OlscSaveImage.ThumbnailSize : 0,
                };
                HashSalt hashSalt = default;
                result = fs.Impl.CreateSaveData(in target, in creationInfo, in metaInfo, in hashSalt);
                if (result.IsFailure() && !ResultFs.PathAlreadyExists.Includes(result))
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: could not create local save ({result})");
                    return false;
                }

                if (!TryFindSaveInfoByAttribute(client, target, out info))
                {
                    return false;
                }

                saveDataId = info.SaveDataId;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: save creation failed ({ex.Message})");
                return false;
            }
        }

        public static bool ReplaceSaveTree(ulong saveDataId, SaveTreeDir tree)
        {
            string root = SaveRoot(saveDataId);
            string dir0 = Path.Combine(root, "0");
            string dir1 = Path.Combine(root, "1");
            string tempNew = Path.Combine(root, "olsc_import_new");
            string old0 = Path.Combine(root, "olsc_import_old0");
            string old1 = Path.Combine(root, "olsc_import_old1");
            bool had0 = Directory.Exists(dir0);
            bool had1 = Directory.Exists(dir1);

            try
            {
                Directory.CreateDirectory(root);
                TryDeleteDirectory(tempNew);
                TryDeleteDirectory(old0);
                TryDeleteDirectory(old1);
                SaveTreeDir.WriteToHostDirectory(tempNew, tree);
                if (had0)
                {
                    Directory.Move(dir0, old0);
                }

                if (had1)
                {
                    Directory.Move(dir1, old1);
                }

                Directory.Move(tempNew, dir0);
                CopyDirectory(dir0, dir1);
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save data cloud: could not write the save files ({ex.Message})");
                try
                {
                    if (had0 && Directory.Exists(old0))
                    {
                        TryDeleteDirectory(dir0);
                        Directory.Move(old0, dir0);
                    }
                    else if (!had0)
                    {
                        TryDeleteDirectory(dir0);
                    }

                    if (had1 && Directory.Exists(old1))
                    {
                        TryDeleteDirectory(dir1);
                        Directory.Move(old1, dir1);
                    }
                    else if (!had1)
                    {
                        TryDeleteDirectory(dir1);
                    }
                }
                catch (Exception)
                {
                }

                TryDeleteDirectory(tempNew);
                TryDeleteDirectory(old0);
                TryDeleteDirectory(old1);
                return false;
            }

            TryDeleteDirectory(old0);
            TryDeleteDirectory(old1);
            return true;
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
            }

            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
