using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MySqlBackup.RawBytes.Tests
{
    internal static class UnitTests
    {
        internal static void Register(Suite suite)
        {
            foreach (int length in new[] { 1, 250, 65535, 65536, 70000, 0xFFFFFE, 0xFFFFFF, 0x1000000, 0x1FFFFFE })
            {
                int size = length;
                suite.Add("packet round trip / " + size, () => PacketRoundTrip(size));
            }
            suite.Add("packet sequence mismatch", () =>
                Check.Throws<InvalidDataException>(() => new PacketIO(new MemoryStream(new byte[] { 1, 0, 0, 3, 0 }), 100).Read(default(CancellationToken))));
            suite.Add("packet truncated header", () =>
                Check.Throws<EndOfStreamException>(() => new PacketIO(new MemoryStream(new byte[] { 1, 0 }), 100).Read(default(CancellationToken))));
            suite.Add("packet truncated payload", () =>
                Check.Throws<EndOfStreamException>(() => new PacketIO(new MemoryStream(new byte[] { 2, 0, 0, 0, 1 }), 100).Read(default(CancellationToken))));
            suite.Add("packet maximum enforced before allocation", () =>
                Check.Throws<InvalidDataException>(() => new PacketIO(new MemoryStream(new byte[] { 101, 0, 0, 0 }), 100).Read(default(CancellationToken))));
            suite.Add("packet cancellation", () =>
                Check.Throws<OperationCanceledException>(() => new PacketIO(new MemoryStream(), 100).Read(new CancellationToken(true))));
            suite.Add("length encoded integer boundaries", Lengths);
            suite.Add("row null distinct from empty", () =>
            { var r = new Cursor(new byte[] { 251, 0 }, 2); int start; Check.Equal(-1, r.Cell(out start)); Check.Equal(0, r.Cell(out start)); });
            suite.Add("malformed cell rejected", () =>
                Check.Throws<InvalidDataException>(() => { var r = new Cursor(new byte[] { 252, 0, 1 }, 3); int s; r.Cell(out s); }));
            suite.Add("quoted values golden escapes and UTF8", () =>
            {
                byte[] b = Encoding.UTF8.GetBytes("世界 🌍\0\b\t\n\r\u001a'\\\"\a\f\v%_");
                Check.Equal("'世界 🌍\\0\\b\\t\\n\\r\\Z\\'\\\\\"\a\f\v%_'", Encode(b, ValueKind.Text));
            });
            suite.Add("all 256 binary bytes / independent hex oracle", () =>
            {
                byte[] b = Enumerable.Range(0, 256).Select(x => (byte)x).ToArray();
                Check.Equal("X'" + BitConverter.ToString(b).Replace("-", "") + "'", Encode(b, ValueKind.Binary));
                Check.Equal("X''", Encode(new byte[0], ValueKind.Binary));
            });
            suite.Add("temporal values remain exact raw strings", () =>
            {
                foreach (string value in new[] { "0000-00-00", "0000-00-00 00:00:00.000000", "-00:00:00.000001", "-838:59:59.123456", "9999-12-31 23:59:59.999999" })
                    Check.Equal("'" + value + "'", Encode(Encoding.ASCII.GetBytes(value), ValueKind.Text));
            });
            suite.Add("numeric values never pass through floating point", () =>
            {
                const string value = "18446744073709551615";
                Check.Equal(value, Encode(Encoding.ASCII.GetBytes(value), ValueKind.Numeric));
            });
            suite.Add("encoded byte sizes are exact", Sizes);
            suite.Add("fast row encoder matches scalar encoder / random rows", FastRows);
            suite.Add("large cells match scalar encoder across chunks", LargeCells);
            suite.Add("packet read-ahead coalesces small packets", ReadAhead);
            foreach (int chunk in new[] { 1, 7, 65536 })
            {
                int size = chunk;
                suite.Add("SQL long values across buffer refills / reads of " + size, () => LongStatements(size));
            }
            suite.Add("identifier escaping", () => Check.Equal("`a``世界`", SqlEncoding.Identifier("a`世界")));
            suite.Add("DDL schema normalization respects quotes/comments", () =>
                Check.Equal("SELECT `x`, '`src`.x' /* `src`.x */ FROM `t`", SqlEncoding.Unqualify("SELECT `x`, '`src`.x' /* `src`.x */ FROM `src`.`t`", "src", false)));
            foreach (int chunk in new[] { 1, 2, 3, 7, 127, 65536 })
            {
                int size = chunk;
                suite.Add("SQL lexical boundaries with reads of " + size, () => Parser(size));
            }
            suite.Add("SQL mode changes between statements", () =>
            {
                var mode = new SqlMode(); var statements = new List<string>();
                string script = "SET sql_mode='NO_BACKSLASH_ESCAPES'; INSERT INTO t VALUES ('x\\');SELECT 1;";
                new SqlScriptReader(new MemoryStream(Encoding.UTF8.GetBytes(script)), 10000, mode, default(CancellationToken)).Read((b, n) =>
                { statements.Add(Encoding.UTF8.GetString(b, 0, n)); mode.NoBackslashEscapes = true; });
                Check.Equal(3, statements.Count);
            });
            suite.Add("ANSI quoted identifiers ending in backslash", () =>
            { var mode = new SqlMode(); mode.Set("ANSI_QUOTES"); Check.Equal(2, Parse("SELECT \"a\\\";SELECT 2;", 1, mode).Count); });
            foreach (string bad in new[] { "SELECT 'x", "SELECT `x", "SELECT \"x", "/* unfinished", "SELECT 'x\\", "DELIMITER\n", "DELIMITER a b\n" })
            {
                string input = bad;
                suite.Add("reject malformed SQL " + bad.Replace("\n", "\\n"), () => Check.Throws<InvalidDataException>(() => Parse(input, 1)));
            }
            suite.Add("SQL statement size bound", () =>
                Check.Throws<InvalidDataException>(() => new SqlScriptReader(new MemoryStream(Encoding.ASCII.GetBytes("SELECT 12345;")), 5, new SqlMode(), default(CancellationToken)).Read((b, n) => { })));
            suite.Add("restore scanner cancellation", () =>
                Check.Throws<OperationCanceledException>(() => new SqlScriptReader(new MemoryStream(new byte[] { 32 }), 100, new SqlMode(), new CancellationToken(true)).Read((b, n) => { })));
            suite.Add("buffered sink supports non-seeking output and leaves it open", () =>
            {
                var output = new NonSeekingOutput(); var sink = new BufferedSink(output);
                for (int i = 0; i < 150000; i++) sink.WriteByte((byte)i);
                sink.Flush(); Check.Equal(150000L, output.Data.Length); Check.True(!output.WasDisposed);
                byte[] data = output.Data.ToArray(); for (int i = 0; i < data.Length; i++) Check.Equal((byte)i, data[i]);
            });
            suite.Add("authentication rejects unknown plugins", () => Check.Throws<NotSupportedException>(() => Authentication.Scramble("unknown", "x", new byte[20])));
            suite.Add("authentication empty passwords", () =>
            { Check.Equal(0, Authentication.Scramble("caching_sha2_password", "", new byte[20]).Length); Check.Equal(0, Authentication.Scramble("mysql_native_password", "", new byte[20]).Length); });
#if NET8_0_OR_GREATER
            suite.Add("steady-state row encoding allocation budget", AllocationBudget);
#endif
        }
        static void PacketRoundTrip(int length)
        {
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = (byte)(i * 31);
            var stream = new MemoryStream(); var writer = new PacketIO(stream, 64 * 1024 * 1024);
            writer.Write(data, 0, data.Length, default(CancellationToken));
            long headers = length / PacketIO.FragmentSize + 1;
            Check.Equal(length + headers * 4, stream.Length);
            stream.Position = 0;
            var reader = new PacketIO(new ShortReadStream(stream, 997), 64 * 1024 * 1024);
            reader.Read(default(CancellationToken)); Check.Equal(length, reader.Length);
            for (int i = 0; i < length; i++) if (data[i] != reader.Buffer[i]) throw new Exception("Packet byte mismatch " + i);
        }
        static void Lengths()
        {
            var pairs = new[] {
                Tuple.Create(new byte[] { 250 }, 250UL), Tuple.Create(new byte[] { 252, 251, 0 }, 251UL),
                Tuple.Create(new byte[] { 252, 255, 255 }, 65535UL), Tuple.Create(new byte[] { 253, 0, 0, 1 }, 65536UL),
                Tuple.Create(new byte[] { 254, 255, 255, 255, 255, 255, 255, 255, 255 }, ulong.MaxValue)
            };
            foreach (var p in pairs) { var r = new Cursor(p.Item1, p.Item1.Length); Check.Equal(p.Item2, r.Len()); }
        }
        static string Encode(byte[] value, ValueKind kind)
        { var m = new MemoryStream(); SqlEncoding.Value(m, value, 0, value.Length, kind, new byte[32]); return Encoding.UTF8.GetString(m.ToArray()); }
        static void Sizes()
        {
            var random = new Random(8192); byte[] b = new byte[10000]; random.NextBytes(b);
            foreach (ValueKind kind in Enum.GetValues(typeof(ValueKind)))
                foreach (int n in new[] { -1, 0, 5, 31, 1024, 10000 })
                    foreach (bool axis in new[] { false, true })
                    {
                        if (kind == ValueKind.Geometry && n >= 0 && n < 5) continue;
                        var m = new MemoryStream(); SqlEncoding.Value(m, b, 0, n, kind, new byte[128], axis);
                        Check.Equal(m.Length, SqlEncoding.Size(b, 0, n, kind, axis));
                    }
        }
        // Mixes escape-free runs with dense escapes so vector, word and byte paths all meet boundaries.
        static byte[] Sample(Random random, int length)
        {
            byte[] special = { 0, 1, 7, 8, 9, 10, 13, 26, 31, 32, 39, 92, 127, 128, 167, 220, 255 };
            var b = new byte[length]; int density = random.Next(4);
            for (int i = 0; i < length; i++)
                b[i] = density == 0 ? (byte)'a' : random.Next(density == 1 ? 40 : density == 2 ? 6 : 1) == 0 ? special[random.Next(special.Length)] : (byte)random.Next(256);
            return b;
        }
        static void FastRows()
        {
            var random = new Random(20261227); var kinds = (ValueKind[])Enum.GetValues(typeof(ValueKind));
            for (int round = 0; round < 20000; round++)
            {
                int columns = random.Next(1, 7); bool axis = random.Next(2) == 0; byte separator = (byte)(round % 3 == 0 ? 0 : round % 3 == 1 ? 32 : 10);
                var starts = new int[columns]; var lengths = new int[columns]; var row = new ValueKind[columns];
                var input = new MemoryStream(); var expected = new MemoryStream();
                if (separator != 0) { expected.WriteByte(44); expected.WriteByte(separator); }
                expected.WriteByte(40);
                for (int i = 0; i < columns; i++)
                {
                    row[i] = kinds[random.Next(kinds.Length)];
                    byte[] value = Sample(random, row[i] == ValueKind.Geometry ? random.Next(5, 90) : random.Next(0, 110));
                    input.WriteByte(39); starts[i] = (int)input.Length; lengths[i] = random.Next(8) == 0 ? -1 : value.Length;
                    if (lengths[i] >= 0) input.Write(value, 0, value.Length);
                    if (i != 0) expected.WriteByte(44);
                    SqlEncoding.Value(expected, value, 0, lengths[i], row[i], new byte[64], axis);
                }
                expected.WriteByte(41);
                byte[] bytes = input.ToArray(); int last = columns - 1;
                // Exactly the reservation made by BackupEngine; the guard bytes detect any overrun.
                int bound = 2 * (starts[last] + Math.Max(0, lengths[last])) + columns * FastEncoding.Overhead + 8;
                byte[] output = new byte[5 + bound + 32]; for (int i = 0; i < output.Length; i++) output[i] = 0xCC;
                int end = BackupEngine.EncodeRow(output, 5, bytes, starts, lengths, row, separator, axis);
                Check.True(end <= 5 + bound);
                for (int i = 0; i < 5; i++) Check.Equal((byte)0xCC, output[i]);
                for (int i = 5 + bound; i < output.Length; i++) Check.Equal((byte)0xCC, output[i]);
                Check.Bytes(expected.ToArray(), output.Skip(5).Take(end - 5).ToArray());
            }
        }
        static void LargeCells()
        {
            var random = new Random(4242);
            foreach (int n in new[] { 1024, 1025, 16383, 16384, 16385, 131072, 400001 })
                foreach (var kind in new[] { ValueKind.Text, ValueKind.Binary })
                    for (int repeat = 0; repeat < 4; repeat++)
                    {
                        byte[] b = Sample(random, n + 3);
                        var expected = new MemoryStream(); SqlEncoding.Value(expected, b, 3, n, kind, new byte[8192]);
                        var actual = new MemoryStream(); var sink = new BufferedSink(actual);
                        SqlEncoding.Value(sink, b, 3, n, kind, new byte[8192]); sink.Flush();
                        Check.Bytes(expected.ToArray(), actual.ToArray()); Check.Equal(expected.Length, SqlEncoding.Size(b, 3, n, kind));
                    }
        }
        static void ReadAhead()
        {
            var stream = new MemoryStream(); var writer = new PacketIO(stream, 1024 * 1024);
            for (int i = 0; i < 20000; i++) writer.Write(new[] { (byte)i, (byte)(i >> 8) }, 0, 2, default(CancellationToken));
            stream.Position = 0;
            var input = new ShortReadStream(stream, int.MaxValue); var reader = new PacketIO(input, 1024 * 1024);
            for (int i = 0; i < 20000; i++)
            { reader.Read(default(CancellationToken)); Check.Equal(2, reader.Length); Check.Equal(i, reader.Buffer[0] | reader.Buffer[1] << 8); }
            Check.True(!reader.HasBufferedInput); Check.True(input.Reads < 10, "Expected coalesced reads, got " + input.Reads);
        }
        static void LongStatements(int chunk)
        {
            string plain = new string('x', 70000), first = "INSERT INTO t VALUES (1,'" + plain + "\\'; -- # /* `" + plain + "'';')", second = "INSERT INTO t VALUES (" + new string('7', 70000) + ",\"a;'\")";
            var result = Parse(first + ";\n" + second + ";\n", chunk);
            Check.Equal(2, result.Count); Check.Equal(first, result[0]); Check.Equal(second, result[1]);
        }
        static List<string> Parse(string text, int chunk, SqlMode mode = null)
        {
            var result = new List<string>();
            var stream = new ShortReadStream(new MemoryStream(Encoding.UTF8.GetBytes(text)), chunk);
            new SqlScriptReader(stream, 1024 * 1024, mode ?? new SqlMode(), default(CancellationToken)).Read((b, n) => result.Add(Encoding.UTF8.GetString(b, 0, n)));
            return result;
        }
        static void Parser(int chunk)
        {
            string input = "\uFEFF-- heading\n# hash\n/* ordinary */\nSELECT 'a;''b', `x``;y`, \"z;\", 'back\\\\slash';\n" +
                "/*!40101 SET NAMES utf8mb4 */;\nDELIMITER $$\nCREATE PROCEDURE p() BEGIN SELECT '$$'; SELECT 2; END$$\nDELIMITER ;\nSELECT 1--2;\nSELECT 3 -- note ;\n; /*tail*/ SELECT 4";
            var result = Parse(input, chunk);
            Check.Equal(6, result.Count);
            Check.Equal("SELECT 'a;''b', `x``;y`, \"z;\", 'back\\\\slash'", result[0]);
            Check.Equal("/*!40101 SET NAMES utf8mb4 */", result[1]);
            Check.Equal("CREATE PROCEDURE p() BEGIN SELECT '$$'; SELECT 2; END", result[2]);
            Check.Equal("SELECT 1--2", result[3]); Check.Equal("SELECT 3", result[4]); Check.Equal("SELECT 4", result[5]);
        }
#if NET8_0_OR_GREATER
        static void AllocationBudget()
        {
            byte[] bytes = Encoding.UTF8.GetBytes("O'Brien 世界\n"), scratch = new byte[8192];
            for (int i = 0; i < 100; i++) SqlEncoding.Value(Stream.Null, bytes, 0, bytes.Length, ValueKind.Text, scratch);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100000; i++)
            {
                SqlEncoding.Value(Stream.Null, bytes, 0, bytes.Length, ValueKind.Text, scratch);
                SqlEncoding.Value(Stream.Null, bytes, 0, bytes.Length, ValueKind.Binary, scratch);
                SqlEncoding.Value(Stream.Null, bytes, 0, -1, ValueKind.Text, scratch);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check.True(allocated < 1024, "Hot path allocated " + allocated + " bytes.");
        }
#endif
    }
}
