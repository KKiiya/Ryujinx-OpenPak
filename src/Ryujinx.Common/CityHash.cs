using System.Buffers.Binary;

namespace Ryujinx.Common
{
    // CityHash128, by Geoff Pike and Jyrki Alakuijala (MIT).
    public static class CityHash
    {
        private const ulong K0 = 0xc3a5c85c97cb3127UL;
        private const ulong K1 = 0xb492b66fbe98f273UL;
        private const ulong K2 = 0x9ae16a3b2f90404fUL;

        private static ulong Fetch64(System.ReadOnlySpan<byte> data, int offset)
        {
            return BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        }

        private static uint Fetch32(System.ReadOnlySpan<byte> data, int offset)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        }

        private static ulong Rotate(ulong value, int shift)
        {
            return shift == 0 ? value : (value >> shift) | (value << (64 - shift));
        }

        private static ulong ShiftMix(ulong value)
        {
            return value ^ (value >> 47);
        }

        private static ulong Hash128to64(ulong low, ulong high)
        {
            unchecked
            {
                const ulong mul = 0x9ddfea08eb382d69UL;

                ulong a = (low ^ high) * mul;
                a ^= a >> 47;

                ulong b = (high ^ a) * mul;
                b ^= b >> 47;
                b *= mul;

                return b;
            }
        }

        private static ulong HashLen16(ulong u, ulong v)
        {
            return Hash128to64(u, v);
        }

        private static ulong HashLen16(ulong u, ulong v, ulong mul)
        {
            unchecked
            {
                ulong a = (u ^ v) * mul;
                a ^= a >> 47;

                ulong b = (v ^ a) * mul;
                b ^= b >> 47;
                b *= mul;

                return b;
            }
        }

        private static ulong HashLen0to16(System.ReadOnlySpan<byte> data)
        {
            int length = data.Length;

            unchecked
            {
                if (length >= 8)
                {
                    ulong mul = K2 + (ulong)length * 2;
                    ulong a = Fetch64(data, 0) + K2;
                    ulong b = Fetch64(data, length - 8);
                    ulong c = Rotate(b, 37) * mul + a;
                    ulong d = (Rotate(a, 25) + b) * mul;

                    return HashLen16(c, d, mul);
                }

                if (length >= 4)
                {
                    ulong mul = K2 + (ulong)length * 2;
                    ulong a = Fetch32(data, 0);

                    return HashLen16((ulong)length + (a << 3), Fetch32(data, length - 4), mul);
                }

                if (length > 0)
                {
                    byte a = data[0];
                    byte b = data[length >> 1];
                    byte c = data[length - 1];
                    uint y = (uint)(a + (b << 8));
                    uint z = (uint)(length + (c << 2));

                    return ShiftMix((ulong)y * K2 ^ (ulong)z * K0) * K2;
                }

                return K2;
            }
        }

        private static (ulong First, ulong Second) WeakHashLen32WithSeeds(
            ulong w,
            ulong x,
            ulong y,
            ulong z,
            ulong a,
            ulong b)
        {
            unchecked
            {
                a += w;
                b = Rotate(b + a + z, 21);

                ulong c = a;

                a += x;
                a += y;
                b += Rotate(a, 44);

                return (a + z, b + c);
            }
        }

        private static (ulong First, ulong Second) WeakHashLen32WithSeeds(
            System.ReadOnlySpan<byte> data,
            int offset,
            ulong a,
            ulong b)
        {
            return WeakHashLen32WithSeeds(
                Fetch64(data, offset),
                Fetch64(data, offset + 8),
                Fetch64(data, offset + 16),
                Fetch64(data, offset + 24),
                a,
                b);
        }

