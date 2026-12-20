using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Ryujinx.OpenPak.Olsc
{
    public sealed class InitialDataContent
    {
        public const int Size = 0x1fd0;
        public const uint ExpectedMagic = 0x30444953; // "SID0"
        public const int MaxDivisionCount = 64;

        public uint Magic { get; set; } = ExpectedMagic;
        public uint Version { get; set; } = 2;
        public byte[] ExtraData { get; set; } = new byte[0x200];
        public int DivisionCount { get; set; }
        public uint Reserved20c { get; set; }
        public long DivisionAlignment { get; set; } = 0x4000;
        public byte[][] ChunkHashes { get; } = CreateByteArrays(MaxDivisionCount, 0x20);
        public long[] ChunkSizes { get; } = new long[MaxDivisionCount];
        public byte[][] ChunkMacs { get; } = CreateByteArrays(MaxDivisionCount, 0x10);
        public long TotalStreamSize { get; set; }
        public byte[] Aad { get; set; } = new byte[0x20];
        public byte[] HashSalt { get; set; } = new byte[0x20];
        public byte[] ShortHashes { get; set; } = new byte[0x200];
        public byte IsIntegritySeedEnabled { get; set; }
        public byte HashAlgorithm { get; set; }
        public byte[] Reserved { get; set; } = new byte[Size - 0x1262];

        private static byte[][] CreateByteArrays(int count, int size)
        {
            byte[][] result = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                result[i] = new byte[size];
            }

            return result;
        }

        public byte[] ToBytes()
        {
            byte[] output = new byte[Size];
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0x00, 4), Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0x04, 4), Version);
            Buffer.BlockCopy(ExtraData, 0, output, 0x08, 0x200);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(0x208, 4), DivisionCount);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0x20c, 4), Reserved20c);
            BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(0x210, 8), DivisionAlignment);
            for (int i = 0; i < MaxDivisionCount; i++)
            {
                Buffer.BlockCopy(ChunkHashes[i], 0, output, 0x218 + i * 0x20, 0x20);
            }

            for (int i = 0; i < MaxDivisionCount; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(0xa18 + i * 8, 8), ChunkSizes[i]);
            }

            for (int i = 0; i < MaxDivisionCount; i++)
            {
                Buffer.BlockCopy(ChunkMacs[i], 0, output, 0xc18 + i * 0x10, 0x10);
            }

            BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(0x1018, 8), TotalStreamSize);
            Buffer.BlockCopy(Aad, 0, output, 0x1020, 0x20);
            Buffer.BlockCopy(HashSalt, 0, output, 0x1040, 0x20);
            Buffer.BlockCopy(ShortHashes, 0, output, 0x1060, 0x200);
            output[0x1260] = IsIntegritySeedEnabled;
            output[0x1261] = HashAlgorithm;
            Buffer.BlockCopy(Reserved, 0, output, 0x1262, Reserved.Length);
            return output;
        }

        public static InitialDataContent FromBytes(ReadOnlySpan<byte> data)
        {
            if (data.Length != Size)
            {
                return null;
            }

            InitialDataContent content = new()
            {
                Magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0x00, 4)),
                Version = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0x04, 4)),
            };
            data.Slice(0x08, 0x200).CopyTo(content.ExtraData);
            content.DivisionCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(0x208, 4));
            content.Reserved20c = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0x20c, 4));
            content.DivisionAlignment = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(0x210, 8));
            for (int i = 0; i < MaxDivisionCount; i++)
            {
                data.Slice(0x218 + i * 0x20, 0x20).CopyTo(content.ChunkHashes[i]);
            }

            for (int i = 0; i < MaxDivisionCount; i++)
            {
                content.ChunkSizes[i] = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(0xa18 + i * 8, 8));
            }

            for (int i = 0; i < MaxDivisionCount; i++)
            {
                data.Slice(0xc18 + i * 0x10, 0x10).CopyTo(content.ChunkMacs[i]);
            }

            content.TotalStreamSize = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(0x1018, 8));
            data.Slice(0x1020, 0x20).CopyTo(content.Aad);
            data.Slice(0x1040, 0x20).CopyTo(content.HashSalt);
            data.Slice(0x1060, 0x200).CopyTo(content.ShortHashes);
            content.IsIntegritySeedEnabled = data[0x1260];
            content.HashAlgorithm = data[0x1261];
            data.Slice(0x1262).CopyTo(content.Reserved);
            return content;
        }
    }

    public sealed class ChunkVerificationHashes
    {
        public byte[] Full { get; init; } = new byte[0x20];
        public byte[] Halves { get; init; } = new byte[8];
    }

    public sealed class ArchiveSource
    {
        public byte[] Stream { get; init; }
        public byte[] ExtraData { get; init; } = new byte[0x200];
        public byte[] IntegritySeed { get; init; } = new byte[0x20];
    }

    public static class OlscTransferArchive
    {
        public const int MaxDivisionCount = 64;
        public const ushort MetaChunkId = 0;
        public const ushort FirstDataChunkId = 0x1000;
        public const int MetaChunkSize = 0x2000;
        public const int InitialDataSize = 0x1fd0;
        public const long DivisionAlignment = 0x4000;
        public const int StreamTagSize = 0x10;

        public static byte[] MakeAad(ulong nsaId, ulong archiveId)
        {
            byte[] aad = new byte[0x20];
            BinaryPrimitives.WriteUInt64LittleEndian(aad.AsSpan(0, 8), nsaId);
            BinaryPrimitives.WriteUInt64LittleEndian(aad.AsSpan(8, 8), archiveId);
            return aad;
        }

        public static ChunkVerificationHashes NativeChunkHashes(
            byte[] stream,
            byte[] extraData,
            byte[] integritySeed,
            long offset,
            long length)
        {
            byte type = extraData[0x20];
            long control = type == 0 || type == 1 || type == 3 ? 0x40060 : 0;
            if (offset < 0 || length < 0 || offset > stream.Length || length > stream.Length - offset ||
                control > stream.Length || stream.Length - control < 0x48)
            {
                return null;
            }

            uint Read32(long at) => BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan((int)at, 4));
            ulong Read64(long at) => BinaryPrimitives.ReadUInt64LittleEndian(stream.AsSpan((int)at, 8));

            if (Read32(control) != 0x45564153 || Read32(control + 4) != 0x60000 ||
                (ulong)Read64(control + 0x10) != (ulong)DivisionAlignment)
            {
                return null;
            }

            ulong blocks = Read64(control + 8);
            if (blocks < 2 || blocks > (ulong)(stream.Length / DivisionAlignment))
            {
                return null;
            }

            long fat = control + 0x48;
            long fatSize = (((long)blocks + 1) * 8 + DivisionAlignment - 1) & ~(DivisionAlignment - 1);
            long raw = (fat + fatSize + DivisionAlignment - 1) & ~(DivisionAlignment - 1);
            if (raw > stream.Length || (long)blocks * DivisionAlignment != stream.Length - raw)
            {
                return null;
            }

            bool[] free = new bool[blocks];
            uint head = Read32(fat + 4) & 0x7fffffff;
            for (ulong visited = 0; head != 0; visited++)
            {
                if (visited >= blocks || head > blocks)
                {
                    return null;
                }

                uint next = Read32(fat + head * 8 + 4);
                uint rangeEnd = head;
                if ((next & 0x80000000) != 0)
                {
                    if (head >= blocks)
                    {
                        return null;
                    }

                    rangeEnd = Read32(fat + (head + 1) * 8 + 4) & 0x7fffffff;
                }

                if (rangeEnd < head || rangeEnd > blocks)
                {
                    return null;
                }

                for (uint i = head; i <= rangeEnd; i++)
                {
                    if (free[i - 1])
                    {
                        return null;
                    }

                    free[i - 1] = true;
                }

                head = next & 0x7fffffff;
            }

            const string domain = "HierarchicalIntegrityVerificationStorage::L3";
            using HMACSHA256 hmac = new(Encoding.ASCII.GetBytes(domain));
            byte[] salt = hmac.ComputeHash(integritySeed);

            using MemoryStream represented = new();
            long end = offset + length;
            if (offset < raw)
            {
                long prefixEnd = Math.Min(raw, end);
                represented.Write(stream, (int)offset, (int)(prefixEnd - offset));
            }

            if (end > raw)
            {
                long first = (Math.Max(raw, offset) - raw) / DivisionAlignment;
                long last = (end - raw + DivisionAlignment - 1) / DivisionAlignment;
                byte[] salted = new byte[32 + DivisionAlignment];
                Buffer.BlockCopy(salt, 0, salted, 0, 32);
                for (long block = first; block < last; block++)
                {
                    byte[] hash = new byte[0x20];
                    if (!free[block])
                    {
                        Buffer.BlockCopy(stream, (int)(raw + block * DivisionAlignment), salted, 32, (int)DivisionAlignment);
                        hash = SHA256.HashData(salted);
                        hash[31] |= 0x80;
                    }

                    represented.Write(hash, 0, hash.Length);
                }
            }

            byte[] data = represented.ToArray();
            byte[] full = SHA256.HashData(data);
            int half = data.Length / 2;
            byte[] left = SHA256.HashData(data.AsSpan(0, half));
            byte[] right = SHA256.HashData(data.AsSpan(half));
            byte[] halves = new byte[8];
            Buffer.BlockCopy(left, 0, halves, 0, 4);
            Buffer.BlockCopy(right, 0, halves, 4, 4);

            return new ChunkVerificationHashes { Full = full, Halves = halves };
        }
    }

    public sealed class ArchiveWriter
    {
        private readonly byte[] _stream;
        private readonly byte[] _extraData;
        private readonly byte[] _integritySeed;
        private readonly byte[] _streamKey;
        private readonly byte[] _macKey;
        private readonly byte[][] _ivs = new byte[OlscTransferArchive.MaxDivisionCount][];
        private readonly byte[] _metaIv = new byte[0x10];
        private readonly List<(long At, long Length)> _slices = [];
        private readonly InitialDataContent _content = new();
        private byte[][] _chunks;
        private bool[] _unchanged;
        private byte[] _handedMac;

        public InitialDataContent Content => _content;

        public ArchiveWriter(ArchiveSource source, byte[] streamKey, byte[] macKey)
        {
            _stream = source.Stream;
            _extraData = source.ExtraData;
            _integritySeed = source.IntegritySeed;
            _streamKey = streamKey;
            _macKey = macKey;

            Buffer.BlockCopy(source.ExtraData, 0, _content.ExtraData, 0, 0x200);
            Buffer.BlockCopy(source.IntegritySeed, 0, _content.HashSalt, 0, 0x20);
            _content.DivisionAlignment = OlscTransferArchive.DivisionAlignment;
            _content.TotalStreamSize = source.Stream.Length;

            for (int i = 0; i < _ivs.Length; i++)
            {
                _ivs[i] = new byte[0x10];
                OlscCrypto.RandomBytes(_ivs[i]);
            }

            OlscCrypto.RandomBytes(_metaIv);
        }

        public bool SetDivisionCount(int count)
        {
            if (count < 1 || count > OlscTransferArchive.MaxDivisionCount || _slices.Count > 0)
            {
                return false;
            }

            long total = _stream.Length;
            long blocks = (total + OlscTransferArchive.DivisionAlignment - 1) / OlscTransferArchive.DivisionAlignment;
            long baseBlocks = blocks / count;
            long longer = blocks % count;
            long at = 0;
            for (int n = 0; n < count; n++)
            {
                long lengthBlocks = baseBlocks + (n >= count - longer ? 1 : 0);
                long length = Math.Min(lengthBlocks * OlscTransferArchive.DivisionAlignment, Math.Max(0, total - at));
                _slices.Add((at, length));
                at += length;
            }

            _content.DivisionCount = count;
            _chunks = new byte[count + 1][];
            _unchanged = new bool[count];
            return true;
        }

        public bool SetBase(InitialDataContent baseContent)
        {
            if (!SetDivisionCount(baseContent.DivisionCount))
            {
                return false;
            }

            Buffer.BlockCopy(baseContent.Aad, 0, _content.Aad, 0, 0x20);
            for (int n = 0; n < _content.DivisionCount; n++)
            {
                (long at, long length) = _slices[n];
                ChunkVerificationHashes verified =
                    OlscTransferArchive.NativeChunkHashes(_stream, _extraData, _integritySeed, at, length);
                byte[] plainHash = SHA256.HashData(_stream.AsSpan((int)at, (int)length));
                bool same = (verified != null && verified.Full.AsSpan().SequenceEqual(baseContent.ChunkHashes[n])) ||
                            plainHash.AsSpan().SequenceEqual(baseContent.ChunkHashes[n]);
                if (baseContent.ChunkSizes[n] > 0 && same)
                {
                    _unchanged[n] = true;
                    Buffer.BlockCopy(verified != null ? verified.Full : baseContent.ChunkHashes[n], 0,
                        _content.ChunkHashes[n], 0, 0x20);
                    _content.ChunkSizes[n] = baseContent.ChunkSizes[n];
                    Buffer.BlockCopy(baseContent.ChunkMacs[n], 0, _content.ChunkMacs[n], 0, 0x10);
                    if (verified != null)
                    {
                        Buffer.BlockCopy(verified.Halves, 0, _content.ShortHashes, n * 8, 8);
                    }
                }
            }

            return true;
        }

        public int DivisionCount => _content.DivisionCount;

        public List<ushort> ChunkIds()
        {
            List<ushort> ids = [];
            for (int n = 0; n < _content.DivisionCount; n++)
            {
                if (!_unchanged[n])
                {
                    ids.Add((ushort)(OlscTransferArchive.FirstDataChunkId + n));
                }
            }

            ids.Add(OlscTransferArchive.MetaChunkId);
            return ids;
        }

        private void MakeAll()
        {
            for (int n = 0; n < _content.DivisionCount; n++)
            {
                if (!_unchanged[n])
                {
                    Chunk((ushort)(OlscTransferArchive.FirstDataChunkId + n));
                }
            }
        }

        public byte[] Chunk(ushort id)
        {
            if (_content.DivisionCount == 0)
            {
                return null;
            }

            if (id == OlscTransferArchive.MetaChunkId)
            {
                MakeAll();
                if (_chunks[_content.DivisionCount] == null)
                {
                    _chunks[_content.DivisionCount] = OlscCrypto.EncryptStream(
                        _streamKey, _metaIv, OlscCrypto.StreamKeyGeneration, _content.ToBytes(), out _);
                }

                return _chunks[_content.DivisionCount];
            }

            int n = id - OlscTransferArchive.FirstDataChunkId;
            if (id < OlscTransferArchive.FirstDataChunkId || n >= _content.DivisionCount || _unchanged[n])
            {
                return null;
            }

            if (_chunks[n] == null)
            {
                (long at, long length) = _slices[n];
                ReadOnlySpan<byte> plain = _stream.AsSpan((int)at, (int)length);
                byte[] deflated = OlscCrypto.RawDeflate(plain);
                byte[] chunk = OlscCrypto.EncryptStream(
                    _streamKey, _ivs[n], OlscCrypto.StreamKeyGeneration, deflated, out byte[] tag);
                ChunkVerificationHashes verified =
                    OlscTransferArchive.NativeChunkHashes(_stream, _extraData, _integritySeed, at, length);
                if (verified != null)
                {
                    Buffer.BlockCopy(verified.Full, 0, _content.ChunkHashes[n], 0, 0x20);
                    Buffer.BlockCopy(verified.Halves, 0, _content.ShortHashes, n * 8, 8);
                }
                else
                {
                    byte[] hash = SHA256.HashData(plain);
                    Buffer.BlockCopy(hash, 0, _content.ChunkHashes[n], 0, 0x20);
                }

                _content.ChunkSizes[n] = chunk.Length;
                Buffer.BlockCopy(tag, 0, _content.ChunkMacs[n], 0, 0x10);
                _chunks[n] = chunk;
            }

            return _chunks[n];
        }

        public void SetAad(byte[] aad)
        {
            if (_content.Aad.AsSpan().SequenceEqual(aad))
            {
                return;
            }

            Buffer.BlockCopy(aad, 0, _content.Aad, 0, 0x20);
            if (_chunks != null && _chunks.Length > 0)
            {
                _chunks[_content.DivisionCount] = null;
            }
        }

        public byte[] Aad => _content.Aad;

        public byte[] InitialDataMac()
        {
            MakeAll();
            _handedMac = OlscCrypto.Cmac(_macKey, _content.ToBytes());
            return _handedMac;
        }
    }

    public sealed class ArchiveReader
    {
        public enum Error
        {
            None,
            Meta,
            Mac,
            UnknownId,
            Chunk,
        }

        private byte[] _lastMac = new byte[0x10];
        private byte[] _streamKey;
        private InitialDataContent _content;
        private List<byte[]> _plain;

        public InitialDataContent Content => _content;
        public byte[] LastMac => _lastMac;

        public Error Open(byte[] meta, byte[] streamKey, byte[] macKey, byte[] expectedMac)
        {
            _streamKey = streamKey;
            byte[] plainMeta = OlscCrypto.DecryptStream(streamKey, meta);
            if (plainMeta == null || plainMeta.Length != InitialDataContent.Size)
            {
                return Error.Meta;
            }

            _content = InitialDataContent.FromBytes(plainMeta);
            if (_content == null || _content.Magic != InitialDataContent.ExpectedMagic ||
                _content.Version != 2 || _content.DivisionCount < 1 ||
                _content.DivisionCount > OlscTransferArchive.MaxDivisionCount)
            {
                return Error.Meta;
            }

            _lastMac = OlscCrypto.Cmac(macKey, _content.ToBytes());
            if (expectedMac != null && !_lastMac.AsSpan().SequenceEqual(expectedMac))
            {
                return Error.Mac;
            }

            _plain = new List<byte[]>(_content.DivisionCount);
            for (int i = 0; i < _content.DivisionCount; i++)
            {
                _plain.Add(null);
            }

            return Error.None;
        }

        public List<ushort> ChunkIds()
        {
            List<ushort> ids = [];
            for (int n = 0; n < _content.DivisionCount; n++)
            {
                ids.Add((ushort)(OlscTransferArchive.FirstDataChunkId + n));
            }

            return ids;
        }

        public Error Push(ushort id, byte[] bytes)
        {
            int n = id - OlscTransferArchive.FirstDataChunkId;
            if (id < OlscTransferArchive.FirstDataChunkId || n >= _content.DivisionCount || _plain[n] != null)
            {
                return Error.UnknownId;
            }

            if (bytes.Length != _content.ChunkSizes[n] || bytes.Length < 0x20 + 0x10)
            {
                return Error.Chunk;
            }

            ReadOnlySpan<byte> tag = bytes.AsSpan(bytes.Length - 0x10, 0x10);
            if (!tag.SequenceEqual(_content.ChunkMacs[n]))
            {
                return Error.Chunk;
            }

            byte[] packed = OlscCrypto.DecryptStream(_streamKey, bytes);
            if (packed == null)
            {
                return Error.Chunk;
            }

            byte[] inflated = OlscCrypto.RawInflate(packed, 1L << 32);
            if (inflated == null)
            {
                return Error.Chunk;
            }

            _plain[n] = inflated;
            if (_plain.All(p => p != null) && !Complete())
            {
                _plain[n] = null;
                return Error.Chunk;
            }

            return Error.None;
        }

        public bool Complete()
        {
            if (_plain == null || _plain.Count == 0 || _plain.Any(p => p == null))
            {
                return false;
            }

            bool legacy = true;
            for (int n = 0; n < _plain.Count; n++)
            {
                if (!SHA256.HashData(_plain[n]).AsSpan().SequenceEqual(_content.ChunkHashes[n]))
                {
                    legacy = false;
                    break;
                }
            }

            if (legacy)
            {
                return true;
            }

            byte[] stream = Stream();
            int at = 0;
            for (int n = 0; n < _plain.Count; n++)
            {
                int length = _plain[n].Length;
                ChunkVerificationHashes verified = OlscTransferArchive.NativeChunkHashes(
                    stream, _content.ExtraData, _content.HashSalt, at, length);
                if (verified == null ||
                    !verified.Full.AsSpan().SequenceEqual(_content.ChunkHashes[n]) ||
                    !verified.Halves.AsSpan().SequenceEqual(_content.ShortHashes.AsSpan(n * 8, 8)))
                {
                    return false;
                }

                at += length;
            }

            return true;
        }

        public byte[] Stream()
        {
            using MemoryStream output = new();
            foreach (byte[] piece in _plain)
            {
                if (piece != null)
                {
                    output.Write(piece, 0, piece.Length);
                }
            }

            return output.ToArray();
        }
    }
}
