using System.Security.Cryptography;
using System.Text;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;
using MyCryptoProject.Core.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using AppPad = MyCryptoProject.Core.Enums.PaddingMode;

/// <summary>Проверки фабрики, вывода ключа, формата сообщений, нарезки и сборки фрагментов.</summary>
public static class MessagingChecks
{
    private static Action<string, bool> C;

    public static void Run(Action<string, bool> check)
    {
        C = check;
        Section("factory", Factory);
        Section("kdf", Kdf);
        Section("header", Header);
        Section("params", Params);
        Section("concat", Concat);
        Section("fragmenting", Fragmenting);
        Section("assembling", Assembling);
        Section("end-to-end", EndToEnd);
    }

    // неожиданное исключение внутри раздела - это провал проверки, а не падение всей программы
    private static void Section(string name, Action body)
    {
        try { body(); }
        catch (Exception ex) { C($"section {name} crashed: {ex.GetType().Name}: {ex.Message}", false); }
    }

    // ---------------------------------------------------------------- вспомогательное

    private static bool Eq(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);
    private static byte[] H(string s) => Convert.FromHexString(s.Replace(" ", ""));
    private static bool Thr<T>(Action a) where T : Exception { try { a(); return false; } catch (T) { return true; } }
    private static byte[] Rnd(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    private static byte[] Seq(int n) { var b = new byte[n]; for (int i = 0; i < n; i++) b[i] = (byte)(i * 7 + 3); return b; }
    private static void Shuffle<T>(List<T> l, Random r) { for (int i = l.Count - 1; i > 0; i--) { int j = r.Next(i + 1); (l[i], l[j]) = (l[j], l[i]); } }
    private static readonly DateTimeOffset T0 = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "mcp-msg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    private sealed class TrackStream : MemoryStream
    {
        public static int Open, MaxOpen;
        private bool _closed;
        public TrackStream(byte[] b) : base(b, false) { int o = Interlocked.Increment(ref Open); if (o > MaxOpen) MaxOpen = o; }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed) { _closed = true; Interlocked.Decrement(ref Open); }
            base.Dispose(disposing);
        }
    }

    private static byte[] ReadAll(Stream s) { using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); }

    //  1. фабрика

    private static void Factory()
    {
        foreach (var alg in CipherFactory.Supported)
            foreach (int len in new[] { 16, 24, 32 })
            {
                byte[] key = Seq(len);
                var c = CipherFactory.Create(alg, key);
                byte[] blk = Seq(16), e = c.EncryptBlock(blk);
                C($"factory {alg}/{len} roundtrip", c.BlockSizeBytes == 16 && !Eq(e, blk) && Eq(c.DecryptBlock(e), blk));

                var other = CipherFactory.Create(alg, Rnd(len, 5));
                C($"factory {alg}/{len} instances independent", !Eq(other.EncryptBlock(blk), e) && Eq(c.EncryptBlock(blk), e));

                byte[] copy = (byte[])key.Clone();
                var c2 = CipherFactory.Create(alg, copy);
                Array.Clear(copy);
                C($"factory {alg}/{len} key copied", Eq(c2.EncryptBlock(blk), e));
            }

        foreach (int bad in new[] { 0, 1, 15, 17, 23, 25, 31, 33, 64 })
            C($"factory bad key length {bad}", Thr<ArgumentException>(() => CipherFactory.Create(CipherAlgorithm.RC6, new byte[bad])));
        C("factory null key", Thr<ArgumentNullException>(() => CipherFactory.Create(CipherAlgorithm.Twofish, null)));
        C("factory unknown algorithm", Thr<NotSupportedException>(() => CipherFactory.Create((CipherAlgorithm)99, new byte[16])));
        C("factory block size", CipherFactory.GetBlockSize(CipherAlgorithm.RC6) == 16 && CipherFactory.GetBlockSize(CipherAlgorithm.Twofish) == 16);
        C("factory block size unknown", Thr<NotSupportedException>(() => CipherFactory.GetBlockSize((CipherAlgorithm)7)));
        C("factory key lengths", CipherFactory.IsValidKeyLength(16) && CipherFactory.IsValidKeyLength(24) && CipherFactory.IsValidKeyLength(32)
            && !CipherFactory.IsValidKeyLength(0) && !CipherFactory.IsValidKeyLength(20) && CipherFactory.ChatKeyLength == 32);
        C("factory parse", CipherFactory.Parse("rc6") == CipherAlgorithm.RC6 && CipherFactory.Parse(" Twofish ") == CipherAlgorithm.Twofish);
        C("factory parse bad", Thr<ArgumentException>(() => CipherFactory.Parse("AES")) && Thr<ArgumentNullException>(() => CipherFactory.Parse(null)));
        C("factory names", CipherFactory.ToName(CipherAlgorithm.RC6) == "RC6" && CipherFactory.ToName(CipherAlgorithm.Twofish) == "Twofish"
            && Thr<NotSupportedException>(() => CipherFactory.ToName((CipherAlgorithm)42)));
        C("factory names roundtrip", CipherFactory.Supported.All(a => CipherFactory.Parse(CipherFactory.ToName(a)) == a));

        // официальные векторы через фабрику
        var rc6 = CipherFactory.Create(CipherAlgorithm.RC6, new byte[16]);
        C("factory RC6 KAT", Convert.ToHexString(rc6.EncryptBlock(new byte[16])).ToLower() == "8fc3a53656b1f778c129df4e9848a41e");
        var tf = CipherFactory.Create(CipherAlgorithm.Twofish, new byte[16]);
        C("factory Twofish KAT", Convert.ToHexString(tf.EncryptBlock(new byte[16])) == "9F589F5CF6122C32B6BFEC2F2AE8C35A");
    }

    //  2. вывод ключа

    private static void Kdf()
    {
        foreach (var g in new[] { DhGroup.Modp2048, DhGroup.Modp3072 })
            for (int i = 0; i < 6; i++)
            {
                var a = new DiffieHellman(g); var b = new DiffieHellman(g);
                byte[] za = a.ComputeSharedSecret(b.GetPublicKeyBytes());
                byte[] zb = b.ComputeSharedSecret(a.GetPublicKeyBytes());
                Guid id = Guid.NewGuid();
                foreach (var alg in CipherFactory.Supported)
                {
                    byte[] ka = ChatKeyDerivation.DeriveChatKey(za, id, alg), kb = ChatKeyDerivation.DeriveChatKey(zb, id, alg);
                    C($"kdf both sides equal ({g.ByteLength * 8}, {alg})", ka.Length == 32 && Eq(ka, kb));
                    byte[] info = Encoding.UTF8.GetBytes(id.ToString("D") + "|" + alg);
                    byte[] input = new byte[4 + za.Length + info.Length];
                    input[3] = 1; za.CopyTo(input, 4); info.CopyTo(input, 4 + za.Length);
                    C($"kdf matches SHA-256(1||Z||info) ({alg})", Eq(ka, SHA256.HashData(input)));
                }
                C("kdf other chat differs", !Eq(ChatKeyDerivation.DeriveChatKey(za, id, CipherAlgorithm.RC6), ChatKeyDerivation.DeriveChatKey(za, Guid.NewGuid(), CipherAlgorithm.RC6)));
                C("kdf other algorithm differs", !Eq(ChatKeyDerivation.DeriveChatKey(za, id, CipherAlgorithm.RC6), ChatKeyDerivation.DeriveChatKey(za, id, CipherAlgorithm.Twofish)));
                C("kdf deterministic", Eq(ChatKeyDerivation.DeriveChatKey(za, id, CipherAlgorithm.RC6), ChatKeyDerivation.DeriveChatKey(za, id, CipherAlgorithm.RC6)));
            }

        // секрет с нулевым старшим байтом: важна фиксированная длина
        byte[] z0 = new byte[256]; z0[255] = 5;
        byte[] z1 = z0[1..];
        Guid cid = Guid.NewGuid();
        C("kdf leading zeros kept", !Eq(ChatKeyDerivation.DeriveChatKey(z0, cid, CipherAlgorithm.RC6), ChatKeyDerivation.DeriveChatKey(z1, cid, CipherAlgorithm.RC6)));

        C("kdf null secret", Thr<ArgumentNullException>(() => ChatKeyDerivation.DeriveChatKey(null, cid, CipherAlgorithm.RC6)));
        C("kdf empty secret", Thr<ArgumentException>(() => ChatKeyDerivation.DeriveChatKey(Array.Empty<byte>(), cid, CipherAlgorithm.RC6)));
        C("kdf empty chat id", Thr<ArgumentException>(() => ChatKeyDerivation.DeriveChatKey(z0, Guid.Empty, CipherAlgorithm.RC6)));
        C("kdf unknown algorithm", Thr<NotSupportedException>(() => ChatKeyDerivation.DeriveChatKey(z0, cid, (CipherAlgorithm)9)));

        // ключ действительно годится для шифра
        var k = ChatKeyDerivation.DeriveChatKey(z0, cid, CipherAlgorithm.Twofish);
        C("kdf key usable", CipherFactory.IsValidKeyLength(k.Length) && CipherFactory.Create(CipherAlgorithm.Twofish, k) != null);
    }

    // 3. заголовок

    private static byte[] Be64(long v) { var b = new byte[8]; for (int i = 7; i >= 0; i--) { b[i] = (byte)v; v >>= 8; } return b; }

    private static byte[] Raw(byte kind, long ms, int nameLen, byte[] name, int mimeLen, byte[] mime, long len)
    {
        var l = new List<byte> { kind };
        l.AddRange(Be64(ms));
        l.Add((byte)(nameLen >> 8)); l.Add((byte)nameLen); l.AddRange(name);
        l.Add((byte)(mimeLen >> 8)); l.Add((byte)mimeLen); l.AddRange(mime);
        l.AddRange(Be64(len));
        return l.ToArray();
    }

    private static bool BadHeader(byte[] data) => Thr<MessageFormatException>(() => MessageHeader.Read(new MemoryStream(data), 1000000));

    private static void Header()
    {
        long ms = 1_700_000_000_123;
        var h = new MessageHeader(MessageKind.File, DateTimeOffset.FromUnixTimeMilliseconds(ms), "a.txt", "text/x", 258);
        byte[] expect = Raw(2, ms, 5, Encoding.UTF8.GetBytes("a.txt"), 6, Encoding.UTF8.GetBytes("text/x"), 258);
        C("header exact bytes", Eq(h.ToBytes(), expect) && h.SerializedLength == 32 && expect.Length == 32);

        var back = MessageHeader.Read(new MemoryStream(expect), 1000000);
        C("header roundtrip", back.Kind == MessageKind.File && back.FileName == "a.txt" && back.MimeType == "text/x"
            && back.ContentLength == 258 && back.SentAt.ToUnixTimeMilliseconds() == ms);

        var ru = new MessageHeader(MessageKind.File, T0, "файл ☃.pdf", "application/pdf", 0);
        var ru2 = MessageHeader.Read(new MemoryStream(ru.ToBytes()), 10);
        C("header unicode name", ru2.FileName == "файл ☃.pdf" && ru2.ContentLength == 0);

        var ms1 = new MemoryStream(expect.Concat(new byte[] { 9, 9, 9 }).ToArray());
        MessageHeader.Read(ms1, 1000000);
        C("header stops at content", ms1.Position == 32);

        using (var t = MessageWriter.OpenText("Привет", T0))
            C("text message is 33 bytes", t.Length == 33);

        for (int cut = 0; cut < expect.Length; cut++)
            C($"header truncated at {cut}", BadHeader(expect[..cut]));

        C("header bad kind 0", BadHeader(Raw(0, ms, 0, new byte[0], 0, new byte[0], 1)));
        C("header bad kind 3", BadHeader(Raw(3, ms, 0, new byte[0], 0, new byte[0], 1)));
        C("header name too long", BadHeader(Raw(2, ms, 256, new byte[256], 0, new byte[0], 1)));
        C("header name length huge", BadHeader(Raw(2, ms, 60000, new byte[10], 0, new byte[0], 1)));
        C("header mime too long", BadHeader(Raw(2, ms, 0, new byte[0], 128, new byte[128], 1)));
        C("header invalid utf8", BadHeader(Raw(2, ms, 2, new byte[] { 0xFF, 0xFE }, 0, new byte[0], 1)));
        C("header length over limit", BadHeader(Raw(2, ms, 0, new byte[0], 0, new byte[0], 1000001)));
        C("header negative length", BadHeader(Raw(2, ms, 0, new byte[0], 0, new byte[0], -1)));
        C("header time out of range", BadHeader(Raw(2, long.MaxValue, 0, new byte[0], 0, new byte[0], 1)));
        C("header text with name", BadHeader(Raw(1, ms, 1, new byte[] { 65 }, 0, new byte[0], 1)));

        C("header ctor text with name", Thr<ArgumentException>(() => new MessageHeader(MessageKind.Text, T0, "x", "", 1)));
        C("header ctor long name", Thr<ArgumentException>(() => new MessageHeader(MessageKind.File, T0, new string('я', 128), "", 1)));
        C("header ctor 255-byte name ok", !Thr<Exception>(() => new MessageHeader(MessageKind.File, T0, new string('a', 255), "", 1)));
        C("header ctor negative length", Thr<ArgumentOutOfRangeException>(() => new MessageHeader(MessageKind.File, T0, "a", "", -5)));
        C("header ctor bad kind", Thr<MessageFormatException>(() => new MessageHeader((MessageKind)7, T0, "", "", 0)));

        // чтение содержимого: точная длина, набивка Zeros, лишнее и недостающее
        byte[] hd = new MessageHeader(MessageKind.File, T0, "f", "", 20).ToBytes();
        byte[] body = Seq(20);
        byte[] ok = hd.Concat(body).ToArray();
        C("reader exact", Eq(ReadAll(MessageReader.Open(new MemoryStream(ok), 16, AppPad.PKCS7).Content), body));
        C("reader extra data", Thr<MessageFormatException>(() => ReadAll(MessageReader.Open(new MemoryStream(ok.Concat(new byte[] { 1 }).ToArray()), 16, AppPad.PKCS7).Content)));
        C("reader short PKCS7", Thr<MessageFormatException>(() => ReadAll(MessageReader.Open(new MemoryStream(ok[..^1]), 16, AppPad.PKCS7).Content)));
        byte[] zerosBody = hd.Concat(Seq(5)).ToArray();                    // не хватает 15 нулей
        var zr = ReadAll(MessageReader.Open(new MemoryStream(zerosBody), 16, AppPad.Zeros).Content);
        C("reader zeros deficit 15", zr.Length == 20 && Eq(zr[..5], Seq(5)) && zr[5..].All(x => x == 0));
        C("reader zeros deficit 16", Thr<MessageFormatException>(() => ReadAll(MessageReader.Open(new MemoryStream(hd.Concat(Seq(4)).ToArray()), 16, AppPad.Zeros).Content)));
        C("reader zeros no deficit", Eq(ReadAll(MessageReader.Open(new MemoryStream(ok), 16, AppPad.Zeros).Content), body));
        C("reader zeros extra data", Thr<MessageFormatException>(() => ReadAll(MessageReader.Open(new MemoryStream(ok.Concat(new byte[] { 0 }).ToArray()), 16, AppPad.Zeros).Content)));
        C("reader read text kind check", Thr<InvalidOperationException>(() => MessageReader.Open(new MemoryStream(ok), 16, AppPad.PKCS7).ReadText()));
    }

    //  параметры шифрования

    private static void Params()
    {
        foreach (CipherMode m in Enum.GetValues(typeof(CipherMode)))
        {
            var p = CipherParams.Create(m, 16);
            C($"params {m} lengths", p.Iv.Length == (m == CipherMode.ECB ? 0 : 16) && p.Delta.Length == (m == CipherMode.RandomDelta ? 16 : 0));
            C($"params {m} validate", !Thr<Exception>(() => p.Validate(m, 16)));
            C($"params {m} fresh", m == CipherMode.ECB || !p.SameAs(CipherParams.Create(m, 16)));
            foreach (CipherMode other in Enum.GetValues(typeof(CipherMode)))
            {
                bool same = (m == CipherMode.ECB) == (other == CipherMode.ECB) && (m == CipherMode.RandomDelta) == (other == CipherMode.RandomDelta);
                C($"params {m} vs mode {other}", Thr<MessageFormatException>(() => p.Validate(other, 16)) == !same);
            }
        }
        var rd = CipherParams.Create(CipherMode.RandomDelta, 16);
        C("params delta odd", (rd.Delta[15] & 1) == 1);
        C("params bad version", Thr<MessageFormatException>(() => new CipherParams(2, rd.Iv, rd.Delta).Validate(CipherMode.RandomDelta, 16)));
        C("params wrong iv length", Thr<MessageFormatException>(() => new CipherParams(1, new byte[8], null).Validate(CipherMode.CBC, 16)));
        byte[] iv = Seq(16);
        var cp = new CipherParams(1, iv, null);
        iv[0] ^= 0xFF;
        C("params cloned", cp.Iv[0] == Seq(16)[0] && cp.SameAs(new CipherParams(1, Seq(16), null)) && !cp.SameAs(new CipherParams(1, iv, null)));
    }

    //  склеенный поток

    private static void Concat()
    {
        int[] lens = { 0, 5, 0, 1000, 1, 333, 0 };
        byte[] all = Rnd(lens.Sum(), 11);
        var openers = new List<Func<Stream>>(); int off = 0;
        foreach (int l in lens) { byte[] part = all[off..(off + l)]; off += l; openers.Add(() => new TrackStream(part)); }

        foreach (int bufSize in new[] { 1, 7, 4096 })
        {
            TrackStream.Open = 0; TrackStream.MaxOpen = 0;
            using var cs = new ConcatStream(openers, lens.Select(x => (long)x).ToList());
            using var ms = new MemoryStream(); byte[] buf = new byte[bufSize]; int r;
            while ((r = cs.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, r);
            C($"concat read all buf={bufSize}", Eq(ms.ToArray(), all) && cs.Position == all.Length && cs.Length == all.Length);
            C($"concat handles released buf={bufSize}", TrackStream.Open == 0 && TrackStream.MaxOpen == 1);
        }

        using (var cs = new ConcatStream(openers, lens.Select(x => (long)x).ToList()))
        {
            var rnd = new Random(3); bool ok = true;
            for (int i = 0; i < 200; i++)
            {
                int pos = rnd.Next(all.Length), n = Math.Min(rnd.Next(1, 80), all.Length - pos);
                cs.Position = pos; byte[] b = new byte[n]; int got = 0, r;
                while (got < n && (r = cs.Read(b, got, n - got)) > 0) got += r;
                ok &= got == n && Eq(b, all[pos..(pos + n)]);
            }
            C("concat random seeks", ok);
            cs.Seek(0, SeekOrigin.End);
            C("concat read at end", cs.Read(new byte[10], 0, 10) == 0);
            C("concat seek past end", Thr<IOException>(() => cs.Seek(1, SeekOrigin.End)) && Thr<ArgumentOutOfRangeException>(() => cs.Position = all.Length + 1));
            C("concat read-only", !cs.CanWrite && Thr<NotSupportedException>(() => cs.Write(new byte[1], 0, 1)));
        }

        var a = new MemoryStream(Seq(10)); var b2 = new MemoryStream(Seq(20));
        var of = ConcatStream.Of(a, b2);
        C("concat Of", of.Length == 30 && Eq(ReadAll(of), Seq(10).Concat(Seq(20)).ToArray()));
        of.Position = 5;
        C("concat Of seek back", ReadAll(of).Length == 25);
        of.Dispose();
        C("concat Of owns streams", !a.CanRead && !b2.CanRead);

        var wrong = new ConcatStream(new List<Func<Stream>> { () => new MemoryStream(new byte[4]) }, new List<long> { 5 });
        C("concat length mismatch", Thr<IOException>(() => wrong.ReadExactly(new byte[5], 0, 5)));
        C("concat negative length", Thr<ArgumentOutOfRangeException>(() => new ConcatStream(new List<Func<Stream>> { () => null }, new List<long> { -1 })));
    }

    //  4. нарезка

    private static FragmentationOptions Opt(int f = 1000, int max = 2048) => new FragmentationOptions { FragmentSize = f, MaxFragments = max };
    private static CipherParams P16() => CipherParams.Create(CipherMode.CBC, 16);

    private static void Fragmenting()
    {
        int f = 1024;
        C("count 1", Fragmenter.CountFragments(1, f) == 1);
        C("count f-1", Fragmenter.CountFragments(f - 1, f) == 1);
        C("count f", Fragmenter.CountFragments(f, f) == 1);
        C("count f+1", Fragmenter.CountFragments(f + 1, f) == 2);
        C("count 2f", Fragmenter.CountFragments(2 * f, f) == 2);
        C("count 2f+1", Fragmenter.CountFragments(2 * f + 1, f) == 3);
        C("count 0 throws", Thr<ArgumentOutOfRangeException>(() => Fragmenter.CountFragments(0, f)));
        C("count bad size", Thr<ArgumentOutOfRangeException>(() => Fragmenter.CountFragments(5, 0)));

        foreach (int len in new[] { 1, 999, 1000, 1001, 2000, 10000, 10001 })
        {
            byte[] data = Rnd(len, len); var id = Guid.NewGuid(); var p = P16();
            var frags = Fragmenter.Split(new MemoryStream(data), len, id, p, Opt(1000)).ToList();
            C($"split {len}: count", frags.Count == (len + 999) / 1000 && frags.All(x => x.Total == frags.Count));
            C($"split {len}: indices", frags.Select((x, i) => x.Index == i && x.MessageId == id && ReferenceEquals(x.Params, p)).All(x => x));
            C($"split {len}: sizes", frags.Take(frags.Count - 1).All(x => x.Payload.Length == 1000) && frags.Last().Payload.Length == len - 1000 * (frags.Count - 1));
            C($"split {len}: concat equals", Eq(frags.SelectMany(x => x.Payload).ToArray(), data));
        }

        byte[] d2 = Rnd(5500, 9);
        var sync = Fragmenter.Split(new MemoryStream(d2), d2.Length, Guid.Empty, P16(), Opt(1000)).ToList();
        var asyn = new List<Fragment>();
        Task.Run(async () => { await foreach (var x in Fragmenter.SplitAsync(new MemoryStream(d2), d2.Length, Guid.Empty, P16(), Opt(1000))) asyn.Add(x); }).GetAwaiter().GetResult();
        C("split async equals sync", sync.Count == asyn.Count && sync.Zip(asyn).All(z => z.First.Index == z.Second.Index && Eq(z.First.Payload, z.Second.Payload)));

        C("split too large", Thr<MessageTooLargeException>(() => Fragmenter.Split(new MemoryStream(new byte[501]), 501, Guid.NewGuid(), P16(), Opt(100, 5))));
        C("split exactly at limit", !Thr<Exception>(() => Fragmenter.Split(new MemoryStream(new byte[500]), 500, Guid.NewGuid(), P16(), Opt(100, 5)).ToList()));
        C("split stream too short", Thr<EndOfStreamException>(() => Fragmenter.Split(new MemoryStream(new byte[50]), 100, Guid.NewGuid(), P16(), Opt(40)).ToList()));
        C("split null stream", Thr<ArgumentNullException>(() => Fragmenter.Split(null, 5, Guid.NewGuid(), P16(), Opt())));
        C("split bad options", Thr<ArgumentOutOfRangeException>(() => Fragmenter.Split(new MemoryStream(new byte[5]), 5, Guid.NewGuid(), P16(), Opt(0))));
        var cts = new CancellationTokenSource(); cts.Cancel();
        C("split async cancelled", Thr<OperationCanceledException>(() =>
            Task.Run(async () => { await foreach (var x in Fragmenter.SplitAsync(new MemoryStream(d2), d2.Length, Guid.Empty, P16(), Opt(1000), cts.Token)) { } }).GetAwaiter().GetResult()));

        C("options default", new FragmentationOptions().FragmentSize == 256 * 1024 && new FragmentationOptions().MaxMessageBytes == 512L * 1024 * 1024);
        C("options invalid", Thr<ArgumentOutOfRangeException>(() => new FragmentationOptions { MaxFragments = 0 }.Validate())
            && Thr<ArgumentOutOfRangeException>(() => new FragmentationOptions { IncompleteTimeout = TimeSpan.Zero }.Validate())
            && Thr<ArgumentOutOfRangeException>(() => new FragmentationOptions { MaxIncompleteMessages = 0 }.Validate()));
    }

    //  сборка

    private static List<Fragment> Make(byte[] data, int f, Guid id, CipherParams p = null)
        => Fragmenter.Split(new MemoryStream(data), data.Length, id, p ?? P16(), Opt(f)).ToList();

    private static void Assembling()
    {
        string dir = TempDir();
        try
        {
            var asm = new FragmentAssembler(dir, Opt(1000));

            // перемешанные фрагменты с дубликатами
            byte[] data = Rnd(12345, 1); var id = Guid.NewGuid();
            var frags = Make(data, 1000, id);
            var seq = new List<Fragment>(frags);
            var rnd = new Random(7);
            for (int i = 0; i < 6; i++) seq.Add(frags[rnd.Next(frags.Count)]);
            Shuffle(seq, rnd);
            var seen = new HashSet<int>(); AssembledMessage got = null; bool statusOk = true; int lastReceived = 0;
            foreach (var fr in seq)
            {
                var r = asm.Add(fr);
                bool isNew = seen.Add(fr.Index);
                if (got != null) { statusOk &= r.Status == AddStatus.Duplicate; continue; }
                if (!isNew) { statusOk &= r.Status == AddStatus.Duplicate && r.Received == lastReceived; continue; }
                lastReceived = r.Received;
                if (seen.Count == frags.Count) { statusOk &= r.Status == AddStatus.Complete && r.Message != null; got = r.Message; }
                else statusOk &= r.Status == AddStatus.Accepted && r.Received == seen.Count && r.Total == frags.Count;
            }
            C("assembler statuses", statusOk && got != null);
            using (var s = got.OpenRead())
                C("assembler bytes equal", Eq(ReadAll(s), data) && got.Length == data.Length && got.FragmentCount == frags.Count);
            C("assembler params kept", got.Params.SameAs(frags[0].Params) && got.MessageId == id);
            C("assembler none incomplete", asm.IncompleteCount == 0);
            got.Dispose();
            C("assembler dispose removes files", !Directory.Exists(Path.Combine(dir, id.ToString("N"))));
            C("assembler late duplicate ignored", asm.Add(frags[0]).Status == AddStatus.Duplicate && asm.IncompleteCount == 0);

            // обратный порядок и одиночный фрагмент
            byte[] d2 = Rnd(3500, 2); var id2 = Guid.NewGuid(); var f2 = Make(d2, 1000, id2); f2.Reverse();
            AssembledMessage m2 = null; foreach (var fr in f2) { var r = asm.Add(fr); if (r.Status == AddStatus.Complete) m2 = r.Message; }
            using (var s = m2.OpenRead()) C("assembler reverse order", Eq(ReadAll(s), d2));
            m2.Dispose();
            byte[] d3 = Rnd(50, 3); var r3 = asm.Add(Make(d3, 1000, Guid.NewGuid())[0]);
            C("assembler single fragment", r3.Status == AddStatus.Complete);
            using (var s = r3.Message.OpenRead()) C("assembler single bytes", Eq(ReadAll(s), d3));
            r3.Message.Dispose();

            // некорректные фрагменты
            var good = Make(Rnd(2500, 4), 1000, Guid.NewGuid());
            Fragment With(Fragment f, Guid? id = null, int? index = null, int? total = null, CipherParams p = null, byte[] payload = null)
                => new Fragment(id ?? f.MessageId, index ?? f.Index, total ?? f.Total, p ?? f.Params, payload ?? f.Payload);
            Func<Fragment, bool> Bad = f => Thr<MessageFormatException>(() => asm.Add(f));
            C("reject total 0", Bad(With(good[0], total: 0)));
            C("reject total over max", Bad(With(good[0], total: 2049)));
            C("reject index -1", Bad(With(good[0], index: -1)));
            C("reject index = total", Bad(With(good[0], index: good[0].Total)));
            C("reject empty payload", Bad(With(good[0], payload: new byte[0])));
            C("reject oversize payload", Bad(With(good[0], payload: new byte[1001])));
            C("reject bad version", Bad(With(good[0], p: new CipherParams(9, good[0].Params.Iv, null))));
            C("rejects leave nothing", asm.IncompleteCount == 0 && Directory.GetDirectories(dir).Length == 0);

            asm.Add(good[0]);
            C("reject total mismatch", Bad(With(good[1], total: good[0].Total + 1)));
            C("reject params mismatch", Bad(With(good[1], p: CipherParams.Create(CipherMode.CBC, 16))));
            asm.Add(good[1]); var done = asm.Add(good[2]);
            using (var s = done.Message.OpenRead()) C("assembler intact after rejects", done.Status == AddStatus.Complete && ReadAll(s).Length == 2500);
            done.Message.Dispose();

            // лимит незавершённых сообщений
            var lim = new FragmentAssembler(TempDir(), new FragmentationOptions { FragmentSize = 1000, MaxIncompleteMessages = 2 });
            var ma = Make(Rnd(2500, 5), 1000, Guid.NewGuid()); var mb = Make(Rnd(2500, 6), 1000, Guid.NewGuid()); var mc = Make(Rnd(2500, 7), 1000, Guid.NewGuid());
            lim.Add(ma[0]); lim.Add(mb[0]);
            C("incomplete limit", Thr<MessageFormatException>(() => lim.Add(mc[0])) && lim.IncompleteCount == 2);
            lim.Add(ma[1]); var fin = lim.Add(ma[2]); fin.Message.Dispose();
            C("limit frees after completion", lim.Add(mc[0]).Status == AddStatus.Accepted);

            // таймаут
            var clock = new FakeTime(); string dirT = TempDir();
            var tm = new FragmentAssembler(dirT, new FragmentationOptions { FragmentSize = 1000, IncompleteTimeout = TimeSpan.FromHours(1) }, clock);
            var mt = Make(Rnd(2500, 8), 1000, Guid.NewGuid()); tm.Add(mt[0]);
            clock.Advance(TimeSpan.FromMinutes(59)); C("timeout not yet", tm.PurgeExpired() == 0 && tm.IncompleteCount == 1);
            clock.Advance(TimeSpan.FromMinutes(2)); C("timeout purge", tm.PurgeExpired() == 1 && tm.IncompleteCount == 0 && Directory.GetDirectories(dirT).Length == 0);
            C("timeout late fragment ignored", tm.Add(mt[1]).Status == AddStatus.Duplicate);
            var mt2 = Make(Rnd(2500, 9), 1000, Guid.NewGuid()); tm.Add(mt2[0]); clock.Advance(TimeSpan.FromMinutes(40)); tm.Add(mt2[1]); clock.Advance(TimeSpan.FromMinutes(40));
            C("timeout counts from last activity", tm.PurgeExpired() == 0 && tm.IncompleteCount == 1);

            // отмена пользователем
            var disc = new FragmentAssembler(TempDir(), Opt(1000)); var md = Make(Rnd(2500, 10), 1000, Guid.NewGuid());
            disc.Add(md[0]); disc.Discard(md[0].MessageId);
            C("discard removes", disc.IncompleteCount == 0 && disc.Add(md[1]).Status == AddStatus.Duplicate && disc.IncompleteCount == 0);

            // перезапуск программы
            string dirR = TempDir(); byte[] dr = Rnd(7777, 12); var idr = Guid.NewGuid(); var fr2 = Make(dr, 1000, idr, CipherParams.Create(CipherMode.RandomDelta, 16));
            var a1 = new FragmentAssembler(dirR, Opt(1000));
            for (int i = 0; i < 4; i++) a1.Add(fr2[i]);
            string stale = Path.Combine(dirR, idr.ToString("N"), "p000007.tmp"); File.WriteAllBytes(stale, new byte[10]);
            Directory.CreateDirectory(Path.Combine(dirR, "foreign")); Directory.CreateDirectory(Path.Combine(dirR, Guid.NewGuid().ToString("N")));
            var a2 = new FragmentAssembler(dirR, Opt(1000));
            var rec = a2.Recover();
            C("recover keeps partial", rec.Count == 0 && a2.IncompleteCount == 1);
            C("recover cleans temp and broken", !File.Exists(stale) && Directory.Exists(Path.Combine(dirR, "foreign")) && Directory.GetDirectories(dirR).Length == 2);
            AssembledMessage fm = null;
            foreach (var fr in fr2) { var r = a2.Add(fr); if (r.Status == AddStatus.Complete) fm = r.Message; }
            using (var s = fm.OpenRead()) C("recover continues to completion", Eq(ReadAll(s), dr) && fm.Params.SameAs(fr2[0].Params));
            fm.Dispose();

            string dirC = TempDir(); byte[] dc = Rnd(4000, 13); var fc = Make(dc, 1000, Guid.NewGuid());
            var c1 = new FragmentAssembler(dirC, Opt(1000)); foreach (var fr in fc) c1.Add(fr);     // сообщение не обработано
            var rec2 = new FragmentAssembler(dirC, Opt(1000)).Recover();
            C("recover returns complete", rec2.Count == 1);
            using (var s = rec2[0].OpenRead()) C("recover complete bytes", Eq(ReadAll(s), dc));
            rec2[0].Dispose();

            // параллельный приём
            string dirP = TempDir(); var pa = new FragmentAssembler(dirP, Opt(500));
            var datas = Enumerable.Range(0, 3).Select(i => Rnd(5000 + i, 100 + i)).ToArray();
            var all = new List<Fragment>(); foreach (var d in datas) all.AddRange(Make(d, 500, Guid.NewGuid()));
            Shuffle(all, new Random(5)); var completes = new List<AssembledMessage>(); object lk = new object(); bool noErr = true;
            Parallel.ForEach(all, new ParallelOptions { MaxDegreeOfParallelism = 8 }, fr =>
            {
                try { var r = pa.Add(fr); if (r.Status == AddStatus.Complete) lock (lk) completes.Add(r.Message); }
                catch { noErr = false; }
            });
            C("parallel add", noErr && completes.Count == 3 && pa.IncompleteCount == 0);
            bool okAll = true;
            foreach (var m in completes) { using var s = m.OpenRead(); byte[] b = ReadAll(s); okAll &= datas.Any(d => Eq(d, b)); m.Dispose(); }
            C("parallel bytes", okAll);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    //  сквозная проверка

    private static void RoundTrip(string label, CipherAlgorithm alg, CipherMode mode, AppPad pad, byte[] content, string dir, int fragSize, int seed)
    {
        try
        {
            byte[] key = Rnd(32, seed);
            var p = CipherParams.Create(mode, 16);
            var sendCtx = MessageCrypto.CreateContext(alg, key, mode, pad, p);
            string cfile = Path.Combine(dir, "c.bin");
            using (var plain = MessageWriter.OpenContent(MessageKind.File, "отчёт.pdf", "application/pdf", T0, new MemoryStream(content)))
            using (var fs = File.Create(cfile))
                sendCtx.EncryptAsync(plain, fs).GetAwaiter().GetResult();
            byte[] cipher = File.ReadAllBytes(cfile);
            bool blocks = cipher.Length % 16 == 0 && cipher.Length >= content.Length;

            var opt = Opt(fragSize);
            List<Fragment> frags;
            using (var cs = File.OpenRead(cfile)) frags = Fragmenter.Split(cs, cipher.Length, Guid.NewGuid(), p, opt).ToList();
            bool pure = Eq(frags.SelectMany(x => x.Payload).ToArray(), cipher) && (mode == CipherMode.ECB || !Eq(cipher[..16], p.Iv));

            var seq = new List<Fragment>(frags); var rnd = new Random(seed);
            for (int i = 0; i < 3; i++) seq.Add(frags[rnd.Next(frags.Count)]);
            Shuffle(seq, rnd);
            var asm = new FragmentAssembler(Path.Combine(dir, "asm"), opt);
            AssembledMessage msg = null;
            foreach (var fr in seq) { var r = asm.Add(fr); if (r.Status == AddStatus.Complete) msg = r.Message; }

            var recvCtx = MessageCrypto.CreateContext(alg, key, mode, pad, msg.Params);
            byte[] plainBytes;
            using (var inS = msg.OpenRead()) using (var outS = new MemoryStream())
            { recvCtx.DecryptAsync(inS, outS).GetAwaiter().GetResult(); plainBytes = outS.ToArray(); }
            var opened = MessageReader.Open(new MemoryStream(plainBytes), 16, pad);
            byte[] got = ReadAll(opened.Content);
            msg.Dispose();

            C($"e2e {label}", blocks && pure && Eq(got, content) && opened.Header.FileName == "отчёт.pdf"
                && opened.Header.MimeType == "application/pdf" && opened.Header.Kind == MessageKind.File
                && opened.Header.SentAt == T0 && opened.Header.ContentLength == content.Length);
        }
        catch (Exception ex) { C($"e2e {label} (exception {ex.GetType().Name}: {ex.Message})", false); }
    }

    private static void EndToEnd()
    {
        string dir = TempDir();
        try
        {
            int seed = 1;
            foreach (var alg in CipherFactory.Supported)
                foreach (CipherMode mode in Enum.GetValues(typeof(CipherMode)))
                    foreach (AppPad pad in Enum.GetValues(typeof(AppPad)))
                        foreach (int len in new[] { 0, 1, 15, 16, 17, 5000 })
                            RoundTrip($"{alg}/{mode}/{pad}/{len}", alg, mode, pad, Rnd(len, seed), dir, 512, seed++);

            // содержимое, оканчивающееся нулями: для Zeros точную длину возвращает заголовок
            foreach (var alg in CipherFactory.Supported)
                foreach (CipherMode mode in new[] { CipherMode.CBC, CipherMode.CTR, CipherMode.ECB })
                    foreach (int zeros in new[] { 1, 15, 16, 17, 40 })
                    {
                        byte[] content = Seq(30).Concat(new byte[zeros]).ToArray();
                        RoundTrip($"{alg}/{mode}/Zeros/trailing zeros {zeros}", alg, mode, AppPad.Zeros, content, dir, 100, seed++);
                    }

            // пустое и короткое содержимое из одних нулей: Zeros может снять нули и из конца заголовка
            foreach (var alg in CipherFactory.Supported)
                foreach (CipherMode mode in new[] { CipherMode.CBC, CipherMode.CTR, CipherMode.ECB })
                    foreach (int n in new[] { 0, 1, 5, 15, 16, 17, 256 })
                        RoundTrip($"{alg}/{mode}/Zeros/all-zero content {n}", alg, mode, AppPad.Zeros, new byte[n], dir, 100, seed++);

            // большой файл: несколько порций контекста, параллельные режимы, фрагменты 256 КиБ
            foreach (var alg in CipherFactory.Supported)
                foreach (CipherMode mode in new[] { CipherMode.ECB, CipherMode.CBC, CipherMode.CTR, CipherMode.RandomDelta })
                    RoundTrip($"{alg}/{mode}/PKCS7/2 MiB", alg, mode, AppPad.PKCS7, Rnd(2 * 1024 * 1024 + 123, seed), dir, 256 * 1024, seed++);

            // текст "Привет": 33 байта -> 48 байт шифртекста -> один фрагмент, пакета и заголовков в теле нет
            {
                byte[] key = Rnd(32, 77); var p = CipherParams.Create(CipherMode.CBC, 16);
                var ctx = MessageCrypto.CreateContext(CipherAlgorithm.RC6, key, CipherMode.CBC, AppPad.PKCS7, p);
                using var plain = MessageWriter.OpenText("Привет", T0); using var enc = new MemoryStream();
                ctx.EncryptAsync(plain, enc).GetAwaiter().GetResult();
                var one = Fragmenter.Split(new MemoryStream(enc.ToArray()), enc.Length, Guid.NewGuid(), p, new FragmentationOptions()).ToList();
                C("text: 48 bytes, 1 fragment", enc.Length == 48 && one.Count == 1 && one[0].Payload.Length == 48);

                var dec = MessageCrypto.CreateContext(CipherAlgorithm.RC6, key, CipherMode.CBC, AppPad.PKCS7, one[0].Params);
                using var outS = new MemoryStream(); dec.DecryptAsync(new MemoryStream(one[0].Payload), outS).GetAwaiter().GetResult();
                C("text roundtrip", MessageReader.Open(new MemoryStream(outS.ToArray()), 16, AppPad.PKCS7).ReadText() == "Привет");
            }

            // текст с эмодзи и переводами строк
            {
                string text = "Строка 1\r\nLine 2 ☃ \U0001F600\n\tend"; byte[] key = Rnd(32, 78); var p = CipherParams.Create(CipherMode.CFB, 16);
                var ctx = MessageCrypto.CreateContext(CipherAlgorithm.Twofish, key, CipherMode.CFB, AppPad.Iso10126, p);
                using var plain = MessageWriter.OpenText(text, T0); using var enc = new MemoryStream();
                ctx.EncryptAsync(plain, enc).GetAwaiter().GetResult();
                var dec = MessageCrypto.CreateContext(CipherAlgorithm.Twofish, key, CipherMode.CFB, AppPad.Iso10126, p);
                using var outS = new MemoryStream(); dec.DecryptAsync(new MemoryStream(enc.ToArray()), outS).GetAwaiter().GetResult();
                var op = MessageReader.Open(new MemoryStream(outS.ToArray()), 16, AppPad.Iso10126);
                C("unicode text roundtrip", op.Header.Kind == MessageKind.Text && op.ReadText() == text);
            }

            // неверный ключ и подмена IV не дают тихо принять мусор
            {
                int rejected = 0, total = 0;
                foreach (CipherMode mode in Enum.GetValues(typeof(CipherMode)))
                    foreach (AppPad pad in Enum.GetValues(typeof(AppPad)))
                    {
                        total++;
                        var p = CipherParams.Create(mode, 16); byte[] key = Rnd(32, 500 + total);
                        var enc = MessageCrypto.CreateContext(CipherAlgorithm.RC6, key, mode, pad, p);
                        using var plain = MessageWriter.OpenText("секретное сообщение, не короткое", T0); using var ct = new MemoryStream();
                        enc.EncryptAsync(plain, ct).GetAwaiter().GetResult();
                        try
                        {
                            var dec = MessageCrypto.CreateContext(CipherAlgorithm.RC6, Rnd(32, 900 + total), mode, pad, p);
                            using var o = new MemoryStream(); dec.DecryptAsync(new MemoryStream(ct.ToArray()), o).GetAwaiter().GetResult();
                            MessageReader.Open(new MemoryStream(o.ToArray()), 16, pad).ReadText();
                        }
                        catch (Exception ex) when (ex is CryptographicException || ex is MessageFormatException) { rejected++; }
                    }
                C($"wrong key is rejected ({rejected}/{total})", rejected == total);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