        private static (ulong First, ulong Second) CityMurmur(
            System.ReadOnlySpan<byte> data,
            ulong seed0,
            ulong seed1)
        {
            int length = data.Length;
            int offset = 0;

            ulong a = seed0;
            ulong b = seed1;
            ulong c = 0;
            ulong d = 0;
            long left = (long)length - 16;

            unchecked
            {
                if (left <= 0)
                {
                    a = ShiftMix(a * K1) * K1;
                    c = b * K1 + HashLen0to16(data);
                    d = ShiftMix(a + (length >= 8 ? Fetch64(data, 0) : c));
                }
                else
                {
                    c = HashLen16(Fetch64(data, length - 8) + K1, a);
                    d = HashLen16(b + (ulong)length, c + Fetch64(data, length - 16));

                    a += d;

                    do
                    {
                        a ^= ShiftMix(Fetch64(data, offset) * K1) * K1;
                        a *= K1;
                        b ^= a;
                        c ^= ShiftMix(Fetch64(data, offset + 8) * K1) * K1;
                        c *= K1;
                        d ^= c;

                        offset += 16;
                        left -= 16;
                    }
                    while (left > 0);
                }

                a = HashLen16(a, c);
                b = HashLen16(d, b);

                return (a ^ b, HashLen16(b, a));
            }
        }

        private static (ulong First, ulong Second) CityHash128WithSeed(
            System.ReadOnlySpan<byte> data,
            ulong seed0,
            ulong seed1)
        {
            int length = data.Length;

            if (length < 128)
            {
                return CityMurmur(data, seed0, seed1);
            }

            int offset = 0;

            unchecked
            {
                ulong x = seed0;
                ulong y = seed1;
                ulong z = (ulong)length * K1;

                (ulong First, ulong Second) v = (
                    Rotate(y ^ K1, 49) * K1 + Fetch64(data, 0),
                    0);
                v.Second = Rotate(v.First, 42) * K1 + Fetch64(data, 8);

                (ulong First, ulong Second) w = (
                    Rotate(y + z, 35) * K1 + x,
                    Rotate(x + Fetch64(data, 88), 53) * K1);

                do
                {
                    x = Rotate(x + y + v.First + Fetch64(data, offset + 8), 37) * K1;
                    y = Rotate(y + v.Second + Fetch64(data, offset + 48), 42) * K1;
                    x ^= w.Second;
                    y += v.First + Fetch64(data, offset + 40);
                    z = Rotate(z + w.First, 33) * K1;
                    v = WeakHashLen32WithSeeds(data, offset, v.Second * K1, x + w.First);
                    w = WeakHashLen32WithSeeds(data, offset + 32, z + w.Second, y + Fetch64(data, offset + 16));
                    (z, x) = (x, z);

                    offset += 64;

                    x = Rotate(x + y + v.First + Fetch64(data, offset + 8), 37) * K1;
                    y = Rotate(y + v.Second + Fetch64(data, offset + 48), 42) * K1;
                    x ^= w.Second;
                    y += v.First + Fetch64(data, offset + 40);
                    z = Rotate(z + w.First, 33) * K1;
                    v = WeakHashLen32WithSeeds(data, offset, v.Second * K1, x + w.First);
                    w = WeakHashLen32WithSeeds(data, offset + 32, z + w.Second, y + Fetch64(data, offset + 16));
                    (z, x) = (x, z);

                    offset += 64;
                    length -= 128;
                }
                while (length >= 128);

                x += Rotate(v.First + z, 49) * K0;
                y = y * K0 + Rotate(w.Second, 37);
                z = z * K0 + Rotate(w.First, 27);

                w.First *= 9;
                v.First *= K0;

                for (int tailDone = 0; tailDone < length;)
                {
                    tailDone += 32;
                    y = Rotate(x + y, 42) * K0 + v.Second;
                    w.First += Fetch64(data, offset + length - tailDone + 16);
                    x = x * K0 + w.First;
                    z += w.Second + Fetch64(data, offset + length - tailDone);
                    w.Second += v.First;
                    v = WeakHashLen32WithSeeds(
                        data,
                        offset + length - tailDone,
                        v.First + z,
                        v.Second);
                    v.First *= K0;
                }

                x = HashLen16(x, v.First);
                y = HashLen16(y + z, w.First);

                return (
                    HashLen16(x + v.Second, w.Second) + y,
                    HashLen16(x + w.Second, y + v.Second));
            }
        }

        public static (ulong First, ulong Second) Hash128(System.ReadOnlySpan<byte> data)
        {
            unchecked
            {
                if (data.Length >= 16)
                {
                    return CityHash128WithSeed(
                        data[16..],
                        Fetch64(data, 0),
                        Fetch64(data, 8) + K0);
                }

                return CityHash128WithSeed(data, K0, K1);
            }
        }
    }
}
