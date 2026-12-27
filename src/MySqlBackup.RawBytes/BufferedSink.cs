using System;
using System.IO;

namespace MySqlBackup.RawBytes
{
    // Batches punctuation and escapes as well as bulk writes. Never owns or seeks the target.
    internal sealed class BufferedSink : Stream
    {
        readonly Stream target;
        internal const int Capacity = 128 * 1024;
        readonly byte[] buffer = new byte[Capacity];
        int count;
        internal BufferedSink(Stream target) { this.target = target; }
        // Direct access for encoders: reserve worst-case space, write into Array, then Commit.
        internal byte[] Array => buffer;
        internal int Reserve(int size)
        {
            if (size > buffer.Length - count) Drain();
            return count;
        }
        internal void Commit(int position) { count = position; }
        public override void WriteByte(byte value)
        { if (count == buffer.Length) Drain(); buffer[count++] = value; }
        public override void Write(byte[] data, int offset, int length)
        {
            while (length > 0)
            {
                if (count == 0 && length >= buffer.Length) { target.Write(data, offset, length); return; }
                int take = Math.Min(length, buffer.Length - count);
                Buffer.BlockCopy(data, offset, buffer, count, take); count += take; offset += take; length -= take;
                if (count == buffer.Length) Drain();
            }
        }
        // Set by the parallel exporter: called with everything up to a statement end already written to the target.
        internal Action StatementEnded;
        internal void EndStatement()
        {
            WriteByte((byte)';'); WriteByte((byte)'\n');
            if (StatementEnded != null) { Drain(); StatementEnded(); }
        }
        void Drain() { if (count != 0) { target.Write(buffer, 0, count); count = 0; } }
        public override void Flush() { Drain(); target.Flush(); }
        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
    }
}
