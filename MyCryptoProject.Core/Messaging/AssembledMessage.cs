using System;
using System.Collections.Generic;
using System.IO;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class AssembledMessage : IDisposable
    {
        private readonly string _directory;
        private readonly string[] _paths;
        private readonly long[] _lengths;
        private bool _disposed;

        public Guid MessageId { get; }
        public CipherParams Params { get; }
        public int FragmentCount => _paths.Length;
        public long Length { get; }

        internal AssembledMessage(Guid messageId, CipherParams cipherParams, string directory, string[] paths, long[] lengths)
        {
            MessageId = messageId;
            Params = cipherParams;
            _directory = directory;
            _paths = paths;
            _lengths = lengths;
            long sum = 0;
            foreach (long l in lengths) sum += l;
            Length = sum;
        }

        public Stream OpenRead()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AssembledMessage));
            var openers = new List<Func<Stream>>();
            foreach (string path in _paths)
            {
                string p = path;
                openers.Add(() => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan));
            }
            return new ConcatStream(openers, _lengths);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            FragmentAssembler.TryDeleteDirectory(_directory);
        }
    }
}
