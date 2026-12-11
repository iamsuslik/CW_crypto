using System;
using System.Collections.Generic;
using System.IO;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class ConcatStream : Stream
    {
        private readonly Func<Stream>[] _open;
        private readonly Stream[] _fixed;          // готовый поток или null, если часть открывается функцией
        private readonly long[] _len;
        private readonly long[] _start;
        private readonly long _total;
        private long _pos;
        private int _idx = -1;
        private Stream _cur;
        private bool _disposed;

        public ConcatStream(IReadOnlyList<Func<Stream>> openers, IReadOnlyList<long> lengths)
        {
            if (openers == null) throw new ArgumentNullException(nameof(openers));
            if (lengths == null) throw new ArgumentNullException(nameof(lengths));
            if (openers.Count != lengths.Count) throw new ArgumentException("Число частей и длин должно совпадать.");

            int n = openers.Count;
            _open = new Func<Stream>[n];
            _fixed = new Stream[n];
            _len = new long[n];
            _start = new long[n];
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                if (lengths[i] < 0) throw new ArgumentOutOfRangeException(nameof(lengths));
                _open[i] = openers[i] ?? throw new ArgumentNullException(nameof(openers));
                _len[i] = lengths[i];
                _start[i] = sum;
                sum = checked(sum + lengths[i]);
            }
            _total = sum;
        }


        public static ConcatStream Of(params Stream[] streams)
        {
            if (streams == null) throw new ArgumentNullException(nameof(streams));
            var openers = new List<Func<Stream>>();
            var lengths = new List<long>();
            foreach (var s in streams)
            {
                if (s == null) throw new ArgumentNullException(nameof(streams));
                if (!s.CanSeek) throw new ArgumentException("Части должны поддерживать Seek.", nameof(streams));
                Stream captured = s;
                openers.Add(() => captured);
                lengths.Add(s.Length);
            }
            var r = new ConcatStream(openers, lengths);
            for (int i = 0; i < streams.Length; i++) r._fixed[i] = streams[i];
            return r;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length { get { ThrowIfDisposed(); return _total; } }

        public override long Position
        {
            get { ThrowIfDisposed(); return _pos; }
            set
            {
                ThrowIfDisposed();
                if (value < 0 || value > _total) throw new ArgumentOutOfRangeException(nameof(value));
                _pos = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ThrowIfDisposed();
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();

            int total = 0;
            while (count > 0 && _pos < _total)
            {
                int i = FindPart(_pos);
                long inPart = _pos - _start[i];
                OpenPart(i, inPart);
                int want = (int)Math.Min(count, _len[i] - inPart);
                int r = _cur.Read(buffer, offset, want);
                if (r <= 0) throw new EndOfStreamException("Часть данных короче заявленной длины.");
                _pos += r; offset += r; count -= r; total += r;
                if (_pos == _start[i] + _len[i]) ClosePart();     // дочитали: освобождаем дескриптор
            }
            return total;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin: target = offset; break;
                case SeekOrigin.Current: target = _pos + offset; break;
                case SeekOrigin.End: target = _total + offset; break;
                default: throw new ArgumentOutOfRangeException(nameof(origin));
            }
            if (target < 0 || target > _total) throw new IOException("Позиция вне потока.");
            _pos = target;
            return _pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                ClosePart();
                foreach (var s in _fixed) s?.Dispose();
            }
            base.Dispose(disposing);
        }

        private int FindPart(long pos)
        {
            for (int i = 0; i < _len.Length; i++)
                if (_len[i] > 0 && pos >= _start[i] && pos < _start[i] + _len[i]) return i;
            throw new InvalidOperationException("Позиция не принадлежит ни одной части.");
        }

        private void OpenPart(int i, long offsetInPart)
        {
            if (_idx != i)
            {
                ClosePart();
                _cur = _open[i]();
                _idx = i;
                if (_cur.Length != _len[i])
                {
                    ClosePart();
                    throw new IOException("Размер части изменился после проверки.");
                }
            }
            if (_cur.Position != offsetInPart) _cur.Position = offsetInPart;
        }

        private void ClosePart()
        {
            if (_cur != null && _fixed[_idx] == null) _cur.Dispose();
            _cur = null;
            _idx = -1;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ConcatStream));
        }
    }
}
