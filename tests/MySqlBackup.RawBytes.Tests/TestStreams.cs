using System;
using System.IO;

namespace MySqlBackup.RawBytes.Tests
{
    internal sealed class ShortReadStream : Stream
    {
        readonly Stream inner;
        readonly int max;
        internal int Reads;
        internal ShortReadStream(Stream inner, int max) { this.inner = inner; this.max = max; }
        public override int Read(byte[] b, int o, int n) { Reads++; return inner.Read(b, o, Math.Min(n, max)); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] b, int o, int n) { throw new NotSupportedException(); }
        public override void SetLength(long n) { throw new NotSupportedException(); }
        public override long Seek(long n, SeekOrigin o) { throw new NotSupportedException(); }
    }
    internal sealed class NonSeekingOutput : Stream
    {
        internal readonly MemoryStream Data = new MemoryStream();
        internal bool WasDisposed;
        internal long FailAfter = long.MaxValue;
        public override void Write(byte[] b, int o, int n)
        { if (Data.Length + n > FailAfter) throw new IOException("Injected output failure."); Data.Write(b, o, n); }
        public override void WriteByte(byte b) { Write(new byte[] { b }, 0, 1); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int n) { throw new NotSupportedException(); }
        public override void SetLength(long n) { throw new NotSupportedException(); }
        public override long Seek(long n, SeekOrigin o) { throw new NotSupportedException(); }
        protected override void Dispose(bool disposing) { WasDisposed = true; base.Dispose(disposing); }
    }
}
