using LibHac;
using LibHac.Boot;
using LibHac.Common;
using LibHac.Common.Keys;
using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.FsSystem;
using LibHac.Kernel;
using LibHac.Ncm;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.NcaUtils;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.FileSystem;
using Ryujinx.OpenPak.Olsc;
using System;
using System.IO;
using System.Security.Cryptography;
using AesKey = LibHac.Crypto.AesKey;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    public sealed class FsKeySources
    {
        public byte[] KekSourceKsp { get; init; } = new byte[0x10];
        public byte[] KekSourceStream { get; init; } = new byte[0x10];
        public byte[] KekSourceMac { get; init; } = new byte[0x10];
        public byte[] KeySourceKsp { get; init; } = new byte[0x10];
        public byte[] KeySourceMac { get; init; } = new byte[0x10];
    }

    internal static class OlscKeys
    {
        private const ulong BootImagePackageId = 0x0100000000000819;

        private static readonly byte[] KekSourceKspHash = Convert.FromHexString("a6212a52050a18b8987c78c0c7332a7b43b654915e3bf8a3b419ea1cfd22aff8");
        private static readonly byte[] KekSourceStreamHash = Convert.FromHexString("140dc3a346eb52c63c38d164125455c7185bec417b0f744c7a270b9ef94662fc");
        private static readonly byte[] KekSourceMacHash = Convert.FromHexString("4107cfedee6245f6c674823ddfe4dee4173cf119db13201592dd1580b37ff6cb");
        private static readonly byte[] KeySourceKspHash = Convert.FromHexString("5f6b0b562aef4706019605bc4ecea43f6c57467796ee95e10b79d6387f4e2978");
        private static readonly byte[] KeySourceMacHash = Convert.FromHexString("98e701afb8d35373e7e32d957dbbd1b683f36148c2fa193062b750a40d1a95bf");

        private static readonly byte[] Modulus = Convert.FromHexString(
            "b9f3ede7093f7af32efaa8b1812796c68a109859ce309c9807944a81edc7f3e6" +
            "8ee40cf93f31cc9e0aea7ab659256be02b51decbc163a93093256b906a0e5ced" +
            "c4112b2dc49f9ab5b0863c77b19516fb6e3cc905c1ca52423f50fbfef3e7a580" +
            "83f605dcd6b56fc875c980acf24569cebf7f694a337b01fca29d61580c23f0da" +
            "bf050101ee6d1e9cb8c8f0578861d7111f730a1280291a33c58cd825fb8384e7" +
            "ca58abbb04f20747a817ffb31fdb9b32a159358cc5a11ccef02fea5e071bc0a8" +
            "78289eb8c5f5795ea54dc155535eb208eb548849718a67322709e9a0f56ea65a" +
            "f4f30a1a9036af6001e688e6ea2a55aaaa1db8e06ecb6b1132fa16b47749539f");

        private static readonly object _lock = new();
        private static object _owner;
        private static bool _lookedUp;
        private static FsKeySources _cached;

        public static byte[] KeySeedPackageModulus => (byte[])Modulus.Clone();

        public static FsKeySources InstalledSources(Switch device)
        {
            return InstalledSources(device.System.ContentManager, device.FileSystem, device);
        }

        public static FsKeySources InstalledSources(ContentManager contentManager, VirtualFileSystem fileSystem, object owner)
        {
            lock (_lock)
            {
                if (_lookedUp && ReferenceEquals(_owner, owner))
                {
                    return _cached;
                }
            }

            FsKeySources found = Lookup(contentManager, fileSystem);
            lock (_lock)
            {
                _owner = owner;
                _cached = found;
                _lookedUp = true;
            }

            return found;
        }

        private static FsKeySources Lookup(ContentManager contentManager, VirtualFileSystem fileSystem)
        {
            try
            {
                if (contentManager == null || fileSystem == null)
                {
                    return null;
                }

                string path = contentManager.GetInstalledContentPath(
                    BootImagePackageId, StorageId.BuiltInSystem, NcaContentType.Data);
                if (string.IsNullOrEmpty(path))
                {
                    return null;
                }

                string hostPath = VirtualFileSystem.SwitchPathToSystemPath(path);
                if (string.IsNullOrEmpty(hostPath) || !File.Exists(hostPath))
                {
                    return null;
                }

                using LocalStorage ncaStorage = new(hostPath, FileAccess.Read, FileMode.Open);
                Nca nca = new(fileSystem.KeySet, ncaStorage);
                using IFileSystem romfs = nca.OpenFileSystem(NcaSectionType.Data, IntegrityCheckLevel.None);
                if (romfs == null)
                {
                    return null;
                }

                using UniqueRef<IFile> file = new();
                Result result = romfs.OpenFile(ref file.Ref, "/nx/package2".ToU8Span(), OpenMode.Read);
                if (result.IsFailure())
                {
                    return null;
                }

                byte[] package2 = ReadAll(file.Get);
                if (package2 == null)
                {
                    return null;
                }

                return FindFsKeySources(package2, fileSystem.KeySet);
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save transfer: firmware key lookup failed ({ex.Message})");
                return null;
            }
        }

        private static byte[] ReadAll(IFile file)
        {
            Result result = file.GetSize(out long size);
            if (result.IsFailure() || size < 0 || size > int.MaxValue)
            {
                return null;
            }

            byte[] data = new byte[size];
            int offset = 0;
            while (offset < data.Length)
            {
                result = file.Read(out long read, offset, data.AsSpan(offset));
                if (result.IsFailure() || read <= 0)
                {
                    return null;
                }

                offset += (int)read;
            }

            return data;
        }

        public static FsKeySources FindFsKeySources(byte[] package2, KeySet keys)
        {
            if (package2 == null || package2.Length < 0x200 || keys == null)
            {
                return null;
            }

            try
            {
                using MemoryStorage packageStorage = new(package2);
                using Package2StorageReader packageReader = new();
                using SharedRef<IStorage> packageRef = new(packageStorage);
                Result result = packageReader.Initialize(keys, in packageRef);
                if (result.IsFailure())
                {
                    return null;
                }

                using UniqueRef<IStorage> iniUnique = new();
                result = packageReader.OpenIni(ref iniUnique.Ref);
                if (result.IsFailure())
                {
                    return null;
                }

                using SharedRef<IStorage> iniRef = new(iniUnique.Release());
                using InitialProcessBinaryReader iniReader = new();
                result = iniReader.Initialize(in iniRef);
                if (result.IsFailure())
                {
                    return null;
                }

                for (int i = 0; i < iniReader.ProcessCount; i++)
                {
                    using UniqueRef<IStorage> kipUnique = new();
                    if (iniReader.OpenKipStorage(ref kipUnique.Ref, i).IsFailure())
                    {
                        continue;
                    }

                    using SharedRef<IStorage> kipRef = new(kipUnique.Release());
                    using KipReader kip = new();
                    if (kip.Initialize(in kipRef).IsFailure())
                    {
                        continue;
                    }

                    if (kip.Name.ToString() != "FS")
                    {
                        continue;
                    }

                    if (kip.GetSegmentSize(KipReader.SegmentType.Ro, out int roSize).IsFailure() || roSize <= 0)
                    {
                        continue;
                    }

                    byte[] rodata = new byte[roSize];
                    if (kip.ReadSegment(KipReader.SegmentType.Ro, rodata).IsFailure())
                    {
                        continue;
                    }

                    return ScanRodata(rodata);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save transfer: package2 parse failed ({ex.Message})");
            }

            return null;
        }

        private static FsKeySources ScanRodata(byte[] rodata)
        {
            byte[] kekKsp = new byte[0x10];
            byte[] kekStream = new byte[0x10];
            byte[] kekMac = new byte[0x10];
            byte[] keyKsp = new byte[0x10];
            byte[] keyMac = new byte[0x10];
            int found = 0;

            for (int at = 0; at + 16 <= rodata.Length; at += 16)
            {
                byte[] digest = SHA256.HashData(rodata.AsSpan(at, 16));
                ReadOnlySpan<byte> chunk = rodata.AsSpan(at, 16);

                if (digest.AsSpan().SequenceEqual(KekSourceKspHash))
                {
                    chunk.CopyTo(kekKsp);
                    found++;
                }

                if (digest.AsSpan().SequenceEqual(KekSourceStreamHash))
                {
                    chunk.CopyTo(kekStream);
                    found++;
                }

                if (digest.AsSpan().SequenceEqual(KekSourceMacHash))
                {
                    chunk.CopyTo(kekMac);
                    found++;
                }

                if (digest.AsSpan().SequenceEqual(KeySourceKspHash))
                {
                    chunk.CopyTo(keyKsp);
                    found++;
                }

                if (digest.AsSpan().SequenceEqual(KeySourceMacHash))
                {
                    chunk.CopyTo(keyMac);
                    found++;
                }
            }

            if (found != 5)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save transfer: {found} of 5 FS key sources found");
                return null;
            }

            return new FsKeySources
            {
                KekSourceKsp = kekKsp,
                KekSourceStream = kekStream,
                KekSourceMac = kekMac,
                KeySourceKsp = keyKsp,
                KeySourceMac = keyMac,
            };
        }

        public static byte[] DeriveTransferKey(
            Switch device,
            FsKeySources sources,
            int keyIndex,
            int keyGeneration,
            byte[] source = null)
        {
            return DeriveTransferKey(device.FileSystem.KeySet, sources, keyIndex, keyGeneration, source);
        }

        public static byte[] DeriveTransferKey(
            KeySet keys,
            FsKeySources sources,
            int keyIndex,
            int keyGeneration,
            byte[] source = null)
        {
            if (sources == null || keys == null)
            {
                return null;
            }

            int masterIndex = OlscCrypto.MasterKeyIndex(keyGeneration);
            if (masterIndex < 0 || masterIndex >= keys.MasterKeys.Length)
            {
                return null;
            }

            AesKey masterKey = keys.MasterKeys[masterIndex];
            AesKey kekGeneration = keys.AesKekGenerationSource;
            AesKey keyGenerationSeed = keys.AesKeyGenerationSource;
            if (masterKey.IsZeros() || kekGeneration.IsZeros() || keyGenerationSeed.IsZeros())
            {
                return null;
            }

            byte[] master = masterKey.DataRo.ToArray();
            byte[] kekSeed = kekGeneration.DataRo.ToArray();
            byte[] keySeed = keyGenerationSeed.DataRo.ToArray();

            return keyIndex switch
            {
                2 => OlscCrypto.DeriveKey(master, kekSeed, keySeed, sources.KekSourceKsp, sources.KeySourceKsp),
                3 when source != null => OlscCrypto.DeriveKey(master, kekSeed, keySeed, sources.KekSourceStream, source),
                5 => OlscCrypto.DeriveKey(master, kekSeed, keySeed, sources.KekSourceMac, sources.KeySourceMac),
                _ => null,
            };
        }
    }
}
