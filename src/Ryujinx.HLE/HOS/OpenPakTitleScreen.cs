using LibHac.Common;
using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.FsSystem;
using LibHac.Tools.Fs;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.RomFs;
using Ryujinx.Common.Logging;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Ryujinx.HLE.HOS
{
    public static class OpenPakTitleScreen
    {
        private const ulong Splatoon3 = 0x0100C2500FC20000;
        private const string LayoutPath = "/Layout/Plz_Title_00.Nin_NX_NVN.blarc.zs";
        private const string NormalLogo = "Logo_00";
        private const int MaxBlockBytes = 4 << 20;
        private const uint Bc7Srgb = 0x2006;

        private static readonly Dictionary<string, string> _injected = new(StringComparer.OrdinalIgnoreCase)
        {
            ["lovefest"] = "lovefest",
        };

        private static readonly Dictionary<string, string> _variants = new(StringComparer.OrdinalIgnoreCase)
        {
            ["splatoween"] = "Logo_02",
            ["frosty"] = "Logo_03",
            ["spring"] = "Logo_04",
            ["summer"] = "Logo_05",
            ["grand"] = "Logo_06",
        };

        public static string RequestedVariant { get; set; }

        private static bool _requestLoaded;

        private static string RequestFromServer()
        {
            return null;
        }

        private static string RequestedLogo()
        {
            string key = RequestedVariant;

            if (string.IsNullOrWhiteSpace(key))
            {
                key = Environment.GetEnvironmentVariable("OPENPAK_LOGO_TITRE");
            }

            if (string.IsNullOrWhiteSpace(key) && !_requestLoaded)
            {
                _requestLoaded = true;
                key = RequestFromServer();
            }

            if (string.IsNullOrWhiteSpace(key) || key.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            key = key.Trim();

            if (_injected.ContainsKey(key))
            {
                return key;
            }

            return _variants.TryGetValue(key, out string logo) ? logo : null;
        }

        public static IStorage Apply(ulong applicationId, IStorage baseStorage)
        {
            Logger.Info?.Print(LogClass.ModLoader,
                $"[OpenPak] title screen: apply for {applicationId:X16} (romfs {(baseStorage == null ? "absent" : "present")})");

            if (applicationId != Splatoon3 || baseStorage == null)
            {
                return baseStorage;
            }

            string logo = RequestedLogo();

            Logger.Info?.Print(LogClass.ModLoader,
                $"[OpenPak] title screen: requested={RequestedVariant ?? "(none)"} env={Environment.GetEnvironmentVariable("OPENPAK_LOGO_TITRE") ?? "(none)"} -> {logo ?? "no swap"}");

            if (logo == null)
            {
                return baseStorage;
            }

            try
            {
                return SwapLogo(baseStorage, logo);
            }
            catch (Exception e)
            {
                Logger.Warning?.Print(LogClass.ModLoader,
                    $"[OpenPak] title screen: swap aborted ({e.GetType().Name}: {e.Message}); keeping the original romfs");

                return baseStorage;
            }
        }

        private static IStorage SwapLogo(IStorage baseStorage, string logo)
        {
            RomFsFileSystem baseRom = new(baseStorage);

            byte[] compressed = ReadFile(baseRom, LayoutPath);
            if (compressed == null)
            {
                Logger.Info?.Print(LogClass.ModLoader,
                    $"[OpenPak] title screen: {LayoutPath} is missing from the game; nothing to do");

                return baseStorage;
            }

            ulong announced = ZstdSharp.Decompressor.GetDecompressedSize(compressed);
            int limit = announced > 0 && announced < (ulong)(64 << 20) ? (int)announced : 64 << 20;

            byte[] plain;
            using (ZstdSharp.Decompressor decompressor = new())
            {
                plain = decompressor.Unwrap(compressed, limit).ToArray();
            }

            Logger.Info?.Print(LogClass.ModLoader,
                $"[OpenPak] title screen: {compressed.Length} bytes compressed -> {plain.Length} bytes decompressed");

            int sizeBefore = plain.Length;

            bool applied = _injected.TryGetValue(logo, out string resource)
                ? InjectLogo(plain, resource, out string reason)
                : SwapTextures(plain, NormalLogo, logo, out reason);

            if (!applied)
            {
                Logger.Info?.Print(LogClass.ModLoader,
                    $"[OpenPak] title screen: {reason}; keeping the original romfs");

                return baseStorage;
            }

            if (plain.Length != sizeBefore)
            {
                throw new InvalidOperationException("the decompressed size changed");
            }

            byte[] recompressed;
            using (ZstdSharp.Compressor compressor = new(15))
            {
                recompressed = compressor.Wrap(plain).ToArray();
            }

            RomFsBuilder builder = new();
            builder.AddFile(LayoutPath, new StorageFile(new MemoryStorage(recompressed), OpenMode.Read));

            foreach (DirectoryEntryEx entry in baseRom.EnumerateEntries()
                         .Where(f => f.Type == DirectoryEntryType.File && f.FullPath != LayoutPath)
                         .OrderBy(f => f.FullPath, StringComparer.Ordinal))
            {
                using UniqueRef<IFile> file = new();

                baseRom.OpenFile(ref file.Ref, entry.FullPath.ToU8Span(), OpenMode.Read).ThrowIfFailure();
                builder.AddFile(entry.FullPath, file.Release());
            }

            Logger.Info?.Print(LogClass.ModLoader,
                $"[OpenPak] title screen: {NormalLogo} <-> {logo} ({sizeBefore} bytes unchanged)");

            return builder.Build();
        }

        private static byte[] ReadFile(RomFsFileSystem fs, string path)
        {
            using UniqueRef<IFile> file = new();

            if (fs.OpenFile(ref file.Ref, path.ToU8Span(), OpenMode.Read).IsFailure())
            {
                return null;
            }

            file.Get.GetSize(out long size).ThrowIfFailure();

            byte[] data = new byte[size];
            file.Get.Read(out long read, 0, data, ReadOption.None).ThrowIfFailure();

            return read == size ? data : null;
        }

        private readonly struct Texture
        {
            public readonly int Offset;
            public readonly int Bytes;
            public readonly uint Format;
            public readonly uint Width;
            public readonly uint Height;
            public readonly int Brti;

            public Texture(int offset, int bytes, uint format, uint width, uint height, int brti)
            {
                Offset = offset;
                Bytes = bytes;
                Format = format;
                Width = width;
                Height = height;
                Brti = brti;
            }
        }

        private static bool SwapTextures(byte[] plain, string nameA, string nameB, out string reason)
        {
            Dictionary<string, Texture> textures = IndexTextures(plain);

            if (!textures.TryGetValue(nameA, out Texture a) || !textures.TryGetValue(nameB, out Texture b))
            {
                reason = $"{nameA} or {nameB} not found; {textures.Count} texture(s) found: "
                    + string.Join(", ", textures.Keys.Take(20));

                return false;
            }

            if (a.Bytes != b.Bytes)
            {
                reason = $"different sizes ({a.Bytes} and {b.Bytes}); swap refused";

                return false;
            }

            if (a.Bytes <= 0 || a.Bytes > MaxBlockBytes)
            {
                reason = $"unexpected block size ({a.Bytes} bytes)";

                return false;
            }

            if (a.Width != b.Width || a.Height != b.Height || a.Format != b.Format)
            {
                reason = "different dimensions or formats";

                return false;
            }

            int n = a.Bytes;
            byte[] buffer = new byte[n];
            Buffer.BlockCopy(plain, a.Offset, buffer, 0, n);
            Buffer.BlockCopy(plain, b.Offset, plain, a.Offset, n);
            Buffer.BlockCopy(buffer, 0, plain, b.Offset, n);

            reason = null;

            return true;
        }

        private static bool InjectLogo(byte[] plain, string resource, out string reason)
        {
            byte[] block = ReadResource(resource);
            if (block == null)
            {
                reason = $"resource {resource} not found in the emulator";

                return false;
            }

            Dictionary<string, Texture> textures = IndexTextures(plain);
            if (!textures.TryGetValue(NormalLogo, out Texture target))
            {
                reason = $"{NormalLogo} not found; {textures.Count} texture(s) found";

                return false;
            }

            if (block.Length != target.Bytes)
            {
                reason = $"the injected logo is {block.Length} bytes, the slot reserves {target.Bytes}";

                return false;
            }

            Buffer.BlockCopy(block, 0, plain, target.Offset, block.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(target.Brti + 0x1C, 4), Bc7Srgb);

            Logger.Info?.Print(LogClass.ModLoader,
                $"[OpenPak] title screen: injected logo placed in {NormalLogo} ({block.Length} bytes, format -> BC7)");

            reason = null;

            return true;
        }

        private static byte[] ReadResource(string name)
        {
            byte[] compressed = name == "lovefest" ? OpenPakLogoLoveFest.Zstd() : null;
            if (compressed == null)
            {
                return null;
            }

            ulong announced = ZstdSharp.Decompressor.GetDecompressedSize(compressed);
            int limit = announced > 0 && announced < (ulong)(16 << 20) ? (int)announced : 16 << 20;

            using ZstdSharp.Decompressor decompressor = new();

            return decompressor.Unwrap(compressed, limit).ToArray();
        }

        private static Dictionary<string, Texture> IndexTextures(byte[] data)
        {
            Dictionary<string, Texture> result = new(StringComparer.Ordinal);

            int bntx = Find(data, "BNTX"u8);
            if (bntx < 0)
            {
                return result;
            }

            int nx = bntx + 0x20;
            if (!Matches(data, nx, "NX  "u8))
            {
                return result;
            }

            uint count = U32(data, nx + 4);
            long table = bntx + (long)U64(data, nx + 8);

            for (uint i = 0; i < count; i++)
            {
                long p = bntx + (long)U64(data, (int)(table + i * 8));
                if (p < 0 || p + 0x78 > data.Length || !Matches(data, (int)p, "BRTI"u8))
                {
                    continue;
                }

                long namePtr = bntx + (long)U64(data, (int)(p + 0x60));
                if (namePtr < 0 || namePtr + 2 > data.Length)
                {
                    continue;
                }

                int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)namePtr, 2));
                if (length <= 0 || namePtr + 2 + length > data.Length)
                {
                    continue;
                }

                string name = Encoding.ASCII.GetString(data, (int)namePtr + 2, length);

                int caret = name.IndexOf('^');
                if (caret > 0)
                {
                    name = name[..caret];
                }

                long indirection = (long)U64(data, (int)(p + 0x70));
                if (indirection == 0 || bntx + indirection + 8 > data.Length)
                {
                    continue;
                }

                long offset = bntx + (long)U64(data, (int)(bntx + indirection));
                int bytes = (int)U32(data, (int)(p + 0x50));

                if (offset < 0 || bytes <= 0 || offset + bytes > data.Length)
                {
                    continue;
                }

                result[name] = new Texture((int)offset, bytes,
                    U32(data, (int)(p + 0x1C)), U32(data, (int)(p + 0x24)), U32(data, (int)(p + 0x28)), (int)p);
            }

            return result;
        }

        private static int Find(byte[] data, ReadOnlySpan<byte> pattern)
        {
            return data.AsSpan().IndexOf(pattern);
        }

        private static bool Matches(byte[] data, int position, ReadOnlySpan<byte> pattern)
        {
            return position >= 0
                && position + pattern.Length <= data.Length
                && data.AsSpan(position, pattern.Length).SequenceEqual(pattern);
        }

        private static uint U32(byte[] d, int p) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p, 4));

        private static ulong U64(byte[] d, int p) => BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p, 8));
    }
}
