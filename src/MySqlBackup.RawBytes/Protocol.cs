using System;
using System.IO;
using System.Text;
using System.Threading;

namespace MySqlBackup.RawBytes
{
    // One reusable buffer per connection; ordinary rows are read directly into it.
    // Memory is bounded by the largest logical packet, not the number of rows.
    internal sealed class PacketIO
    {
        internal const int FragmentSize = 0xFFFFFF;
        internal Stream Stream;
        internal byte[] Buffer = new byte[64 * 1024];
        internal int Length;
        internal byte Sequence;
        readonly byte[] header = new byte[4];
        // Read-ahead: many small row packets per socket call. Bypassed for large payloads.
        readonly byte[] ahead = new byte[256 * 1024];
        int aheadStart, aheadEnd;
        internal bool HasBufferedInput => aheadStart != aheadEnd;
        readonly int limit;
        internal PacketIO(Stream stream, int maxBytes) { Stream = stream; limit = maxBytes; }

        internal void Read(CancellationToken token)
        {
            Length = 0;
            int size;
            do
            {
                Exact(header, 0, 4, token);
                size = header[0] | header[1] << 8 | header[2] << 16;
                if (header[3] != Sequence++) throw new InvalidDataException("MySQL packet sequence mismatch.");
                if (size > limit - Length) throw new InvalidDataException("MySQL packet exceeds MaxPacketBytes.");
                int required = Length + size;
                if (required > Buffer.Length)
                    Array.Resize(ref Buffer, (int)Math.Min(limit, Math.Max((long)required, Buffer.Length * 2L)));
                Exact(Buffer, Length, size, token);
                Length = required;
            } while (size == FragmentSize);
            if (Length == 0) throw new InvalidDataException("Unexpected empty MySQL message.");
        }

        internal void Write(byte[] data, int offset, int count, CancellationToken token)
        {
            if (count > limit) throw new InvalidDataException("Command exceeds MaxPacketBytes.");
            int size;
            do
            {
                token.ThrowIfCancellationRequested();
                size = Math.Min(count, FragmentSize);
                header[0] = (byte)size; header[1] = (byte)(size >> 8); header[2] = (byte)(size >> 16);
                header[3] = Sequence++;
                Stream.Write(header, 0, 4);
                if (size != 0) Stream.Write(data, offset, size);
                offset += size; count -= size;
            } while (size == FragmentSize); // Includes the required zero-length final fragment.
            Stream.Flush();
        }

        void Exact(byte[] data, int offset, int count, CancellationToken token)
        {
            while (true)
            {
                int have = Math.Min(count, aheadEnd - aheadStart);
                if (have > 0)
                {
                    System.Buffer.BlockCopy(ahead, aheadStart, data, offset, have);
                    aheadStart += have; offset += have; count -= have;
                }
                if (count == 0) return;
                token.ThrowIfCancellationRequested();
                bool direct = count >= ahead.Length;
                int n = direct ? Stream.Read(data, offset, count) : Stream.Read(ahead, 0, ahead.Length);
                if (n == 0) throw new EndOfStreamException("MySQL connection closed during a packet.");
                if (direct) { offset += n; count -= n; }
                else { aheadStart = 0; aheadEnd = n; }
            }
        }
    }

    internal struct Cursor
    {
        internal readonly byte[] Data;
        internal readonly int End;
        internal int Position;
        internal Cursor(byte[] data, int length) { Data = data; End = length; Position = 0; }
        internal void Require(int count)
        {
            if (count < 0 || count > End - Position) throw new InvalidDataException("Truncated MySQL payload.");
        }
        internal byte Byte() { Require(1); return Data[Position++]; }
        internal void Skip(int n) { Require(n); Position += n; }
        internal ushort U16() { return (ushort)(Byte() | Byte() << 8); }
        internal uint U32() { return (uint)(Byte() | Byte() << 8 | Byte() << 16 | Byte() << 24); }
        internal ulong Len()
        {
            byte b = Byte();
            if (b < 251) return b;
            if (b == 252) return U16();
            if (b == 253) return (uint)(Byte() | Byte() << 8 | Byte() << 16);
            if (b != 254) throw new InvalidDataException("Invalid length-encoded integer.");
            ulong value = 0;
            for (int i = 0; i < 8; i++) value |= (ulong)Byte() << (8 * i);
            return value;
        }
        internal int Cell(out int start)
        {
            Require(1);
            if (Data[Position] == 251) { Position++; start = Position; return -1; }
            ulong n = Len();
            if (n > int.MaxValue) throw new InvalidDataException("Cell is too large.");
            start = Position; Skip((int)n); return (int)n;
        }
        internal string Text()
        {
            int start; int n = Cell(out start);
            return n < 0 ? null : Encoding.UTF8.GetString(Data, start, n);
        }
        internal string ZeroText()
        {
            int start = Position;
            while (Byte() != 0) { }
            return Encoding.UTF8.GetString(Data, start, Position - start - 1);
        }
        internal byte[] Bytes(int count)
        {
            Require(count); var result = new byte[count];
            System.Buffer.BlockCopy(Data, Position, result, 0, count); Position += count; return result;
        }
    }

    // .NET Framework only accepts serializable values in Exception.Data, where cleanup errors are attached.
    [Serializable]
    public sealed class MySqlServerException : IOException
    {
        public int Number { get; }
        public string SqlState { get; }
        internal MySqlServerException(int number, string state, string message) : base("MySQL " + number + " (" + state + "): " + message)
        { Number = number; SqlState = state; }
        internal static void Check(byte[] data, int length)
        {
            if (length == 0 || data[0] != 255) return;
            var r = new Cursor(data, length); r.Byte(); int number = r.U16();
            string state = "HY000";
            if (r.Position < length && data[r.Position] == '#')
            { r.Skip(1); r.Require(5); state = Encoding.ASCII.GetString(data, r.Position, 5); r.Skip(5); }
            throw new MySqlServerException(number, state, Encoding.UTF8.GetString(data, r.Position, length - r.Position));
        }
    }

    internal enum ValueKind { Numeric, Text, Binary, Geometry }
    public sealed class MySqlColumn
    {
        public string Name { get; internal set; }
        public byte Type { get; internal set; }
        public ushort CharacterSet { get; internal set; }
        internal ValueKind Kind
        {
            get
            {
                if (Type == 255) return ValueKind.Geometry;
                if (Type <= 5 || Type == 8 || Type == 9 || Type == 13 || Type == 246) return ValueKind.Numeric;
                if (Type == 16 || (CharacterSet == 63 && (Type >= 249 && Type <= 254 || Type == 15))) return ValueKind.Binary;
                return ValueKind.Text;
            }
        }
        internal static MySqlColumn Parse(byte[] data, int length)
        {
            var r = new Cursor(data, length);
            for (int i = 0; i < 4; i++) r.Text();
            var col = new MySqlColumn { Name = r.Text() }; r.Text();
            if (r.Len() != 12) throw new InvalidDataException("Invalid column metadata.");
            col.CharacterSet = r.U16(); r.U32(); col.Type = r.Byte(); r.Skip(5);
            return col;
        }
    }
}
