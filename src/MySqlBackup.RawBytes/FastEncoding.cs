using System;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace MySqlBackup.RawBytes
{
    // Single-pass encoders writing into a caller-reserved array. The caller guarantees
    // 2 * length + Overhead free bytes at "at"; output is identical to SqlEncoding.Value.
    internal static unsafe class FastEncoding
    {
        // NULL, quotes, X'' and the longest geometry wrapper, plus slack for whole-vector stores.
        internal const int Overhead = 96;
        static readonly byte[] EscapeTable = BuildEscapes();
        static readonly ushort[] HexTable = BuildHex();
        static byte[] BuildEscapes() { var t = new byte[256]; for (int i = 0; i < 256; i++) t[i] = SqlEncoding.Escape((byte)i); return t; }
        static ushort[] BuildHex()
        {
            var t = new ushort[256]; const string h = "0123456789ABCDEF";
            var pair = new byte[2];
            for (int i = 0; i < 256; i++) { pair[0] = (byte)h[i >> 4]; pair[1] = (byte)h[i & 15]; t[i] = BitConverter.ToUInt16(pair, 0); }
            return t;
        }

        /// <summary>Copies while escaping; returns the new end position.</summary>
        internal static byte* Text(byte* s, int length, byte* d)
        { *d++ = 39; d = Escaped(s, length, d); *d++ = 39; return d; }

        // Exact number of bytes needing a backslash.
        internal static long CountEscapes(byte* s, int length)
        {
            const ulong Ones = 0x0101010101010101UL, High = 0x8080808080808080UL;
            byte* end = s + length; long n = 0;
            fixed (byte* table = EscapeTable)
            {
                while (true)
                {
#if NET8_0_OR_GREATER
                    if (Vector256.IsHardwareAccelerated)
                        while (end - s >= 32)
                        {
                            var v = Vector256.Load(s);
                            if ((Vector256.LessThan(v, Vector256.Create((byte)32)) | Vector256.Equals(v, Vector256.Create((byte)39)) |
                                 Vector256.Equals(v, Vector256.Create((byte)92))) != Vector256<byte>.Zero) break;
                            s += 32;
                        }
#endif
                    while (end - s >= 8)
                    {
                        ulong w = *(ulong*)s, q = w ^ (Ones * 39), b = w ^ (Ones * 92);
                        if ((((w - Ones * 32) & ~w | (q - Ones) & ~q | (b - Ones) & ~b) & High) != 0) break;
                        s += 8;
                    }
                    int k = (int)Math.Min(8, end - s);
                    if (k == 0) return n;
                    while (k-- > 0) if (table[*s++] != 0) n++;
                }
            }
        }

        static byte* Escaped(byte* s, int length, byte* d)
        {
            const ulong Ones = 0x0101010101010101UL, High = 0x8080808080808080UL;
            byte* end = s + length;
            fixed (byte* table = EscapeTable)
            {
                while (true)
                {
#if NET8_0_OR_GREATER
                    if (Vector256.IsHardwareAccelerated)
                        while (end - s >= 32)
                        {
                            var v = Vector256.Load(s);
                            v.Store(d);
                            uint m = (Vector256.LessThan(v, Vector256.Create((byte)32)) | Vector256.Equals(v, Vector256.Create((byte)39)) |
                                      Vector256.Equals(v, Vector256.Create((byte)92))).ExtractMostSignificantBits();
                            if (m == 0) { s += 32; d += 32; continue; }
                            int skip = System.Numerics.BitOperations.TrailingZeroCount(m);
                            s += skip; d += skip;
                            byte x = *s++, y = table[x];
                            if (y == 0) *d++ = x; else { *d++ = 92; *d++ = y; }
                        }
#endif
                    while (end - s >= 8)
                    {
                        ulong w = *(ulong*)s;
                        *(ulong*)d = w;
                        ulong q = w ^ (Ones * 39), b = w ^ (Ones * 92);
                        ulong hit = ((w - Ones * 32) & ~w | (q - Ones) & ~q | (b - Ones) & ~b) & High;
                        if (hit == 0) { s += 8; d += 8; continue; }
                        break;
                    }
                    int n = (int)Math.Min(8, end - s);
                    if (n == 0) break;
                    for (int i = 0; i < n; i++)
                    {
                        byte c = *s++, e = table[c];
                        if (e == 0) *d++ = c; else { *d++ = 92; *d++ = e; }
                    }
                }
            }
            return d;
        }

        // Cells too large for the row fast path: stream through the sink in cache-sized chunks.
        internal static void LargeCell(BufferedSink sink, byte[] bytes, int start, int length, bool hex)
        {
            const int Chunk = 16 * 1024;
            if (hex) sink.WriteByte((byte)'X');
            sink.WriteByte(39);
            fixed (byte* input = bytes)
                while (length > 0)
                {
                    int take = Math.Min(length, Chunk), at = sink.Reserve(2 * take + Overhead);
                    fixed (byte* output = sink.Array)
                    {
                        byte* e = hex ? HexDigits(input + start, take, output + at) : Escaped(input + start, take, output + at);
                        sink.Commit((int)(e - output));
                    }
                    start += take; length -= take;
                }
            sink.WriteByte(39);
        }

        internal static byte* Hex(byte* s, int length, byte* d)
        { *d++ = (byte)'X'; *d++ = 39; d = HexDigits(s, length, d); *d++ = 39; return d; }

        static byte* HexDigits(byte* s, int length, byte* d)
        {
            byte* end = s + length;
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                var digits = Vector128.Create("0123456789ABCDEF"u8);
                var low = Vector128.Create((byte)15);
                while (end - s >= 16)
                {
                    var v = Vector128.Load(s);
                    var hi = Vector128.Shuffle(digits, Vector128.ShiftRightLogical(v.AsUInt16(), 4).AsByte() & low);
                    var lo = Vector128.Shuffle(digits, v & low);
                    var (h0, h1) = Vector128.Widen(hi); var (l0, l1) = Vector128.Widen(lo);
                    (h0 | Vector128.ShiftLeft(l0, 8)).AsByte().Store(d);
                    (h1 | Vector128.ShiftLeft(l1, 8)).AsByte().Store(d + 16);
                    s += 16; d += 32;
                }
            }
#endif
            fixed (ushort* hex = HexTable)
                while (s < end) { *(ushort*)d = hex[*s++]; d += 2; }
            return d;
        }

        internal static byte* Geometry(byte* s, int length, byte* d, bool mysql)
        {
            if (length < 5) throw new System.IO.InvalidDataException("Invalid internal geometry value.");
            foreach (byte b in SqlEncoding.GeometryPrefix) *d++ = b;
            d = Hex(s + 4, length - 4, d); *d++ = 44;
            uint srid = (uint)(s[0] | s[1] << 8 | s[2] << 16 | s[3] << 24), t = srid;
            int digits = 1; while (t >= 10) { t /= 10; digits++; }
            for (int i = digits - 1; i >= 0; i--) { d[i] = (byte)(48 + srid % 10); srid /= 10; }
            d += digits;
            if (mysql) foreach (byte b in SqlEncoding.AxisOrder) *d++ = b;
            *d++ = 41;
            return d;
        }

        internal static byte* Copy(byte* s, int length, byte* d)
        {
            // Numeric cells are nearly always shorter than 24 bytes; avoid the memmove call.
            byte* end = s + length;
            while (end - s >= 8) { *(ulong*)d = *(ulong*)s; s += 8; d += 8; }
            while (s < end) *d++ = *s++;
            return d;
        }
    }
}
