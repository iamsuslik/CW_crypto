#nullable disable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Interfaces;
using MyCryptoProject.Core.Padding;

using AppPaddingMode = MyCryptoProject.Core.Enums.PaddingMode;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;

namespace MyCryptoProject.Core.Context
{
    public class SymmetricCryptoContext
    {
        private readonly ISymmetricCipher _cipher;
        private readonly CipherMode _cipherMode;
        private readonly AppPaddingMode _paddingMode;
        private readonly byte[] _iv;
        private readonly byte[] _delta;
        private readonly int _bs;

        private int _chunkBlocks = 65536;   // 65536 * 16 байт = 1 МиБ

        public int ChunkBlocks
        {
            get => _chunkBlocks;
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value));
                _chunkBlocks = value;
            }
        }

        public SymmetricCryptoContext(
            ISymmetricCipher cipher,
            byte[] key,
            CipherMode cipherMode,
            AppPaddingMode paddingMode,
            byte[] iv = null,
            params object[] extraParams)
        {
            _cipher = cipher ?? throw new ArgumentNullException(nameof(cipher));
            if (key == null) throw new ArgumentNullException(nameof(key));
            _cipherMode = cipherMode;
            _paddingMode = paddingMode;
            _bs = _cipher.BlockSizeBytes;

            if (_cipherMode != CipherMode.ECB)
            {
                if (iv == null)
                    throw new ArgumentException($"Для режима {_cipherMode} нужен вектор инициализации (IV).", nameof(iv));
                if (iv.Length != _bs)
                    throw new ArgumentException($"Длина IV должна быть {_bs} байт, получено {iv.Length}.", nameof(iv));
                _iv = (byte[])iv.Clone();
            }

            if (_cipherMode == CipherMode.RandomDelta)
                _delta = ResolveDelta(extraParams, _bs);

            _cipher.SetKey(key);
        }

        public byte[] Delta => _delta == null ? null : (byte[])_delta.Clone();

        public static byte[] GenerateIv(int blockSizeBytes)
        {
            byte[] iv = new byte[blockSizeBytes];
            RandomNumberGenerator.Fill(iv);
            return iv;
        }

        public static byte[] GenerateDelta(int blockSizeBytes)
        {
            byte[] d = new byte[blockSizeBytes];
            RandomNumberGenerator.Fill(d);
            d[d.Length - 1] |= 1;
            return d;
        }


        public void Encrypt(byte[] input, out byte[] output)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            using var inS = new MemoryStream(input, writable: false);
            using var outS = new MemoryStream();
            EncryptStream(inS, outS, null, CancellationToken.None);
            output = outS.ToArray();
        }

        public void Decrypt(byte[] input, out byte[] output)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            using var inS = new MemoryStream(input, writable: false);
            using var outS = new MemoryStream();
            DecryptStream(inS, outS, null, CancellationToken.None);
            output = outS.ToArray();
        }

        public Task<byte[]> EncryptAsync(byte[] input, IProgress<double> progress = null, CancellationToken ct = default)
            => Task.Run(() =>
            {
                using var inS = new MemoryStream(input, writable: false);
                using var outS = new MemoryStream();
                EncryptStream(inS, outS, progress, ct);
                return outS.ToArray();
            }, ct);

        public Task<byte[]> DecryptAsync(byte[] input, IProgress<double> progress = null, CancellationToken ct = default)
            => Task.Run(() =>
            {
                using var inS = new MemoryStream(input, writable: false);
                using var outS = new MemoryStream();
                DecryptStream(inS, outS, progress, ct);
                return outS.ToArray();
            }, ct);

        public Task EncryptAsync(Stream input, Stream output, IProgress<double> progress = null, CancellationToken ct = default)
            => Task.Run(() => EncryptStream(input, output, progress, ct), ct);

        public Task DecryptAsync(Stream input, Stream output, IProgress<double> progress = null, CancellationToken ct = default)
            => Task.Run(() => DecryptStream(input, output, progress, ct), ct);

        public Task EncryptFileAsync(string inputFilePath, string outputFilePath,
            IProgress<double> progress = null, CancellationToken ct = default)
            => Task.Run(() => FileOperation(inputFilePath, outputFilePath, true, progress, ct), ct);

        public Task DecryptFileAsync(string inputFilePath, string outputFilePath,
            IProgress<double> progress = null, CancellationToken ct = default)
            => Task.Run(() => FileOperation(inputFilePath, outputFilePath, false, progress, ct), ct);


        private void FileOperation(string inPath, string outPath, bool encrypt,
            IProgress<double> progress, CancellationToken ct)
        {
            if (Path.GetFullPath(inPath) == Path.GetFullPath(outPath))
                throw new ArgumentException("Входной и выходной файлы должны различаться.");

            bool ok = false;
            try
            {
                using (var inS = new FileStream(inPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
                using (var outS = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.SequentialScan))
                {
                    if (encrypt) EncryptStream(inS, outS, progress, ct);
                    else DecryptStream(inS, outS, progress, ct);
                    outS.Flush();
                }
                ok = true;
            }
            finally
            {
                if (!ok)
                {
                    try { File.Delete(outPath); } catch { }
                }
            }
        }

        private void EncryptStream(Stream input, Stream output, IProgress<double> progress, CancellationToken ct)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (output == null) throw new ArgumentNullException(nameof(output));

            int chunk = _chunkBlocks * _bs;
            State st = NewState();
            long total = input.CanSeek ? input.Length - input.Position : -1;
            long done = 0;
            byte[] buf = new byte[chunk];

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = ReadFull(input, buf, chunk);
                bool last = n < chunk;

                byte[] src;
                int len;
                if (last)
                {
                    byte[] tail = new byte[n];
                    Buffer.BlockCopy(buf, 0, tail, 0, n);
                    src = PaddingService.AddPadding(tail, _bs, _paddingMode);
                    len = src.Length;
                }
                else
                {
                    src = buf;
                    len = n;
                }

                byte[] dst = new byte[len];
                EncryptChunk(src, dst, len, st, ct);
                output.Write(dst, 0, len);

                done += n;
                if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
                if (last) break;
            }
            progress?.Report(1.0);
        }

        private void DecryptStream(Stream input, Stream output, IProgress<double> progress, CancellationToken ct)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (output == null) throw new ArgumentNullException(nameof(output));

            int chunk = _chunkBlocks * _bs;
            State st = NewState();
            long total = input.CanSeek ? input.Length - input.Position : -1;
            long done = 0;

            byte[] cur = new byte[chunk];
            byte[] next = new byte[chunk];

            ct.ThrowIfCancellationRequested();
            int curN = ReadFull(input, cur, chunk);
            if (curN == 0)
            {
                if (_paddingMode == AppPaddingMode.Zeros)
                {
                    progress?.Report(1.0);
                    return;
                }
                throw new CryptographicException("Шифротекст пуст.");
            }

            while (true)
            {
                int nextN = curN == chunk ? ReadFull(input, next, chunk) : 0;
                bool last = nextN == 0;

                if (curN % _bs != 0)
                    throw new CryptographicException("Длина шифротекста должна быть кратна размеру блока.");

                ct.ThrowIfCancellationRequested();
                byte[] dst = new byte[curN];
                DecryptChunk(cur, dst, curN, st, ct);

                if (last)
                {
                    byte[] plain = PaddingService.RemovePadding(dst, _bs, _paddingMode);
                    output.Write(plain, 0, plain.Length);
                }
                else
                {
                    output.Write(dst, 0, curN);
                }

                done += curN;
                if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
                if (last) break;

                (cur, next) = (next, cur);
                curN = nextN;
            }
            progress?.Report(1.0);
        }

        private static int ReadFull(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int r = s.Read(buf, got, count - got);
                if (r <= 0) break;
                got += r;
            }
            return got;
        }


        private sealed class State
        {
            public byte[] Prev;   
            public byte[] PrevP;  
            public long Block;  
        }

        private State NewState() => new State
        {
            Prev = _iv != null ? (byte[])_iv.Clone() : new byte[_bs],
            PrevP = new byte[_bs],
            Block = 0
        };

        private byte[] Slice(byte[] a, int blockIndex)
        {
            byte[] r = new byte[_bs];
            Buffer.BlockCopy(a, blockIndex * _bs, r, 0, _bs);
            return r;
        }

        private void EncryptChunk(byte[] src, byte[] dst, int len, State st, CancellationToken ct)
        {
            int bs = _bs;
            int blocks = len / bs;

            switch (_cipherMode)
            {
                case CipherMode.ECB:
                    ForBlocks(blocks, ct, (a, b) =>
                    {
                        for (int i = a; i < b; i++)
                            Buffer.BlockCopy(_cipher.EncryptBlock(Slice(src, i)), 0, dst, i * bs, bs);
                    });
                    break;

                case CipherMode.CTR:
                case CipherMode.RandomDelta:
                    XorKeystream(src, dst, blocks, st.Block, ct);
                    break;

                case CipherMode.CBC:
                {
                    byte[] prev = st.Prev;
                    for (int i = 0; i < blocks; i++)
                    {
                        if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                        byte[] p = Slice(src, i);
                        for (int j = 0; j < bs; j++) p[j] ^= prev[j];
                        byte[] c = _cipher.EncryptBlock(p);
                        Buffer.BlockCopy(c, 0, dst, i * bs, bs);
                        prev = c;
                    }
                    st.Prev = prev;
                    break;
                }

                case CipherMode.PCBC:
                {
                    byte[] prevP = st.PrevP, prevC = st.Prev;
                    for (int i = 0; i < blocks; i++)
                    {
                        if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                        byte[] p = Slice(src, i);
                        byte[] x = new byte[bs];
                        for (int j = 0; j < bs; j++) x[j] = (byte)(p[j] ^ prevP[j] ^ prevC[j]);
                        byte[] c = _cipher.EncryptBlock(x);
                        Buffer.BlockCopy(c, 0, dst, i * bs, bs);
                        prevP = p;
                        prevC = c;
                    }
                    st.PrevP = prevP;
                    st.Prev = prevC;
                    break;
                }

                case CipherMode.CFB:
                {
                    byte[] prevC = st.Prev;
                    for (int i = 0; i < blocks; i++)
                    {
                        if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                        byte[] e = _cipher.EncryptBlock(prevC);
                        byte[] c = new byte[bs];
                        for (int j = 0; j < bs; j++) c[j] = (byte)(src[i * bs + j] ^ e[j]);
                        Buffer.BlockCopy(c, 0, dst, i * bs, bs);
                        prevC = c;
                    }
                    st.Prev = prevC;
                    break;
                }

                case CipherMode.OFB:
                    OfbPass(src, dst, blocks, st, ct);
                    break;

                default:
                    throw new NotSupportedException($"Режим {_cipherMode} не поддерживается.");
            }

            st.Block += blocks;
        }

        private void DecryptChunk(byte[] src, byte[] dst, int len, State st, CancellationToken ct)
        {
            int bs = _bs;
            int blocks = len / bs;

            switch (_cipherMode)
            {
                case CipherMode.ECB:
                    ForBlocks(blocks, ct, (a, b) =>
                    {
                        for (int i = a; i < b; i++)
                            Buffer.BlockCopy(_cipher.DecryptBlock(Slice(src, i)), 0, dst, i * bs, bs);
                    });
                    break;

                case CipherMode.CTR:
                case CipherMode.RandomDelta:
                    XorKeystream(src, dst, blocks, st.Block, ct);
                    break;

                case CipherMode.CBC:
                {
                    byte[] first = st.Prev;
                    ForBlocks(blocks, ct, (a, b) =>
                    {
                        for (int i = a; i < b; i++)
                        {
                            byte[] d = _cipher.DecryptBlock(Slice(src, i));
                            if (i == 0)
                                for (int j = 0; j < bs; j++) d[j] ^= first[j];
                            else
                                for (int j = 0; j < bs; j++) d[j] ^= src[(i - 1) * bs + j];
                            Buffer.BlockCopy(d, 0, dst, i * bs, bs);
                        }
                    });
                    if (blocks > 0) st.Prev = Slice(src, blocks - 1);
                    break;
                }

                case CipherMode.CFB:
                {
                    byte[] first = st.Prev;
                    ForBlocks(blocks, ct, (a, b) =>
                    {
                        for (int i = a; i < b; i++)
                        {
                            byte[] prevC = i == 0 ? first : Slice(src, i - 1);
                            byte[] e = _cipher.EncryptBlock(prevC);
                            for (int j = 0; j < bs; j++)
                                dst[i * bs + j] = (byte)(src[i * bs + j] ^ e[j]);
                        }
                    });
                    if (blocks > 0) st.Prev = Slice(src, blocks - 1);
                    break;
                }

                case CipherMode.PCBC:
                {
                    byte[] prevP = st.PrevP, prevC = st.Prev;
                    for (int i = 0; i < blocks; i++)
                    {
                        if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                        byte[] c = Slice(src, i);
                        byte[] d = _cipher.DecryptBlock(c);
                        byte[] p = new byte[bs];
                        for (int j = 0; j < bs; j++) p[j] = (byte)(d[j] ^ prevP[j] ^ prevC[j]);
                        Buffer.BlockCopy(p, 0, dst, i * bs, bs);
                        prevP = p;
                        prevC = c;
                    }
                    st.PrevP = prevP;
                    st.Prev = prevC;
                    break;
                }

                case CipherMode.OFB:
                    OfbPass(src, dst, blocks, st, ct);
                    break;

                default:
                    throw new NotSupportedException($"Режим {_cipherMode} не поддерживается.");
            }

            st.Block += blocks;
        }

        private void OfbPass(byte[] src, byte[] dst, int blocks, State st, CancellationToken ct)
        {
            byte[] o = st.Prev;
            for (int i = 0; i < blocks; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                o = _cipher.EncryptBlock(o);
                for (int j = 0; j < _bs; j++)
                    dst[i * _bs + j] = (byte)(src[i * _bs + j] ^ o[j]);
            }
            st.Prev = o;
        }

        private void XorKeystream(byte[] src, byte[] dst, int blocks, long firstBlock, CancellationToken ct)
        {
            int bs = _bs;
            bool delta = _cipherMode == CipherMode.RandomDelta;
            ForBlocks(blocks, ct, (a, b) =>
            {
                for (int i = a; i < b; i++)
                {
                    long idx = firstBlock + i;
                    byte[] counter = delta
                        ? GenerateDeltaCounter(_iv, _delta, idx, bs)
                        : GenerateCtrCounter(_iv, idx, bs);
                    byte[] ks = _cipher.EncryptBlock(counter);
                    for (int j = 0; j < bs; j++)
                        dst[i * bs + j] = (byte)(src[i * bs + j] ^ ks[j]);
                }
            });
        }

        private static void ForBlocks(int blocks, CancellationToken ct, Action<int, int> body)
        {
            const int Segment = 512;
            int segments = (blocks + Segment - 1) / Segment;
            if (segments <= 1)
            {
                ct.ThrowIfCancellationRequested();
                body(0, blocks);
                return;
            }
            Parallel.For(0, segments, new ParallelOptions { CancellationToken = ct }, s =>
            {
                int a = s * Segment;
                int b = Math.Min(blocks, a + Segment);
                body(a, b);
            });
        }

        private static byte[] ResolveDelta(object[] extraParams, int blockSize)
        {
            byte[] delta;
            if (extraParams != null && extraParams.Length > 0 && extraParams[0] is byte[] d)
            {
                if (d.Length != blockSize)
                    throw new ArgumentException($"Длина дельты должна быть {blockSize} байт.");
                delta = (byte[])d.Clone();
            }
            else
            {
                // Δ не передана: генерируем случайную (а не постоянную), иначе режим перестал бы быть «Random».
                // Получить её для передачи второй стороне можно через свойство Delta.
                delta = GenerateDelta(blockSize);
            }
            delta[delta.Length - 1] |= 1; // нечётная дельта
            return delta;
        }

        private static byte[] GenerateCtrCounter(byte[] iv, long blockIndex, int blockSize)
        {
            byte[] counter = new byte[blockSize];
            Buffer.BlockCopy(iv, 0, counter, 0, Math.Min(iv.Length, blockSize));

            ulong carry = (ulong)blockIndex;
            for (int i = blockSize - 1; i >= 0 && carry > 0; i--)
            {
                ulong sum = counter[i] + (carry & 0xFF);
                counter[i] = (byte)sum;
                carry = (carry >> 8) + (sum >> 8);
            }
            return counter;
        }

        private static byte[] GenerateDeltaCounter(byte[] iv, byte[] delta, long blockIndex, int blockSize)
        {
            byte[] counter = new byte[blockSize];
            Buffer.BlockCopy(iv, 0, counter, 0, Math.Min(iv.Length, blockSize));
            if (blockIndex == 0) return counter;

            ulong idx = (ulong)blockIndex;
            ulong carry = 0;
            for (int k = blockSize - 1; k >= 0; k--)
            {
                ulong product = (ulong)delta[k] * idx;
                ulong sum = (ulong)counter[k] + (product & 0xFF) + carry;
                counter[k] = (byte)sum;
                carry = (product >> 8) + (sum >> 8);
            }
            return counter;
        }
    }
}
