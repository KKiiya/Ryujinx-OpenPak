using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Ryujinx.OpenPak.Olsc
{
    public sealed class SaveTreeDir
    {
        public List<KeyValuePair<string, byte[]>> Files { get; } = [];
        public List<KeyValuePair<string, SaveTreeDir>> Dirs { get; } = [];

        public void Sort()
        {
            Files.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            Dirs.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            foreach (KeyValuePair<string, SaveTreeDir> sub in Dirs)
            {
                sub.Value.Sort();
            }
        }

        public static SaveTreeDir FromHostDirectory(string directory, int depth = 0)
        {
            if (depth > 64)
            {
                return null;
            }

            SaveTreeDir tree = new();
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(file);
                if (depth == 0 && name == ".yuzu_save_size")
                {
                    continue;
                }

                tree.Files.Add(new KeyValuePair<string, byte[]>(name, File.ReadAllBytes(file)));
            }

            foreach (string sub in Directory.EnumerateDirectories(directory))
            {
                SaveTreeDir child = FromHostDirectory(sub, depth + 1);
                if (child == null)
                {
                    return null;
                }

                tree.Dirs.Add(new KeyValuePair<string, SaveTreeDir>(Path.GetFileName(sub), child));
            }

            tree.Sort();
            return tree;
        }

        public static void WriteToHostDirectory(string directory, SaveTreeDir tree)
        {
            Directory.CreateDirectory(directory);
            foreach (KeyValuePair<string, byte[]> file in tree.Files)
            {
                File.WriteAllBytes(Path.Combine(directory, file.Key), file.Value);
            }

            foreach (KeyValuePair<string, SaveTreeDir> sub in tree.Dirs)
            {
                WriteToHostDirectory(Path.Combine(directory, sub.Key), sub.Value);
            }
        }
    }

    public struct SaveCoreGeometry
    {
        public uint BlockCount { get; set; }
        public long FatSize { get; set; }
        public long RawSize => (long)BlockCount * OlscSaveImageCore.BlockSize;
    }

    public delegate bool CoreRawReader(byte[] destination, int destinationOffset, int length, long rawOffset);

    public sealed class SaveCoreImage
    {
        public SaveCoreGeometry Geometry { get; set; }
        public byte[] Control { get; set; } = new byte[OlscSaveImageCore.ControlAreaSize];
        public byte[] Fat { get; set; } = [];
        public SortedDictionary<uint, byte[]> Blocks { get; } = [];

        public int ReadRaw(byte[] destination, int destinationOffset, int length, long offset)
        {
            long size = Geometry.RawSize;
            if (offset < 0 || offset >= size || length <= 0)
            {
                return 0;
            }

            long available = Math.Min(length, size - offset);
            int done = 0;
            int total = (int)available;
            while (done < total)
            {
                long position = offset + done;
                uint block = (uint)(position / OlscSaveImageCore.BlockSize);
                int inBlock = (int)(position % OlscSaveImageCore.BlockSize);
                int len = Math.Min((int)OlscSaveImageCore.BlockSize - inBlock, total - done);
                if (!Blocks.TryGetValue(block, out byte[] data))
                {
                    Array.Clear(destination, destinationOffset + done, len);
                }
                else
                {
                    Buffer.BlockCopy(data, inBlock, destination, destinationOffset + done, len);
                }

                done += len;
            }

            return done;
        }
    }

    public static class OlscSaveImageCore
    {
        public const long BlockSize = 0x4000;
        public const int ControlAreaSize = 0x48;
        public const int MaxNameLength = 0x40;

        private const uint SaveMagic = 0x45564153; // "SAVE"
        private const uint SaveVersion = 0x00060000;
        private const int FatHeaderOffset = 0x18;
        private const uint ListStart = 0x80000000;
        private const uint MultiBlock = 0x80000000;
        private const uint NoEnd = 0x80000000;
        private const uint IndexMask = 0x7fffffff;

        private const int TableEntrySize = 0x60;
        private const int KeyParent = 0x00;
        private const int KeyName = 0x04;
        private const int KeySize = 0x44;
        private const int ValueNextSibling = 0x44;
        private const int ValueDirNextDir = 0x48;
        private const int ValueDirNextFile = 0x4c;
        private const int ValueFileStartBlock = 0x48;
        private const int ValueFileLength = 0x4c;
        private const int EntryNext = 0x5c;
        private const uint EmptyFileStartBlock = 0x80000000;

        private static uint Get32(ReadOnlySpan<byte> b, int offset)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(offset, 4));
        }

        private static ulong Get64(ReadOnlySpan<byte> b, int offset)
        {
            return BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(offset, 8));
        }

        private static void Put32(Span<byte> b, int offset, uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(offset, 4), value);
        }

        private static void Put64(Span<byte> b, int offset, ulong value)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(offset, 8), value);
        }

        public static SaveCoreGeometry? CoreGeometryFor(long dataSize)
        {
            if (dataSize <= 0)
            {
                return null;
            }

            long blocks = (dataSize + BlockSize - 1) / BlockSize;
            if (blocks < 2 || blocks > 0x7ffffff)
            {
                return null;
            }

            SaveCoreGeometry geometry = new()
            {
                BlockCount = (uint)blocks,
                FatSize = ((blocks + 1) * 8 + BlockSize - 1) / BlockSize * BlockSize,
            };
            return geometry;
        }

        private sealed class AllocationTable
        {
            private readonly byte[] _buffer;
            private readonly uint _count;

            public AllocationTable(byte[] buffer, uint blockCount)
            {
                _buffer = buffer;
                _count = blockCount;
            }

            private uint Prev(uint index) => Get32(_buffer, (int)(index * 8));

            private uint Next(uint index) => Get32(_buffer, (int)(index * 8 + 4));

            private void Set(uint index, uint prev, uint next)
            {
                Put32(_buffer, (int)(index * 8), prev);
                Put32(_buffer, (int)(index * 8 + 4), next);
            }

            private void SetPrev(uint index, uint prev)
            {
                Put32(_buffer, (int)(index * 8), prev);
            }

            public void Format()
            {
                Set(0, 0, 1);
                Set(1, ListStart, _count < 2 ? 0 : MultiBlock);
                if (_count >= 2)
                {
                    Set(2, ListStart | 1, _count);
                    Set(_count, ListStart | 1, _count);
                }
            }

            public uint FreeBlocks()
            {
                uint total = 0;
                uint idx = Next(0);
                while (idx != 0 && total <= _count)
                {
                    uint next = Next(idx);
                    total += (next & MultiBlock) != 0 ? Next(idx + 1) - idx + 1 : 1;
                    idx = next & IndexMask;
                }

                return total;
            }

            public uint? Allocate(uint blocks)
            {
                uint head = Next(0);
                if (blocks == 0 || head == 0)
                {
                    return null;
                }

                uint headPrev = Prev(head);
                uint headNext = Next(head);
                uint taken;
                uint newFree;
                bool split = false;

                if ((headNext & MultiBlock) != 0)
                {
                    uint end = Next(head + 1);
                    uint length = end - head + 1;
                    if (blocks < length)
                    {
                        WriteSegment(head + blocks, head + blocks, end, headPrev, headNext & IndexMask);
                        taken = blocks;
                        newFree = head + blocks;
                        split = true;
                    }
                    else
                    {
                        taken = length;
                        newFree = headNext & IndexMask;
                    }
                }
                else
                {
                    taken = 1;
                    newFree = headNext;
                }

                if (taken < blocks)
                {
                    return null;
                }

                if (!split && newFree != 0)
                {
                    SetPrev(newFree, ListStart);
                }

                WriteSegment(head, head, taken == 1 ? NoEnd : head + taken - 1, ListStart, 0);
                Set(0, Prev(0), newFree);
                return head - 1;
            }

            public void Join(uint headBlock, uint newBlock)
            {
                uint head = headBlock + 1;
                uint added = newBlock + 1;
                uint addedPrev = Prev(added);
                uint tail = head;
                for (uint guard = 0; (Next(tail) & IndexMask) != 0 && guard <= _count; guard++)
                {
                    tail = Next(tail) & IndexMask;
                }

                uint tailPrev = Prev(tail);
                uint tailNext = Next(tail);
                SetPrev(head, addedPrev);
                Set(tail, tailPrev, (tailNext & MultiBlock) | added);
                SetPrev(added, tail);
            }

            private void WriteSegment(uint head, uint start, uint end, uint prev, uint next)
            {
                bool single = end == NoEnd || start == end;
                Set(start & IndexMask, start != head ? prev : ListStart, single ? next : next | MultiBlock);
                if ((next & IndexMask) != 0)
                {
                    SetPrev(next & IndexMask, start);
                }

                if (!single)
                {
                    Set(start + 1, start | ListStart, end);
                    if (start + 1 != end)
                    {
                        Set(end, start | ListStart, end);
                    }
                }
            }
        }

        private sealed class KeyValueTable
        {
            private readonly AllocationTable _fat;
            private readonly List<uint> _chain = [];
            private byte[] _bytes = new byte[BlockSize];

            public KeyValueTable(AllocationTable table, uint firstBlock)
            {
                _fat = table;
                _chain.Add(firstBlock);
            }

            private uint Capacity => (uint)(_bytes.Length / TableEntrySize);

            public Span<byte> Entry(uint index)
            {
                return _bytes.AsSpan((int)(index * TableEntrySize), TableEntrySize);
            }

            public void Initialize()
            {
                Array.Clear(_bytes, 0, TableEntrySize * 2);
                Put32(_bytes, 0, 2);
                Put32(_bytes, 4, Capacity);
            }

            public uint? Add(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
            {
                uint freeHead = Get32(_bytes, EntryNext);
                uint index;
                if (freeHead != 0)
                {
                    index = freeHead;
                    Put32(_bytes, EntryNext, Get32(Entry(index), EntryNext));
                }
                else
                {
                    uint length = Get32(_bytes, 0);
                    if (Get32(_bytes, 4) <= length)
                    {
                        uint? block = _fat.Allocate(1);
                        if (block == null)
                        {
                            return null;
                        }

                        _fat.Join(_chain[0], block.Value);
                        _chain.Add(block.Value);
                        Array.Resize(ref _bytes, _bytes.Length + (int)BlockSize);
                        Put32(_bytes, 4, Capacity);
                    }

                    Put32(_bytes, 0, length + 1);
                    index = length;
                }

                uint usedHead = Get32(Entry(1), EntryNext);
                Put32(Entry(1), EntryNext, index);
                Span<byte> entry = Entry(index);
                key.CopyTo(entry);
                value.CopyTo(entry.Slice(KeySize));
                Put32(entry, EntryNext, usedHead);
                return index;
            }

            public void Store(SortedDictionary<uint, byte[]> blocks)
            {
                for (int i = 0; i < _chain.Count; i++)
                {
                    byte[] block = new byte[BlockSize];
                    Buffer.BlockCopy(_bytes, i * (int)BlockSize, block, 0, (int)BlockSize);
                    blocks[_chain[i]] = block;
                }
            }
        }

        private static bool ValidName(string name)
        {
            return !string.IsNullOrEmpty(name) &&
                   System.Text.Encoding.UTF8.GetByteCount(name) <= MaxNameLength &&
                   name != "." && name != ".." &&
                   !name.Contains('/') && !name.Contains('\\') && !name.Contains('\0');
        }

        private static byte[] MakeKey(uint parent, string name)
        {
            byte[] key = new byte[KeySize];
            Put32(key, KeyParent, parent);
            if (!string.IsNullOrEmpty(name))
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(name);
                Buffer.BlockCopy(bytes, 0, key, KeyName, Math.Min(bytes.Length, MaxNameLength));
            }

            return key;
        }

        private sealed class CoreBuilder
        {
            private readonly SaveCoreImage _image;
            private readonly AllocationTable _fat;
            private KeyValueTable _dirs;
            private KeyValueTable _files;

            public string Error { get; private set; }

            public CoreBuilder(SaveCoreImage image)
            {
                _image = image;
                _fat = new AllocationTable(image.Fat, image.Geometry.BlockCount);
            }

            private bool Fail(string what)
            {
                Error = what;
                return false;
            }

            public bool Build(SaveTreeDir root)
            {
                uint n = _image.Geometry.BlockCount;
                Span<byte> header = _image.Control.AsSpan(FatHeaderOffset);
                Put64(header, 0x00, (ulong)BlockSize);
                Put64(header, 0x08, 0);
                Put64(header, 0x10, n);
                Put64(header, 0x18, 0);
                Put64(header, 0x20, n);
                _fat.Format();

                uint? dirBlock = _fat.Allocate(1);
                uint? fileBlock = _fat.Allocate(1);
                if (dirBlock == null || fileBlock == null)
                {
                    return Fail("the save is too small for its tables");
                }

                Put32(header, 0x28, dirBlock.Value);
                Put32(header, 0x2c, fileBlock.Value);
                _dirs = new KeyValueTable(_fat, dirBlock.Value);
                _files = new KeyValueTable(_fat, fileBlock.Value);
                _dirs.Initialize();
                _files.Initialize();

                byte[] zeroValue = new byte[0x18];
                uint? rootIndex = _dirs.Add(MakeKey(0, string.Empty), zeroValue);
                if (rootIndex == null)
                {
                    return Fail("the directory table is full");
                }

                if (!AddContents(root, rootIndex.Value))
                {
                    return false;
                }

                _dirs.Store(_image.Blocks);
                _files.Store(_image.Blocks);

                Put32(_image.Control, 0x00, SaveMagic);
                Put32(_image.Control, 0x04, SaveVersion);
                Put64(_image.Control, 0x08, n);
                Put64(_image.Control, 0x10, (ulong)BlockSize);
                return true;
            }

            private bool AddContents(SaveTreeDir dir, uint dirIndex)
            {
                List<KeyValuePair<string, byte[]>> sortedFiles = [.. dir.Files];
                sortedFiles.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                for (int i = 1; i < sortedFiles.Count; i++)
                {
                    if (sortedFiles[i - 1].Key == sortedFiles[i].Key)
                    {
                        return Fail("duplicate file name");
                    }
                }

                foreach (KeyValuePair<string, byte[]> file in sortedFiles)
                {
                    if (!AddFile(file.Key, file.Value, dirIndex))
                    {
                        return false;
                    }
                }

                List<KeyValuePair<string, SaveTreeDir>> sortedDirs = [.. dir.Dirs];
                sortedDirs.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                for (int i = 1; i < sortedDirs.Count; i++)
                {
                    if (sortedDirs[i - 1].Key == sortedDirs[i].Key)
                    {
                        return Fail("duplicate directory name");
                    }
                }

                foreach (KeyValuePair<string, SaveTreeDir> sub in sortedDirs)
                {
                    uint? subIndex = AddDirectory(sub.Key, dirIndex);
                    if (subIndex == null || !AddContents(sub.Value, subIndex.Value))
                    {
                        return false;
                    }
                }

                return true;
            }

            private uint? AddDirectory(string name, uint parent)
            {
                if (!ValidName(name))
                {
                    Fail("invalid directory name");
                    return null;
                }

                byte[] value = new byte[0x18];
                Put32(value, 0, Get32(_dirs.Entry(parent), ValueDirNextDir));
                uint? index = _dirs.Add(MakeKey(parent, name), value);
                if (index == null)
                {
                    Fail("the directory table is full");
                    return null;
                }

                Put32(_dirs.Entry(parent), ValueDirNextDir, index.Value);
                return index;
            }

            private bool AddFile(string name, byte[] data, uint parent)
            {
                if (!ValidName(name))
                {
                    return Fail("invalid file name");
                }

                uint startBlock = EmptyFileStartBlock;
                if (data.Length > 0)
                {
                    ulong blocks = ((ulong)data.Length + (ulong)BlockSize - 1) / (ulong)BlockSize;
                    if (blocks > _fat.FreeBlocks())
                    {
                        return Fail("the files do not fit the save's data size");
                    }

                    uint? first = _fat.Allocate((uint)blocks);
                    if (first == null)
                    {
                        return Fail("allocation failed");
                    }

                    startBlock = first.Value;
                    for (ulong i = 0; i < blocks; i++)
                    {
                        int offset = (int)(i * (ulong)BlockSize);
                        int length = Math.Min((int)BlockSize, data.Length - offset);
                        byte[] block = new byte[BlockSize];
                        Buffer.BlockCopy(data, offset, block, 0, length);
                        _image.Blocks[startBlock + (uint)i] = block;
                    }
                }

                byte[] value = new byte[0x18];
                Put32(value, 0, Get32(_dirs.Entry(parent), ValueDirNextFile));
                Put32(value, ValueFileStartBlock - ValueNextSibling, startBlock);
                Put64(value, ValueFileLength - ValueNextSibling, (ulong)data.Length);
                uint? index = _files.Add(MakeKey(parent, name), value);
                if (index == null)
                {
                    return Fail("the file table is full");
                }

                Put32(_dirs.Entry(parent), ValueDirNextFile, index.Value);
                return true;
            }
        }

        private sealed class CoreParser
        {
            private readonly ReadOnlyMemory<byte> _fat;
            private readonly uint _count;
            private readonly CoreRawReader _raw;
            private byte[] _dirTable;
            private byte[] _fileTable;

            public string Error { get; private set; }

            public CoreParser(ReadOnlyMemory<byte> fat, uint count, CoreRawReader raw)
            {
                _fat = fat;
                _count = count;
                _raw = raw;
            }

            private bool Fail(string what)
            {
                Error = what;
                return false;
            }

            private List<uint> Chain(uint block)
            {
                List<uint> blocks = [];
                uint idx = block + 1;
                bool first = true;
                while (idx != 0)
                {
                    if (idx > _count)
                    {
                        Fail("allocation table index out of range");
                        return null;
                    }

                    ReadOnlySpan<byte> fat = _fat.Span;
                    uint prev = Get32(fat, (int)(idx * 8));
                    uint next = Get32(fat, (int)(idx * 8 + 4));
                    if (first && prev != ListStart)
                    {
                        Fail("a list does not start at its first block");
                        return null;
                    }

                    first = false;
                    uint length = 1;
                    if ((next & MultiBlock) != 0)
                    {
                        if (idx + 1 > _count)
                        {
                            Fail("allocation table range out of range");
                            return null;
                        }

                        uint rangeStart = Get32(fat, (int)((idx + 1) * 8));
                        uint end = Get32(fat, (int)((idx + 1) * 8 + 4));
                        if (rangeStart != (idx | ListStart) || end < idx + 1 || end > _count)
                        {
                            Fail("invalid allocation table range entry");
                            return null;
                        }

                        length = end - idx + 1;
                    }

                    if (blocks.Count + length > _count)
                    {
                        Fail("allocation table cycle");
                        return null;
                    }

                    for (uint i = 0; i < length; i++)
                    {
                        blocks.Add(idx - 1 + i);
                    }

                    idx = next & IndexMask;
                }

                return blocks;
            }

            private byte[] ReadChain(List<uint> blocks, ulong length)
            {
                if (length > (ulong)blocks.Count * (ulong)BlockSize)
                {
                    Fail("a file is longer than its blocks");
                    return null;
                }

                byte[] output = new byte[(int)length];
                for (int i = 0; (ulong)i * (ulong)BlockSize < length; i++)
                {
                    int offset = (int)(i * BlockSize);
                    int len = Math.Min((int)BlockSize, output.Length - offset);
                    if (!_raw(output, offset, len, (long)blocks[i] * BlockSize))
                    {
                        Fail("short read of the block area");
                        return null;
                    }
                }

                return output;
            }

            public bool LoadTables(uint dirBlock, uint fileBlock)
            {
                return LoadTable(dirBlock, out _dirTable) && LoadTable(fileBlock, out _fileTable);
            }

            private bool LoadTable(uint block, out byte[] output)
            {
                output = null;
                List<uint> chain = Chain(block);
                if (chain == null)
                {
                    return false;
                }

                byte[] bytes = ReadChain(chain, (ulong)chain.Count * (ulong)BlockSize);
                if (bytes == null)
                {
                    return false;
                }

                uint length = Get32(bytes, 0);
                uint capacity = Get32(bytes, 4);
                if (length < 2 || length > capacity || capacity > (uint)(bytes.Length / TableEntrySize))
                {
                    return Fail("invalid key-value table header");
                }

                output = bytes;
                return true;
            }

            private ReadOnlySpan<byte> EntryOf(byte[] table, uint index)
            {
                return table.AsSpan((int)(index * TableEntrySize), TableEntrySize);
            }

            private bool InTable(byte[] table, uint index)
            {
                return index >= 2 && index < Get32(table, 0);
            }

            private List<uint> Used(byte[] table)
            {
                List<uint> output = [];
                uint idx = Get32(EntryOf(table, 1), EntryNext);
                while (idx != 0 && InTable(table, idx) && output.Count < Get32(table, 0))
                {
                    output.Add(idx);
                    idx = Get32(EntryOf(table, idx), EntryNext);
                }

                return output;
            }

            private static string NameOf(ReadOnlySpan<byte> entry)
            {
                ReadOnlySpan<byte> name = entry.Slice(KeyName, MaxNameLength);
                int end = name.IndexOf((byte)0);
                if (end < 0)
                {
                    end = name.Length;
                }

                return System.Text.Encoding.UTF8.GetString(name[..end]);
            }

            public SaveTreeDir Tree()
            {
                uint? root = null;
                foreach (uint idx in Used(_dirTable))
                {
                    ReadOnlySpan<byte> entry = EntryOf(_dirTable, idx);
                    if (Get32(entry, KeyParent) == 0 && entry[KeyName] == 0)
                    {
                        root = idx;
                        break;
                    }
                }

                if (root == null)
                {
                    Fail("no root directory");
                    return null;
                }

                SaveTreeDir tree = new();
                HashSet<uint> seen = [root.Value];
                if (!ReadDir(root.Value, tree, seen, 0))
                {
                    return null;
                }

                return tree;
            }

            private bool ReadDir(uint dirIndex, SaveTreeDir output, HashSet<uint> seen, int depth)
            {
                if (depth > 64)
                {
                    return Fail("directory tree too deep");
                }

                ReadOnlySpan<byte> dirEntry = EntryOf(_dirTable, dirIndex);
                HashSet<uint> seenFiles = [];
                uint f = Get32(dirEntry, ValueDirNextFile);
                while (f != 0)
                {
                    if (!InTable(_fileTable, f) || !seenFiles.Add(f))
                    {
                        return Fail("invalid file list");
                    }

                    ReadOnlySpan<byte> entry = EntryOf(_fileTable, f);
                    if (Get32(entry, KeyParent) != dirIndex)
                    {
                        return Fail("a file's parent does not match its directory");
                    }

                    uint start = Get32(entry, ValueFileStartBlock);
                    ulong length = Get64(entry, ValueFileLength);
                    byte[] data = [];
                    if (length != 0)
                    {
                        List<uint> chain = Chain(start);
                        if (chain == null)
                        {
                            return false;
                        }

                        data = ReadChain(chain, length);
                        if (data == null)
                        {
                            return false;
                        }
                    }

                    string name = NameOf(entry);
                    if (!ValidName(name))
                    {
                        return Fail("invalid file name in the image");
                    }

                    output.Files.Add(new KeyValuePair<string, byte[]>(name, data));
                    f = Get32(entry, ValueNextSibling);
                }

                uint d = Get32(dirEntry, ValueDirNextDir);
                while (d != 0)
                {
                    if (!InTable(_dirTable, d) || !seen.Add(d))
                    {
                        return Fail("invalid directory list");
                    }

                    ReadOnlySpan<byte> entry = EntryOf(_dirTable, d);
                    if (Get32(entry, KeyParent) != dirIndex)
                    {
                        return Fail("a directory's parent does not match");
                    }

                    string name = NameOf(entry);
                    if (!ValidName(name))
                    {
                        return Fail("invalid directory name in the image");
                    }

                    SaveTreeDir sub = new();
                    if (!ReadDir(d, sub, seen, depth + 1))
                    {
                        return false;
                    }

                    output.Dirs.Add(new KeyValuePair<string, SaveTreeDir>(name, sub));
                    d = Get32(entry, ValueNextSibling);
                }

                return true;
            }
        }

        public static SaveCoreImage BuildCore(SaveTreeDir root, SaveCoreGeometry geometry, out string error)
        {
            SaveCoreImage image = new()
            {
                Geometry = geometry,
                Fat = new byte[geometry.FatSize],
            };

            CoreBuilder builder = new(image);
            if (!builder.Build(root))
            {
                error = builder.Error;
                return null;
            }

            error = null;
            return image;
        }

        public static SaveTreeDir ParseCore(
            ReadOnlySpan<byte> control,
            ReadOnlySpan<byte> fat,
            CoreRawReader raw,
            ulong rawSize,
            out string error)
        {
            error = null;

            if (control.Length < ControlAreaSize)
            {
                error = "control area too small";
                return null;
            }

            if (Get32(control, 0) != SaveMagic)
            {
                error = "no SAVE header";
                return null;
            }

            if ((Get32(control, 4) >> 16) != (SaveVersion >> 16))
            {
                error = "unsupported SAVE version";
                return null;
            }

            ulong blockCount = Get64(control, 0x08);
            ulong blockSize = Get64(control, 0x10);
            ReadOnlySpan<byte> header = control.Slice(FatHeaderOffset);
            if (blockSize != (ulong)BlockSize || Get64(header, 0) != (ulong)BlockSize ||
                blockCount < 2 || blockCount > 0x7ffffff ||
                Get64(header, 0x10) != blockCount || Get64(header, 0x20) != blockCount ||
                Get64(header, 0x08) != 0 || Get64(header, 0x18) != 0)
            {
                error = "unexpected core geometry";
                return null;
            }

            uint n = (uint)blockCount;
            if (fat.Length < ((long)n + 1) * 8)
            {
                error = "allocation table too small";
                return null;
            }

            if (rawSize < blockCount * (ulong)BlockSize)
            {
                error = "block area too small";
                return null;
            }

            CoreParser parser = new(fat.ToArray(), n, raw);
            if (!parser.LoadTables(Get32(header, 0x28), Get32(header, 0x2c)))
            {
                error = parser.Error;
                return null;
            }

            SaveTreeDir tree = parser.Tree();
            error = tree == null ? parser.Error : null;
            return tree;
        }
    }

    public sealed class SaveImageParameters
    {
        public byte HashAlgorithm { get; init; }
        public bool HashSaltEnabled { get; init; }
        public byte[] IntegritySeed { get; init; } = new byte[0x20];
    }

    public struct SaveGeometry
    {
        public long DataSize { get; set; }
        public long JournalSize { get; set; }
        public byte SaveDataType { get; set; }
    }

    public sealed class ExportedSaveImage
    {
        public SaveImageParameters Parameters { get; init; }
        public byte[] Stream { get; init; }
    }

    public static class OlscSaveImage
    {
        public const int ThumbnailSize = 0x40060;

        private static bool HasThumbnail(byte saveDataType)
        {
            return saveDataType == 0 || saveDataType == 1 || saveDataType == 3;
        }

        private struct StreamLayout
        {
            public long Thumbnail;
            public long ControlOffset;
            public long FatOffset;
            public long Padding;
            public long RawOffset;
            public long Total;
        }

        private static StreamLayout LayoutFor(SaveCoreGeometry geometry, byte saveDataType)
        {
            StreamLayout layout = new();
            layout.Thumbnail = HasThumbnail(saveDataType) ? ThumbnailSize : 0;
            layout.ControlOffset = layout.Thumbnail;
            layout.FatOffset = layout.ControlOffset + OlscSaveImageCore.ControlAreaSize;
            long beforePad = layout.FatOffset + geometry.FatSize;
            layout.Padding = (0 - beforePad) & (OlscSaveImageCore.BlockSize - 1);
            layout.RawOffset = beforePad + layout.Padding;
            layout.Total = layout.RawOffset + geometry.RawSize;
            return layout;
        }

        private static byte[] SeedFor(SaveCoreImage image)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(image.Control);
            hash.AppendData(image.Fat);
            byte[] index = new byte[4];
            foreach (KeyValuePair<uint, byte[]> block in image.Blocks)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(index, block.Key);
                hash.AppendData(index);
                hash.AppendData(block.Value);
            }

            return hash.GetHashAndReset();
        }

        public static ExportedSaveImage ExportSaveImage(SaveTreeDir tree, SaveGeometry geometry, ReadOnlySpan<byte> thumbnail = default)
        {
            SaveCoreGeometry? coreGeometry = OlscSaveImageCore.CoreGeometryFor(geometry.DataSize);
            if (tree == null || coreGeometry == null)
            {
                return null;
            }

            SaveCoreImage image = OlscSaveImageCore.BuildCore(tree, coreGeometry.Value, out _);
            if (image == null)
            {
                return null;
            }

            StreamLayout layout = LayoutFor(coreGeometry.Value, geometry.SaveDataType);
            if (layout.Total > int.MaxValue)
            {
                return null;
            }

            byte[] stream = new byte[(int)layout.Total];
            if (layout.Thumbnail > 0 && thumbnail.Length > 0)
            {
                thumbnail[..Math.Min(thumbnail.Length, (int)layout.Thumbnail)].CopyTo(stream.AsSpan(0, (int)layout.Thumbnail));
            }

            image.Control.CopyTo(stream.AsSpan((int)layout.ControlOffset, OlscSaveImageCore.ControlAreaSize));
            image.Fat.CopyTo(stream.AsSpan((int)layout.FatOffset, image.Fat.Length));
            foreach (KeyValuePair<uint, byte[]> block in image.Blocks)
            {
                long offset = layout.RawOffset + (long)block.Key * OlscSaveImageCore.BlockSize;
                if (offset >= 0 && offset + block.Value.Length <= stream.Length)
                {
                    block.Value.CopyTo(stream, (int)offset);
                }
            }

            return new ExportedSaveImage
            {
                Parameters = new SaveImageParameters
                {
                    HashAlgorithm = 0,
                    HashSaltEnabled = true,
                    IntegritySeed = SeedFor(image),
                },
                Stream = stream,
            };
        }

        public static bool ImportSaveImage(byte[] stream, SaveGeometry geometry, out SaveTreeDir tree, out byte[] thumbnail)
        {
            tree = null;
            thumbnail = null;
            SaveCoreGeometry? coreGeometry = OlscSaveImageCore.CoreGeometryFor(geometry.DataSize);
            if (stream == null || coreGeometry == null)
            {
                return false;
            }

            StreamLayout layout = LayoutFor(coreGeometry.Value, geometry.SaveDataType);
            if (stream.Length < layout.Total)
            {
                return false;
            }

            ReadOnlySpan<byte> control = stream.AsSpan((int)layout.ControlOffset, OlscSaveImageCore.ControlAreaSize);
            ReadOnlySpan<byte> fat = stream.AsSpan((int)layout.FatOffset, (int)coreGeometry.Value.FatSize);
            bool Raw(byte[] destination, int destinationOffset, int length, long rawOffset)
            {
                long offset = layout.RawOffset + rawOffset;
                if (rawOffset < 0 || offset < 0 || offset + length > stream.Length)
                {
                    return false;
                }

                Buffer.BlockCopy(stream, (int)offset, destination, destinationOffset, length);
                return true;
            }

            tree = OlscSaveImageCore.ParseCore(control, fat, Raw, (ulong)coreGeometry.Value.RawSize, out _);
            if (tree == null)
            {
                return false;
            }

            byte[] thumb = new byte[(int)layout.Thumbnail];
            if (layout.Thumbnail > 0)
            {
                Buffer.BlockCopy(stream, 0, thumb, 0, (int)layout.Thumbnail);
            }

            thumbnail = thumb;
            return true;
        }
    }
}
