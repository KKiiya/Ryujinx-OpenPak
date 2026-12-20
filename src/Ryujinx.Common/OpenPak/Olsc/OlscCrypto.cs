using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Ryujinx.OpenPak.Olsc
{
    public enum KeySeedPackageError
    {
        None,
        Version,
        Mac,
        Signature,
        Challenge,
    }

    public sealed class KeySeedPackageContent
    {
        public byte[] Unknown { get; init; } = new byte[0x10];
        public byte[] KeySeed { get; init; } = new byte[0x10];
        public byte[] InitialDataMac { get; init; } = new byte[0x10];
        public byte[] Challenge { get; init; } = new byte[0x10];
        public byte IsLocal { get; init; }
    }

    public static class OlscCrypto
    {
        public const int KeySize = 0x10;
        public const int Sha256Size = 0x20;
        public const int StreamKeyGeneration = 5;

        private static readonly byte[] ZeroBlock = new byte[KeySize];

        public static int MasterKeyIndex(int keyGeneration)
        {
            return Math.Max(keyGeneration - 1, 0);
        }

        public static byte[] EcbDecryptBlock(ReadOnlySpan<byte> key, ReadOnlySpan<byte> block)
        {
            using Aes aes = Aes.Create();
            aes.Key = key.ToArray();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            using ICryptoTransform transform = aes.CreateDecryptor();
            return transform.TransformFinalBlock(block.ToArray(), 0, KeySize);
        }

        public static byte[] EcbEncryptBlock(ReadOnlySpan<byte> key, ReadOnlySpan<byte> block)
        {
            using Aes aes = Aes.Create();
            aes.Key = key.ToArray();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            using ICryptoTransform transform = aes.CreateEncryptor();
            return transform.TransformFinalBlock(block.ToArray(), 0, KeySize);
        }

        public static byte[] DeriveKey(
            ReadOnlySpan<byte> master,
            ReadOnlySpan<byte> kekGenerationSource,
            ReadOnlySpan<byte> keyGenerationSource,
            ReadOnlySpan<byte> kekSource,
            ReadOnlySpan<byte> source)
        {
            byte[] generationKek = EcbDecryptBlock(master, kekGenerationSource);
            byte[] accessKey = EcbDecryptBlock(generationKek, kekSource);
            byte[] slotKey = EcbDecryptBlock(accessKey, keyGenerationSource);
            return EcbDecryptBlock(slotKey, source);
        }

        public static byte[] Cmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
        {
            byte[] keyCopy = key.ToArray();
            byte[] Encrypt(byte[] block) => EcbEncryptBlock(keyCopy, block);

            static byte[] Shift(byte[] input)
            {
                byte[] output = new byte[KeySize];
                for (int i = 0; i < input.Length; i++)
                {
                    output[i] = (byte)((input[i] << 1) | (i + 1 < input.Length ? input[i + 1] >> 7 : 0));
                }

                if ((input[0] & 0x80) != 0)
                {
                    output[15] ^= 0x87;
                }

                return output;
            }

            byte[] k1 = Shift(Encrypt(new byte[KeySize]));
            byte[] k2 = Shift(k1);
            int blocks = data.Length == 0 ? 1 : (data.Length + 15) / 16;
            bool complete = data.Length > 0 && data.Length % 16 == 0;
            byte[] x = new byte[KeySize];

            for (int n = 0; n < blocks; n++)
            {
                byte[] block = new byte[KeySize];
                int at = n * 16;
                int available = Math.Min(16, Math.Max(0, data.Length - at));
                if (available > 0)
                {
                    data.Slice(at, available).CopyTo(block);
                }

                if (n + 1 == blocks)
                {
                    if (!complete)
                    {
                        block[available] = 0x80;
                    }

                    byte[] pad = complete ? k1 : k2;
                    for (int i = 0; i < KeySize; i++)
                    {
                        block[i] ^= pad[i];
                    }
                }

                for (int i = 0; i < KeySize; i++)
                {
                    x[i] ^= block[i];
                }

                x = Encrypt(x);
            }

            return x;
        }

        public static bool GcmEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, Span<byte> data, out byte[] tag)
        {
            tag = new byte[KeySize];
            byte[] j0 = MakeJ0(key, iv);
            byte[] h = EcbEncryptBlock(key, ZeroBlock);

            byte[] ciphertext = new byte[data.Length];
            ApplyCtr(key, data, j0, ciphertext);
            ciphertext.CopyTo(data);

            ComputeTag(h, key, j0, ReadOnlySpan<byte>.Empty, ciphertext, tag);
            return true;
        }

        public static bool GcmDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, Span<byte> data, ReadOnlySpan<byte> tag)
        {
            byte[] j0 = MakeJ0(key, iv);
            byte[] h = EcbEncryptBlock(key, ZeroBlock);
            byte[] expected = new byte[KeySize];
            ComputeTag(h, key, j0, ReadOnlySpan<byte>.Empty, data, expected);

            if (!CryptographicOperations.FixedTimeEquals(expected, tag))
            {
                return false;
            }

            byte[] plaintext = new byte[data.Length];
            ApplyCtr(key, data, j0, plaintext);
            plaintext.CopyTo(data);
            return true;
        }

        private static byte[] MakeJ0(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
        {
            byte[] j0 = new byte[16];
            if (iv.Length == 12)
            {
                iv.CopyTo(j0);
                j0[15] = 1;
                return j0;
            }

            byte[] h = EcbEncryptBlock(key, ZeroBlock);
            byte[] y = new byte[16];

            for (int pos = 0; pos < iv.Length; pos += 16)
            {
                int take = Math.Min(16, iv.Length - pos);
                byte[] block = new byte[16];
                iv.Slice(pos, take).CopyTo(block);
                GHashBlock(y, h, block);
            }

            byte[] lengthBlock = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(lengthBlock.AsSpan(8), (ulong)iv.Length * 8UL);
            GHashBlock(y, h, lengthBlock);
            return y;
        }

        private static void ApplyCtr(ReadOnlySpan<byte> key, ReadOnlySpan<byte> input, byte[] j0, Span<byte> output)
        {
            byte[] counter = (byte[])j0.Clone();
            using Aes aes = Aes.Create();
            aes.Key = key.ToArray();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            using ICryptoTransform transform = aes.CreateEncryptor();

            const int BlockChunk = 4096;
            byte[] counterStream = new byte[BlockChunk * 16];
            byte[] keystream = new byte[BlockChunk * 16];

            int offset = 0;
            while (offset < input.Length)
            {
                int blocks = Math.Min(BlockChunk, (input.Length - offset + 15) / 16);
                int bytes = Math.Min(input.Length - offset, blocks * 16);
                for (int i = 0; i < blocks; i++)
                {
                    uint ctr = BinaryPrimitives.ReadUInt32BigEndian(counter.AsSpan(12, 4));
                    ctr++;
                    BinaryPrimitives.WriteUInt32BigEndian(counter.AsSpan(12, 4), ctr);
                    counter.CopyTo(counterStream.AsSpan(i * 16, 16));
                }

                transform.TransformBlock(counterStream, 0, blocks * 16, keystream, 0);
                for (int i = 0; i < bytes; i++)
                {
                    output[offset + i] = (byte)(input[offset + i] ^ keystream[i]);
                }

                offset += bytes;
            }
        }

        private static void ComputeTag(byte[] h, ReadOnlySpan<byte> key, byte[] j0, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ciphertext, byte[] tag)
        {
            byte[] y = new byte[16];
            GHashData(y, h, aad);
            GHashData(y, h, ciphertext);

            byte[] lengthBlock = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(lengthBlock.AsSpan(0), (ulong)aad.Length * 8UL);
            BinaryPrimitives.WriteUInt64BigEndian(lengthBlock.AsSpan(8), (ulong)ciphertext.Length * 8UL);
            GHashBlock(y, h, lengthBlock);

            byte[] mask = EcbEncryptBlock(key, j0);
            for (int i = 0; i < 16; i++)
            {
                tag[i] = (byte)(y[i] ^ mask[i]);
            }
        }

        private static void GHashData(byte[] y, byte[] h, ReadOnlySpan<byte> data)
        {
            for (int pos = 0; pos < data.Length; pos += 16)
            {
                byte[] block = new byte[16];
                int take = Math.Min(16, data.Length - pos);
                data.Slice(pos, take).CopyTo(block);
                GHashBlock(y, h, block);
            }
        }

        private static void GHashBlock(byte[] y, byte[] h, byte[] block)
        {
            for (int i = 0; i < 16; i++)
            {
                y[i] ^= block[i];
            }

            GHashMultiply(y, h);
        }

        private static void GHashMultiply(byte[] x, byte[] h)
        {
            ulong zHi = 0;
            ulong zLo = 0;
            ulong vHi = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(0, 8));
            ulong vLo = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(8, 8));

            for (int i = 0; i < 16; i++)
            {
                byte b = x[i];
                for (int bit = 7; bit >= 0; bit--)
                {
                    if ((b & (1 << bit)) != 0)
                    {
                        zHi ^= vHi;
                        zLo ^= vLo;
                    }

                    bool lsb = (vLo & 1) != 0;
                    vLo = (vLo >> 1) | (vHi << 63);
                    vHi >>= 1;
                    if (lsb)
                    {
                        vHi ^= 0xE100000000000000UL;
                    }
                }
            }

            BinaryPrimitives.WriteUInt64BigEndian(x.AsSpan(0, 8), zHi);
            BinaryPrimitives.WriteUInt64BigEndian(x.AsSpan(8, 8), zLo);
        }

        public static bool VerifyPss(ReadOnlySpan<byte> modulus, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> data)
        {
            if (modulus.Length != 0x100 || signature.Length != modulus.Length)
            {
                return false;
            }

            try
            {
                using RSA rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = modulus.ToArray(),
                    Exponent = [0x01, 0x00, 0x01],
                });

                return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            }
            catch (CryptographicException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        public static void RandomBytes(Span<byte> output)
        {
            RandomNumberGenerator.Fill(output);
        }

        public static (KeySeedPackageError Error, KeySeedPackageContent Content) OpenKeySeedPackage(
            ReadOnlySpan<byte> package,
            ReadOnlySpan<byte> bodyKey,
            ReadOnlySpan<byte> modulus,
            ReadOnlySpan<byte> challenge)
        {
            if (package.Length < 0x200)
            {
                return (KeySeedPackageError.Version, null);
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(package[..4]);
            if (version >= 0x100)
            {
                return (KeySeedPackageError.Version, null);
            }

            byte[] iv = package.Slice(0x10, 0x10).ToArray();
            byte[] mac = package.Slice(0x20, 0x10).ToArray();
            byte[] body = package.Slice(0x80, 0x180).ToArray();

            if (!GcmDecrypt(bodyKey, iv, body, mac))
            {
                return (KeySeedPackageError.Mac, null);
            }

            byte[] signature = body.AsSpan(0, 0x100).ToArray();
            byte[] contentBytes = body.AsSpan(0x100, 0x80).ToArray();
            if (!VerifyPss(modulus, signature, contentBytes))
            {
                return (KeySeedPackageError.Signature, null);
            }

            KeySeedPackageContent content = new()
            {
                Unknown = contentBytes.AsSpan(0x00, 0x10).ToArray(),
                KeySeed = contentBytes.AsSpan(0x10, 0x10).ToArray(),
                InitialDataMac = contentBytes.AsSpan(0x20, 0x10).ToArray(),
                Challenge = contentBytes.AsSpan(0x30, 0x10).ToArray(),
                IsLocal = contentBytes[0x40],
            };

            if (!CryptographicOperations.FixedTimeEquals(content.Challenge, challenge))
            {
                return (KeySeedPackageError.Challenge, null);
            }

            return (KeySeedPackageError.None, content);
        }

        public static byte[] RawDeflate(ReadOnlySpan<byte> data)
        {
            using MemoryStream output = new();
            using (DeflateStream deflate = new(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(data);
            }

            return output.ToArray();
        }

        private sealed class RawBitReader
        {
            private readonly byte[] _data;
            private int _position;
            private int _bits;
            private int _bitCount;

            public RawBitReader(byte[] data)
            {
                _data = data;
            }

            public bool ReadBit(out int bit)
            {
                if (_bitCount == 0)
                {
                    if (_position >= _data.Length)
                    {
                        bit = 0;
                        return false;
                    }

                    _bits = _data[_position++];
                    _bitCount = 8;
                }

                bit = _bits & 1;
                _bits >>= 1;
                _bitCount--;
                return true;
            }

            public bool ReadBits(int count, out int value)
            {
                value = 0;
                for (int i = 0; i < count; i++)
                {
                    if (!ReadBit(out int bit))
                    {
                        return false;
                    }

                    value |= bit << i;
                }

                return true;
            }

            public void AlignByte()
            {
                _bits = 0;
                _bitCount = 0;
            }

            public bool ReadByte(out byte value)
            {
                if (_position >= _data.Length)
                {
                    value = 0;
                    return false;
                }

                value = _data[_position++];
                return true;
            }
        }

        private sealed class RawHuffman
        {
            private readonly int[] _count = new int[16];
            private readonly int[] _firstCode = new int[16];
            private readonly int[] _firstSymbol = new int[16];
            private readonly int[] _symbols;

            public bool IsEmpty => _symbols.Length == 0;

            public RawHuffman(ReadOnlySpan<byte> lengths)
            {
                foreach (byte length in lengths)
                {
                    if (length > 15)
                    {
                        throw new InvalidDataException();
                    }

                    if (length > 0)
                    {
                        _count[length]++;
                    }
                }

                int left = 1;
                for (int len = 1; len <= 15; len++)
                {
                    left = (left << 1) - _count[len];
                    if (left < 0)
                    {
                        throw new InvalidDataException();
                    }
                }

                _symbols = new int[lengths.Length - _count[0]];
                int code = 0;
                int index = 0;
                for (int len = 1; len <= 15; len++)
                {
                    code = (code + _count[len - 1]) << 1;
                    _firstCode[len] = code;
                    _firstSymbol[len] = index;
                    index += _count[len];
                }

                int[] next = new int[16];
                for (int len = 1; len <= 15; len++)
                {
                    next[len] = _firstCode[len];
                }

                for (int symbol = 0; symbol < lengths.Length; symbol++)
                {
                    int len = lengths[symbol];
                    if (len > 0)
                    {
                        _symbols[next[len]++ - _firstCode[len] + _firstSymbol[len]] = symbol;
                    }
                }
            }

            public int Decode(RawBitReader reader)
            {
                int code = 0;
                for (int len = 1; len <= 15; len++)
                {
                    if (!reader.ReadBit(out int bit))
                    {
                        return -1;
                    }

                    code = (code << 1) | bit;
                    int offset = code - _firstCode[len];
                    if (offset >= 0 && offset < _count[len])
                    {
                        return _symbols[_firstSymbol[len] + offset];
                    }
                }

                return -1;
            }
        }

        private static readonly int[] LengthBase =
        [
            3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
            35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258,
        ];

        private static readonly int[] LengthExtra =
        [
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
            3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
        ];

        private static readonly int[] DistanceBase =
        [
            1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
            257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577,
        ];

        private static readonly int[] DistanceExtra =
        [
            0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
            7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13,
        ];

        private static RawHuffman FixedLiteralTree()
        {
            byte[] lengths = new byte[288];
            for (int i = 0; i <= 143; i++) lengths[i] = 8;
            for (int i = 144; i <= 255; i++) lengths[i] = 9;
            for (int i = 256; i <= 279; i++) lengths[i] = 7;
            for (int i = 280; i <= 287; i++) lengths[i] = 8;
            return new RawHuffman(lengths);
        }

        private static RawHuffman FixedDistanceTree()
        {
            byte[] lengths = new byte[32];
            Array.Fill(lengths, (byte)5);
            return new RawHuffman(lengths);
        }

        public static byte[] RawInflate(ReadOnlySpan<byte> data, long sizeLimit)
        {
            try
            {
                RawBitReader reader = new(data.ToArray());
                using MemoryStream output = new();
                bool final;
                do
                {
                    if (!reader.ReadBits(1, out int finalBit) ||
                        !reader.ReadBits(2, out int blockType))
                    {
                        return null;
                    }

                    final = finalBit != 0;
                    if (blockType == 0)
                    {
                        reader.AlignByte();
                        if (!reader.ReadByte(out byte lenLow) ||
                            !reader.ReadByte(out byte lenHigh) ||
                            !reader.ReadByte(out byte nlenLow) ||
                            !reader.ReadByte(out byte nlenHigh))
                        {
                            return null;
                        }

                        int length = lenLow | (lenHigh << 8);
                        int nlength = nlenLow | (nlenHigh << 8);
                        if ((length ^ 0xffff) != nlength)
                        {
                            return null;
                        }

                        for (int i = 0; i < length; i++)
                        {
                            if (!reader.ReadByte(out byte value))
                            {
                                return null;
                            }

                            if (output.Length >= sizeLimit)
                            {
                                return null;
                            }

                            output.WriteByte(value);
                        }
                    }
                    else if (blockType is 1 or 2)
                    {
                        RawHuffman literal;
                        RawHuffman distance;
                        if (blockType == 1)
                        {
                            literal = FixedLiteralTree();
                            distance = FixedDistanceTree();
                        }
                        else
                        {
                            if (!reader.ReadBits(5, out int hlit) ||
                                !reader.ReadBits(5, out int hdist) ||
                                !reader.ReadBits(4, out int hclen))
                            {
                                return null;
                            }

                            int literalCount = hlit + 257;
                            int distanceCount = hdist + 1;
                            int codeLengthCount = hclen + 4;
                            if (literalCount > 286 || distanceCount > 32)
                            {
                                return null;
                            }

                            int[] order = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
                            byte[] codeLengths = new byte[19];
                            for (int i = 0; i < codeLengthCount; i++)
                            {
                                if (!reader.ReadBits(3, out int codeLength))
                                {
                                    return null;
                                }

                                codeLengths[order[i]] = (byte)codeLength;
                            }

                            RawHuffman codeTree = new(codeLengths);
                            byte[] lengths = new byte[literalCount + distanceCount];
                            int at = 0;
                            while (at < lengths.Length)
                            {
                                int symbol = codeTree.Decode(reader);
                                if (symbol < 0)
                                {
                                    return null;
                                }

                                if (symbol < 16)
                                {
                                    lengths[at++] = (byte)symbol;
                                }
                                else if (symbol == 16)
                                {
                                    if (at == 0 || !reader.ReadBits(2, out int extra))
                                    {
                                        return null;
                                    }

                                    int repeat = extra + 3;
                                    if (at + repeat > lengths.Length)
                                    {
                                        return null;
                                    }

                                    Array.Fill(lengths, lengths[at - 1], at, repeat);
                                    at += repeat;
                                }
                                else if (symbol == 17)
                                {
                                    if (!reader.ReadBits(3, out int extra))
                                    {
                                        return null;
                                    }

                                    int repeat = extra + 3;
                                    if (at + repeat > lengths.Length)
                                    {
                                        return null;
                                    }

                                    Array.Clear(lengths, at, repeat);
                                    at += repeat;
                                }
                                else if (symbol == 18)
                                {
                                    if (!reader.ReadBits(7, out int extra))
                                    {
                                        return null;
                                    }

                                    int repeat = extra + 11;
                                    if (at + repeat > lengths.Length)
                                    {
                                        return null;
                                    }

                                    Array.Clear(lengths, at, repeat);
                                    at += repeat;
                                }
                                else
                                {
                                    return null;
                                }
                            }

                            literal = new RawHuffman(lengths.AsSpan(0, literalCount));
                            distance = new RawHuffman(lengths.AsSpan(literalCount, distanceCount));
                        }

                        while (true)
                        {
                            int symbol = literal.Decode(reader);
                            if (symbol < 0)
                            {
                                return null;
                            }

                            if (symbol < 256)
                            {
                                if (output.Length >= sizeLimit)
                                {
                                    return null;
                                }

                                output.WriteByte((byte)symbol);
                            }
                            else if (symbol == 256)
                            {
                                break;
                            }
                            else
                            {
                                int lengthIndex = symbol - 257;
                                if (lengthIndex >= LengthBase.Length)
                                {
                                    return null;
                                }

                                if (!reader.ReadBits(LengthExtra[lengthIndex], out int lengthExtra))
                                {
                                    return null;
                                }

                                int length = LengthBase[lengthIndex] + lengthExtra;
                                int distanceSymbol = distance.IsEmpty ? -1 : distance.Decode(reader);
                                if (distanceSymbol < 0 || distanceSymbol >= DistanceBase.Length)
                                {
                                    return null;
                                }

                                if (!reader.ReadBits(DistanceExtra[distanceSymbol], out int distanceExtra))
                                {
                                    return null;
                                }

                                int distanceValue = DistanceBase[distanceSymbol] + distanceExtra;
                                if (distanceValue <= 0 || distanceValue > output.Length)
                                {
                                    return null;
                                }

                                long start = output.Position;
                                for (int i = 0; i < length; i++)
                                {
                                    if (output.Length >= sizeLimit)
                                    {
                                        return null;
                                    }

                                    long source = output.Length - distanceValue;
                                    output.Position = source;
                                    int value = output.ReadByte();
                                    output.Position = output.Length;
                                    output.WriteByte((byte)value);
                                }

                                _ = start;
                            }
                        }
                    }
                    else
                    {
                        return null;
                    }
                }
                while (!final);

                return output.ToArray();
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        public static byte[] EncryptStream(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ushort keyGeneration, ReadOnlySpan<byte> payload, out byte[] tag)
        {
            byte[] stream = new byte[0x20 + payload.Length + 0x10];
            BinaryPrimitives.WriteUInt32LittleEndian(stream.AsSpan(0, 4), 0x30534741); // "AGS0"
            BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(4, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(6, 2), keyGeneration);
            BinaryPrimitives.WriteUInt64LittleEndian(stream.AsSpan(8, 8), 0);
            iv.CopyTo(stream.AsSpan(0x10, 0x10));

            payload.CopyTo(stream.AsSpan(0x20));
            GcmEncrypt(key, iv, stream.AsSpan(0x20, payload.Length), out tag);
            tag.CopyTo(stream.AsSpan(0x20 + payload.Length, 0x10));
            return stream;
        }

        public static byte[] DecryptStream(ReadOnlySpan<byte> key, ReadOnlySpan<byte> stream)
        {
            if (stream.Length < 0x20 + 0x10)
            {
                return null;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(stream[..4]) != 0x30534741)
            {
                return null;
            }

            byte[] iv = stream.Slice(0x10, 0x10).ToArray();
            int payloadSize = stream.Length - 0x20 - 0x10;
            byte[] payload = stream.Slice(0x20, payloadSize).ToArray();
            byte[] tag = stream.Slice(0x20 + payloadSize, 0x10).ToArray();

            if (!GcmDecrypt(key, iv, payload, tag))
            {
                return null;
            }

            return payload;
        }
    }
}
