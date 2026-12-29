using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    internal sealed class BootstrapLimitException : IOException
    {
        internal BootstrapLimitException(string detail) : base(detail) { }
        internal BootstrapLimitException(string detail, Exception cause) : base(detail, cause) { }
    }

    // Stop before MemoryStream grows. A Stream wrapper (rather than a MemoryStream subclass)
    // guards BinaryWriter's span writes on modern .NET as well as array/single-byte writes on Mono.
    internal sealed class BoundedBootstrapWriter : Stream
    {
        private readonly MemoryStream _buffer;
        private readonly int _limit;
        private readonly string _kind;
        internal BoundedBootstrapWriter(int limit, string kind = "raw")
        {
            _limit = limit;
            _kind = kind;
            _buffer = new MemoryStream(Math.Min(4096, limit));
        }

        private void Reserve(int bytes)
        {
            if (bytes < 0 || bytes > _limit - _buffer.Length)
                throw new BootstrapLimitException("World snapshot exceeds the " + _limit + "-byte " + _kind + " limit. No partial snapshot was sent.");
            int needed = (int)_buffer.Length + bytes;
            if (needed > _buffer.Capacity)
                _buffer.Capacity = (int)Math.Min(_limit, Math.Max((long)needed, Math.Max(256L, 2L * _buffer.Capacity)));
        }

        public override void Write(byte[] buffer, int offset, int count) { Reserve(count); _buffer.Write(buffer, offset, count); }
        public override void WriteByte(byte value) { Reserve(1); _buffer.WriteByte(value); }
#if HEADLESS_SERVER && NET
        public override void Write(ReadOnlySpan<byte> buffer) { Reserve(buffer.Length); _buffer.Write(buffer); }
#endif
        internal byte[] ToArray() => _buffer.ToArray();
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _buffer.Length;
        public override long Position { get => _buffer.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _buffer.Dispose(); base.Dispose(disposing); }
    }
}
