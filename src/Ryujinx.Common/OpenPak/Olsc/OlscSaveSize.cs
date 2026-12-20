namespace Ryujinx.OpenPak.Olsc
{
    public static class OlscSaveSize
    {
        private const long BlockSize = 0x4000;
        private const long ExpandMax = 1;

        private static long Align(long value, long alignment)
        {
            return (value + alignment - 1) & -alignment;
        }

        private static long Align512(long value)
        {
            return Align(value, 0x200);
        }

        private static (long Master, long[] Levels) Ivfc(long data, int levels)
        {
            long[] level = new long[6];
            level[levels] = Align(data, BlockSize);
            for (int i = levels - 1; i > 1; i--)
            {
                level[i] = Align(level[i + 1] / BlockSize * 0x20, BlockSize);
            }

            long[] stored = new long[4];
            for (int i = 2; i < levels; i++)
            {
                stored[i - 2] = level[i];
            }

            return (level[2] / BlockSize * 0x20, stored);
        }

        public static long? Query(long dataSize, long journalSize)
        {
            if (dataSize <= 0 || journalSize < 0)
            {
                return null;
            }

            long cd = (dataSize + BlockSize - 1) / BlockSize;
            long cj = (journalSize + BlockSize - 1) / BlockSize;
            long table = cd * 8;
            long physical = ((cd + cj + 0x1f) >> 3) & 0x1ffffffc;
            long virtualBitmap = ((cd + 0x1f) >> 3) & 0x1ffffffc;
            long fat = Align((cd + 1) * 8, BlockSize);
            (long journalMaster, long[] journalLevel) = Ivfc(cd * BlockSize, 5);
            if (journalMaster != 0x20 || journalLevel[0] != BlockSize)
            {
                return null;
            }

            (_, long[] fatTreeLevel) = Ivfc(fat, 4);
            long meta = Align512(table) + Align512(physical) + Align512(virtualBitmap) +
                        Align512(physical) + Align512(fat) + Align512(BlockSize) +
                        Align512(journalLevel[1]) + Align512(journalLevel[2]) +
                        Align512(fatTreeLevel[0]) + Align512(fatTreeLevel[1]);
            long duplexed = Align(meta, BlockSize);
            long bitmap = Align(((duplexed / BlockSize + 0x1ff) >> 3) & 0x3fffffc0, BlockSize);
            long main = Align(cd * BlockSize + cj * BlockSize + 2 * (Align512(bitmap) + Align512(duplexed)), BlockSize);

            static long RemapTable(long n)
            {
                return (n + (n - 1) / 2) * 0x20;
            }

            long header = 0x8000 + Align(RemapTable(5 * ExpandMax + 5), BlockSize) +
                          Align(RemapTable(10 + 10 * ExpandMax), BlockSize);
            return header + main;
        }
    }
}
