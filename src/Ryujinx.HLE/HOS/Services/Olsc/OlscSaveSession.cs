using LibHac;
using LibHac.Common;
using LibHac.Fs;
using LibHac.Fs.Shim;
using LibHac.Ncm;
using Ryujinx.Common.Logging;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    internal sealed class OlscExporter : IOlscExporter
    {
        private readonly ArchiveWriter _writer;
        private readonly byte[] _seed;

        public OlscExporter(ArchiveWriter writer, byte[] seed)
        {
            _writer = writer;
            _seed = (byte[])seed.Clone();
        }

        public bool SetDivisionCount(int count)
        {
            return _writer.SetDivisionCount(count);
        }

        public List<ushort> ChunkIds()
        {
            return _writer.ChunkIds();
        }

        public byte[] Chunk(ushort id)
        {
            return _writer.Chunk(id);
        }

        public void SetAad(byte[] aad)
        {
            _writer.SetAad(aad);
        }

        public byte[] ImportAad()
        {
            return _writer.Aad;
        }

        public byte[] KeySeed()
        {
            return (byte[])_seed.Clone();
        }

        public byte[] InitialDataMac()
        {
            return _writer.InitialDataMac();
        }

        public bool Finalize()
        {
            if (_writer.DivisionCount < 1)
            {
                return false;
            }

            return true;
        }
    }

    internal sealed class OlscImporter : IOlscImporter
    {
        private readonly HorizonClient _client;
        private readonly string _uid;
        private readonly ArchiveReader _reader;
        private readonly SaveDataAttribute _attribute;
        private readonly SaveDataExtraData _importedExtra;
        private readonly Dictionary<ushort, byte[]> _pending = [];

        public OlscImporter(Switch device, string uid, ArchiveReader reader, SaveDataAttribute attribute, SaveDataExtraData importedExtra)
            : this(device.System.LibHacHorizonManager.RyujinxClient, uid, reader, attribute, importedExtra)
        {
        }

        public OlscImporter(HorizonClient client, string uid, ArchiveReader reader, SaveDataAttribute attribute, SaveDataExtraData importedExtra)
        {
            _client = client;
            _uid = uid;
            _reader = reader;
            _attribute = attribute;
            _importedExtra = importedExtra;
        }

        public byte[] ImportAad()
        {
            return _reader.Content.Aad;
        }

        public List<ushort> ChunkIds()
        {
            return _reader.ChunkIds();
        }

        public bool Push(ushort id, byte[] bytes)
        {
            int n = id - OlscTransferArchive.FirstDataChunkId;
            if (id < OlscTransferArchive.FirstDataChunkId || n >= _reader.Content.DivisionCount)
            {
                return false;
            }

            if (!_pending.TryGetValue(id, out byte[] buffer))
            {
                buffer = [];
                _pending[id] = buffer;
            }

            long expected = _reader.Content.ChunkSizes[n];
            if (buffer.Length + (long)bytes.Length > expected)
            {
                _pending.Remove(id);
                return false;
            }

            byte[] combined = new byte[buffer.Length + bytes.Length];
            Buffer.BlockCopy(buffer, 0, combined, 0, buffer.Length);
            Buffer.BlockCopy(bytes, 0, combined, buffer.Length, bytes.Length);
            if (combined.Length < expected)
            {
                _pending[id] = combined;
                return true;
            }

            _pending.Remove(id);
            return _reader.Push(id, combined) == ArchiveReader.Error.None;
        }

        public bool Finalize()
        {
            if (!_reader.Complete())
            {
                return false;
            }

            byte[] stream = _reader.Stream();
            SaveGeometry geometry = new()
            {
                DataSize = _importedExtra.DataSize,
                JournalSize = _importedExtra.JournalSize,
                SaveDataType = (byte)_importedExtra.Attribute.Type,
            };

            if (!OlscSaveImage.ImportSaveImage(stream, geometry, out SaveTreeDir tree, out _))
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save data cloud: the imported save image does not parse");
                return false;
            }

            if (!OlscSaveAccess.EnsureSave(_client, _attribute, in _importedExtra, out ulong saveDataId))
            {
                return false;
            }

            if (!OlscSaveAccess.ReplaceSaveTree(saveDataId, tree))
            {
                return false;
            }

            SaveDataExtraData imported = _importedExtra;
            imported.Attribute = _attribute;
            if (!OlscSaveAccess.WriteExtraData(_client, saveDataId, in imported))
            {
                return false;
            }

            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save transfer: imported the save of {_attribute.ProgramId.Value:x16} ({_reader.Content.DivisionCount} chunks)");
            return true;
        }
    }

    internal sealed class OlscSaveSession : IOlscFs
    {
        private readonly HorizonClient _client;
        private readonly LibHac.Common.Keys.KeySet _keys;
        private readonly Ryujinx.HLE.FileSystem.ContentManager _contentManager;
        private readonly Ryujinx.HLE.FileSystem.VirtualFileSystem _fileSystem;
        private readonly object _keyOwner;
        private readonly string _uid;
        private readonly ulong _saveDataId;
        private readonly byte[] _challenge = new byte[0x10];
        private readonly byte[] _ownSeed = new byte[0x10];
        private FsKeySources _sources;
        private KeySeedPackageContent _package;

        public OlscSaveSession(Switch device, string uid, ulong saveDataId)
            : this(device.System.LibHacHorizonManager.RyujinxClient, device.FileSystem, device.System.ContentManager, device, uid, saveDataId)
        {
        }

        public OlscSaveSession(
            HorizonClient client,
            Ryujinx.HLE.FileSystem.VirtualFileSystem fileSystem,
            Ryujinx.HLE.FileSystem.ContentManager contentManager,
            object keyOwner,
            string uid,
            ulong saveDataId)
        {
            _client = client;
            _fileSystem = fileSystem;
            _contentManager = contentManager;
            object owner = keyOwner;
            if (owner == null) owner = fileSystem;
            if (owner == null) owner = contentManager;
            if (owner == null) owner = client;
            _keyOwner = owner;
            _keys = fileSystem?.KeySet;
            _uid = uid;
            _saveDataId = saveDataId;
            OlscCrypto.RandomBytes(_challenge);
            OlscCrypto.RandomBytes(_ownSeed);
            _sources = OlscKeys.InstalledSources(_contentManager, _fileSystem, _keyOwner);
        }

        public byte[] Challenge()
        {
            return (byte[])_challenge.Clone();
        }

        public bool SetKeySeedPackage(byte[] package)
        {
            if (_package != null || package == null || package.Length < 0x200)
            {
                return false;
            }

            _sources ??= OlscKeys.InstalledSources(_contentManager, _fileSystem, _keyOwner);
            if (_sources == null)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save transfer: FS key sources are missing");
                return false;
            }

            int keyGeneration = Math.Max((int)package[8], 4);
            byte[] bodyKey = OlscKeys.DeriveTransferKey(_keys, _sources, 2, keyGeneration);
            if (bodyKey == null)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save transfer: key seed package key is missing");
                return false;
            }

            (KeySeedPackageError error, KeySeedPackageContent content) =
                OlscCrypto.OpenKeySeedPackage(package, bodyKey, OlscKeys.KeySeedPackageModulus, _challenge);
            if (error != KeySeedPackageError.None)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save transfer: key seed package refused ({error})");
                return false;
            }

            _package = content;
            Logger.Info?.Print(LogClass.ServiceOlsc, "save transfer: key seed package accepted");
            return true;
        }

        private bool DeriveKeys(byte[] seed, out byte[] streamKey, out byte[] macKey)
        {
            streamKey = null;
            macKey = null;
            _sources ??= OlscKeys.InstalledSources(_contentManager, _fileSystem, _keyOwner);
            if (_sources == null)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save transfer: FS key sources are missing");
                return false;
            }

            streamKey = OlscKeys.DeriveTransferKey(_keys, _sources, 3, OlscCrypto.StreamKeyGeneration, seed);
            macKey = OlscKeys.DeriveTransferKey(_keys, _sources, 5, OlscCrypto.StreamKeyGeneration);
            if (streamKey == null || macKey == null)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save transfer: cloud transfer keys are missing");
                return false;
            }

            return true;
        }

        public IOlscExporter OpenFullExporter()
        {
            byte[] seed = _package != null ? _package.KeySeed : _ownSeed;
            return OpenExporter(seed, null);
        }

        public IOlscExporter OpenDiffExporter(byte[] meta)
        {
            if (_package == null)
            {
                return null;
            }

            return OpenExporter(_package.KeySeed, meta);
        }

        private IOlscExporter OpenExporter(byte[] seed, byte[] baseMeta)
        {
            if (_saveDataId == 0)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save transfer: no local save to export");
                return null;
            }

            if (!OlscSaveAccess.ReadExtraData(_client, _saveDataId, out SaveDataExtraData extra))
            {
                return null;
            }

            byte[] rawExtra = OlscSaveAccess.ExtraDataToBytes(in extra);
            if (extra.CommitId == 0)
            {
                byte[] digest = SHA256.HashData(rawExtra);
                extra.CommitId = BinaryPrimitives.ReadInt64LittleEndian(digest);
                rawExtra = OlscSaveAccess.ExtraDataToBytes(in extra);
            }

            SaveGeometry geometry = new()
            {
                DataSize = extra.DataSize,
                JournalSize = extra.JournalSize,
                SaveDataType = (byte)extra.Attribute.Type,
            };
            string committed = OlscSaveAccess.CommittedSaveDirectory(_saveDataId);
            if (committed == null)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, "save transfer: local save directory is missing");
                return null;
            }

            SaveTreeDir tree = SaveTreeDir.FromHostDirectory(committed);
            if (tree == null)
            {
                return null;
            }

            ExportedSaveImage image = OlscSaveImage.ExportSaveImage(tree, geometry);
            if (image == null)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc,
                    $"save transfer: save image could not be built (data size {geometry.DataSize:x})");
                return null;
            }

            if (!DeriveKeys(seed, out byte[] streamKey, out byte[] macKey))
            {
                return null;
            }

            ArchiveSource source = new()
            {
                Stream = image.Stream,
                ExtraData = rawExtra,
                IntegritySeed = image.Parameters.IntegritySeed,
            };
            ArchiveWriter writer = new(source, streamKey, macKey);
            if (baseMeta != null)
            {
                ArchiveReader baseReader = new();
                ArchiveReader.Error error = baseReader.Open(baseMeta, streamKey, macKey, _package.InitialDataMac);
                if (error != ArchiveReader.Error.None || !writer.SetBase(baseReader.Content))
                {
                    Logger.Warning?.Print(LogClass.ServiceOlsc, $"save transfer: diff base refused ({error})");
                    return null;
                }
            }

            Logger.Info?.Print(LogClass.ServiceOlsc, $"save transfer: exporting the save of {extra.Attribute.ProgramId.Value:x16}");
            return new OlscExporter(writer, seed);
        }

        public IOlscImporter OpenImporter(byte[] meta)
        {
            if (_package == null)
            {
                return null;
            }

            if (!DeriveKeys(_package.KeySeed, out byte[] streamKey, out byte[] macKey))
            {
                return null;
            }

            ArchiveReader reader = new();
            ArchiveReader.Error error = reader.Open(meta, streamKey, macKey, _package.InitialDataMac);
            if (error != ArchiveReader.Error.None)
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save transfer: import initial data refused ({error})");
                return null;
            }

            SaveDataExtraData importedExtra = OlscSaveAccess.ExtraDataFromBytes(reader.Content.ExtraData);
            SaveDataAttribute sourceAttribute = importedExtra.Attribute;
            bool deviceSave = sourceAttribute.Type == SaveDataType.Device;
            SaveDataAttribute attribute;
            Result result = SaveDataAttribute.Make(
                out attribute,
                sourceAttribute.ProgramId,
                sourceAttribute.Type,
                deviceSave ? LibHac.Fs.UserId.InvalidId : OlscSaveAccess.ParseUserId(_uid),
                0,
                sourceAttribute.Index,
                sourceAttribute.Rank);
            if (result.IsFailure())
            {
                Logger.Warning?.Print(LogClass.ServiceOlsc, $"save transfer: invalid target save attribute ({result})");
                return null;
            }

            Logger.Info?.Print(LogClass.ServiceOlsc,
                $"save transfer: importing the save of {sourceAttribute.ProgramId.Value:x16} ({reader.Content.DivisionCount} chunks, local save {(OlscSaveAccess.TryFindSaveInfoByAttribute(_client, attribute, out _) ? "present" : "absent")})");
            return new OlscImporter(_client, _uid, reader, attribute, importedExtra);
        }
    }
}
