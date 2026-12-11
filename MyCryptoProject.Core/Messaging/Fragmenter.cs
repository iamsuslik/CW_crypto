using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace MyCryptoProject.Core.Messaging
{
    public static class Fragmenter
    {
        public static int CountFragments(long length, int fragmentSize)
        {
            if (length < 1) throw new ArgumentOutOfRangeException(nameof(length), "Шифртекст не бывает пустым.");
            if (fragmentSize < 1) throw new ArgumentOutOfRangeException(nameof(fragmentSize));
            long n = (length + fragmentSize - 1) / fragmentSize;
            if (n > int.MaxValue) throw new MessageTooLargeException("Слишком много фрагментов.");
            return (int)n;
        }

        public static IEnumerable<Fragment> Split(Stream ciphertext, long length, Guid messageId,
            CipherParams cipherParams, FragmentationOptions options)
        {
            int total = Prepare(ciphertext, length, cipherParams, options);
            return SplitCore(ciphertext, length, messageId, cipherParams, options.FragmentSize, total);
        }

        public static IAsyncEnumerable<Fragment> SplitAsync(Stream ciphertext, long length, Guid messageId,
            CipherParams cipherParams, FragmentationOptions options, CancellationToken ct = default)
        {
            int total = Prepare(ciphertext, length, cipherParams, options);
            return SplitCoreAsync(ciphertext, length, messageId, cipherParams, options.FragmentSize, total, ct);
        }

        private static int Prepare(Stream ciphertext, long length, CipherParams cipherParams, FragmentationOptions options)
        {
            if (ciphertext == null) throw new ArgumentNullException(nameof(ciphertext));
            if (cipherParams == null) throw new ArgumentNullException(nameof(cipherParams));
            if (options == null) throw new ArgumentNullException(nameof(options));
            options.Validate();
            int total = CountFragments(length, options.FragmentSize);
            if (total > options.MaxFragments)
                throw new MessageTooLargeException(
                    $"Сообщение слишком велико: {total} фрагментов при лимите {options.MaxFragments} " +
                    $"(максимум {options.MaxMessageBytes} байт шифртекста).");
            return total;
        }

        private static IEnumerable<Fragment> SplitCore(Stream s, long length, Guid id, CipherParams p, int f, int total)
        {
            long left = length;
            for (int i = 0; i < total; i++)
            {
                byte[] buf = new byte[(int)Math.Min(f, left)];
                ReadFully(s, buf);
                left -= buf.Length;
                yield return new Fragment(id, i, total, p, buf);
            }
        }

        private static async IAsyncEnumerable<Fragment> SplitCoreAsync(Stream s, long length, Guid id, CipherParams p,
            int f, int total, [EnumeratorCancellation] CancellationToken ct)
        {
            long left = length;
            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                byte[] buf = new byte[(int)Math.Min(f, left)];
                int got = 0;
                while (got < buf.Length)
                {
                    int r = await s.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false);
                    if (r <= 0) throw new EndOfStreamException("Шифртекст короче заявленной длины.");
                    got += r;
                }
                left -= buf.Length;
                yield return new Fragment(id, i, total, p, buf);
            }
        }

        private static void ReadFully(Stream s, byte[] buf)
        {
            int got = 0;
            while (got < buf.Length)
            {
                int r = s.Read(buf, got, buf.Length - got);
                if (r <= 0) throw new EndOfStreamException("Шифртекст короче заявленной длины.");
                got += r;
            }
        }
    }
}
