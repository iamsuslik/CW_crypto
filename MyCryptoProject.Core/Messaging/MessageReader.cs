using System;
using System.IO;
using System.Text;
using MyCryptoProject.Core.Enums;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class OpenedMessage
    {
        public MessageHeader Header { get; }
        public Stream Content { get; }

        internal OpenedMessage(MessageHeader header, Stream content)
        {
            Header = header;
            Content = content;
        }

        public string ReadText()
        {
            if (Header.Kind != MessageKind.Text) throw new InvalidOperationException("Это не текстовое сообщение.");
            using var ms = new MemoryStream();
            Content.CopyTo(ms);
            try { return new UTF8Encoding(false, true).GetString(ms.ToArray()); }
            catch (ArgumentException) { throw new MessageFormatException("Текст не является корректным UTF-8."); }
        }
    }

    public static class MessageReader
    {
        public const long DefaultMaxContentBytes = 512L * 1024 * 1024;

        public static OpenedMessage Open(Stream plain, int blockSize, PaddingMode padding,
            long maxContentLength = DefaultMaxContentBytes)
        {
            if (plain == null) throw new ArgumentNullException(nameof(plain));
            if (blockSize < 1) throw new ArgumentOutOfRangeException(nameof(blockSize));
            Stream src = padding == PaddingMode.Zeros ? new ZeroTolerantStream(plain, blockSize - 1) : plain;
            var header = MessageHeader.Read(src, maxContentLength);
            return new OpenedMessage(header, new ContentStream(plain, src, header.ContentLength));
        }

        private sealed class ZeroTolerantStream : Stream
        {
            private readonly Stream _inner;
            private int _allowance;

            public ZeroTolerantStream(Stream inner, int allowance) { _inner = inner; _allowance = allowance; }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count == 0) return 0;
                int r = _inner.Read(buffer, offset, count);
                if (r > 0 || _allowance == 0) return r;
                int z = Math.Min(count, _allowance);
                Array.Clear(buffer, offset, z);
                _allowance -= z;
                return z;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class ContentStream : Stream
        {
            private readonly Stream _real;
            private readonly Stream _src;
            private long _remaining;
            private bool _endChecked;

            public ContentStream(Stream real, Stream src, long length)
            {
                _real = real;
                _src = src;
                _remaining = length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();
                if (count == 0) return 0;

                if (_remaining == 0)
                {
                    CheckEnd();
                    return 0;
                }

                int want = (int)Math.Min(count, _remaining);
                int r = _src.Read(buffer, offset, want);
                if (r > 0)
                {
                    _remaining -= r;
                    if (_remaining == 0) CheckEnd();
                    return r;
                }

                throw new MessageFormatException("Содержимое сообщения короче, чем указано в заголовке.");
            }

            private void CheckEnd()
            {
                if (_endChecked) return;
                _endChecked = true;
                if (_real.ReadByte() != -1)
                    throw new MessageFormatException("После содержимого сообщения есть лишние данные.");
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
