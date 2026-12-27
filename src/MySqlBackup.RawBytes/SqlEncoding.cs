using System;
using System.IO;
using System.Text;

namespace MySqlBackup.RawBytes
{
    internal static class SqlEncoding
    {
        internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        internal static string Identifier(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOf('\0') >= 0) throw new ArgumentException("Invalid SQL identifier.");
            return "`" + name.Replace("`", "``") + "`";
        }
        // Hex is independent of the current NO_BACKSLASH_ESCAPES setting.
        internal static string Literal(string text)
        {
            if (text == null) return "NULL";
            byte[] b = Utf8.GetBytes(text);
            return "_utf8mb4 X'" + BitConverter.ToString(b).Replace("-", "") + "'";
        }
        internal static void Text(Stream output, string value)
        { byte[] bytes = Utf8.GetBytes(value); output.Write(bytes, 0, bytes.Length); }

        internal static byte Escape(byte b)
        {
            switch (b)
            {
                case 0: return (byte)'0';
                case 8: return (byte)'b';
                case 9: return (byte)'t';
                case 10: return (byte)'n';
                case 13: return (byte)'r';
                case 26: return (byte)'Z';
                case 39: return 39;
                case 92: return 92;
                default: return 0;
            }
        }
        internal static long Size(byte[] b, int start, int length, ValueKind kind, bool mysqlGeometry = false)
        {
            if (length < 0) return 4;
            if (kind == ValueKind.Numeric) return length;
            if (kind == ValueKind.Binary) return 3L + length * 2L; // X'...'
            if (kind == ValueKind.Geometry)
            {
                if (length < 5) throw new InvalidDataException("Invalid internal geometry value.");
                return 2L * (length - 4) + 3 + GeometryPrefix.Length + Digits(Srid(b, start)) + 2 + (mysqlGeometry ? AxisOrder.Length : 0);
            }
            if (length == 0) return 2;
            unsafe { fixed (byte* p = b) return length + 2L + FastEncoding.CountEscapes(p + start, length); }
        }
        static int Digits(uint n) { int result = 1; while (n >= 10) { n /= 10; result++; } return result; }
        static uint Srid(byte[] b, int s) { return (uint)(b[s] | b[s + 1] << 8 | b[s + 2] << 16 | b[s + 3] << 24); }
        internal static void Value(Stream output, byte[] b, int start, int length, ValueKind kind, byte[] scratch, bool mysqlGeometry = false)
        {
            if (length < 0) { output.Write(NullBytes, 0, NullBytes.Length); return; }
            if (length > 1024 && (kind == ValueKind.Text || kind == ValueKind.Binary) && output is BufferedSink sink)
            { FastEncoding.LargeCell(sink, b, start, length, kind == ValueKind.Binary); return; }
            if (kind == ValueKind.Numeric) { output.Write(b, start, length); return; }
            if (kind == ValueKind.Geometry)
            {
                if (length < 5) throw new InvalidDataException("Invalid internal geometry value.");
                output.Write(GeometryPrefix, 0, GeometryPrefix.Length); Hex(output, b, start + 4, length - 4, scratch);
                output.WriteByte((byte)',');
                // Metadata-sized decimal encoding using reusable storage, no per-cell string.
                uint srid = Srid(b, start); int at = scratch.Length;
                do { scratch[--at] = (byte)('0' + srid % 10); srid /= 10; } while (srid != 0);
                output.Write(scratch, at, scratch.Length - at);
                if (mysqlGeometry) output.Write(AxisOrder, 0, AxisOrder.Length);
                output.WriteByte((byte)')'); return;
            }
            if (kind == ValueKind.Binary) { Hex(output, b, start, length, scratch); return; }
            output.WriteByte((byte)'\'');
            int run = start, end = start + length;
            for (int i = start; i < end; i++)
            {
                byte esc = Escape(b[i]); if (esc == 0) continue;
                if (i > run) output.Write(b, run, i - run);
                output.WriteByte((byte)'\\'); output.WriteByte(esc); run = i + 1;
            }
            if (end > run) output.Write(b, run, end - run);
            output.WriteByte((byte)'\'');
        }
        static readonly byte[] HexChars = Encoding.ASCII.GetBytes("0123456789ABCDEF");
        static readonly byte[] HexPrefix = Encoding.ASCII.GetBytes("X'");
        static readonly byte[] NullBytes = Encoding.ASCII.GetBytes("NULL");
        internal static readonly byte[] GeometryPrefix = Encoding.ASCII.GetBytes("ST_GeomFromWKB(");
        internal static readonly byte[] AxisOrder = Encoding.ASCII.GetBytes(",'axis-order=long-lat'");
        internal static void Hex(Stream output, byte[] b, int start, int length, byte[] scratch)
        {
            output.Write(HexPrefix, 0, HexPrefix.Length);
            while (length > 0)
            {
                int take = Math.Min(length, scratch.Length / 2);
                for (int i = 0; i < take; i++)
                { byte v = b[start + i]; scratch[i * 2] = HexChars[v >> 4]; scratch[i * 2 + 1] = HexChars[v & 15]; }
                output.Write(scratch, 0, take * 2); start += take; length -= take;
            }
            output.WriteByte((byte)'\'');
        }

        // Only remove identifier-qualified references to the source schema. Strings,
        // comments and unquoted text remain unchanged; no regex edits of DDL bodies.
        internal static string Unqualify(string sql, string schema, bool noBackslash)
        {
            var result = new StringBuilder(sql.Length);
            for (int i = 0; i < sql.Length;)
            {
                int begin = i; char c = sql[i++];
                if (c == '\'' || c == '"' || c == '`')
                {
                    var name = new StringBuilder();
                    while (i < sql.Length)
                    {
                        char next = sql[i++];
                        if (next == '\\' && c != '`' && !noBackslash && i < sql.Length) { i++; continue; }
                        if (next == c)
                        {
                            if (i < sql.Length && sql[i] == c) { name.Append(c); i++; continue; }
                            break;
                        }
                        name.Append(next);
                    }
                    int p = i; while (p < sql.Length && char.IsWhiteSpace(sql[p])) p++;
                    if (c == '`' && name.ToString() == schema && p < sql.Length && sql[p] == '.') { i = p + 1; continue; }
                }
                else if (c == '#' || c == '-' && i + 1 < sql.Length && sql[i] == '-' && char.IsWhiteSpace(sql[i + 1]))
                { while (i < sql.Length && sql[i] != '\n') i++; }
                else if (c == '/' && i < sql.Length && sql[i] == '*')
                { int end = sql.IndexOf("*/", i + 1, StringComparison.Ordinal); i = end < 0 ? sql.Length : end + 2; }
                result.Append(sql, begin, i - begin);
            }
            return result.ToString();
        }
    }
}
