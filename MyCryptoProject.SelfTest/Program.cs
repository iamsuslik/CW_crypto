using System.Numerics;
using System.Security.Cryptography;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Context;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Interfaces;
using MyCryptoProject.Core.Padding;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using AppPad = MyCryptoProject.Core.Enums.PaddingMode;

int fails = 0, passes = 0;
void Check(string name, bool ok)
{
    if (ok) passes++; else { fails++; Console.WriteLine("FAIL: " + name); }
}
byte[] H(string s) => Convert.FromHexString(s.Replace(" ", ""));
bool Eq(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

// ---------- 1. Официальные векторы ----------
{
    var pt2 = H("02132435465768798a9bacbdcedfe0f1");
    var k = H("0123456789abcdef0112233445566778899aabbccddeeff01032547698badcfe");
    var rc6 = new (byte[] key, byte[] pt, string ct)[] {
        (new byte[16], new byte[16], "8fc3a53656b1f778c129df4e9848a41e"),
        (k[..16], pt2, "524e192f4715c6231f51f6367ea43f18"),
        (new byte[24], new byte[16], "6cd61bcb190b30384e8a3f168690ae82"),
        (k[..24], pt2, "688329d019e505041e52e92af95291d4"),
        (new byte[32], new byte[16], "8f5fbd0510d15fa893fa3fda6e857ec2"),
        (k[..32], pt2, "c8241816f0d7e48920ad16a1674e5d48"),
    };
    foreach (var v in rc6)
    {
        var c = new RC6Cipher(); c.SetKey(v.key);
        var e = c.EncryptBlock(v.pt);
        Check($"RC6 vector {v.key.Length * 8}", Convert.ToHexString(e).ToLower() == v.ct && Eq(c.DecryptBlock(e), v.pt));
    }
    var tf = new (int n, string ct)[] {
        (16, "9F589F5CF6122C32B6BFEC2F2AE8C35A"),
        (24, "EFA71F788965BD4453F860178FC19101"),
        (32, "57FF739D4DC92C1BD7FC01700CC8216F") };
    foreach (var v in tf)
    {
        var c = new TwofishCipher(); c.SetKey(new byte[v.n]);
        var e = c.EncryptBlock(new byte[16]);
        Check($"Twofish vector {v.n * 8}", Convert.ToHexString(e) == v.ct && Eq(c.DecryptBlock(e), new byte[16]));
    }
    // RC6 с пустым ключом не должен падать
    try { new RC6Cipher().SetKey(new byte[0]); Check("RC6 empty key", true); }
    catch { Check("RC6 empty key", false); }
}

// ---------- 2. Паддинг ----------
{
    int bs = 16;
    foreach (AppPad m in Enum.GetValues(typeof(AppPad)))
        foreach (int len in new[] { 0, 1, 15, 16, 17, 31, 32 })
        {
            var d = new byte[len]; new Random(len).NextBytes(d);
            if (len > 0) d[len - 1] |= 1;               // для Zeros: последний байт ненулевой
            var p = PaddingService.AddPadding(d, bs, m);
            Check($"pad len%16 {m}/{len}", p.Length % bs == 0 && (m == AppPad.Zeros ? p.Length == (len + 15) / 16 * 16 : p.Length == (len / 16 + 1) * 16));
            Check($"pad roundtrip {m}/{len}", Eq(PaddingService.RemovePadding(p, bs, m), d));
        }
    // формат
    var x = PaddingService.AddPadding(new byte[] { 1, 2, 3 }, 8, AppPad.PKCS7);
    Check("PKCS7 format", Eq(x, new byte[] { 1, 2, 3, 5, 5, 5, 5, 5 }));
    x = PaddingService.AddPadding(new byte[] { 1, 2, 3 }, 8, AppPad.AnsiX923);
    Check("X923 format", Eq(x, new byte[] { 1, 2, 3, 0, 0, 0, 0, 5 }));
    x = PaddingService.AddPadding(new byte[] { 1, 2, 3 }, 8, AppPad.Zeros);
    Check("Zeros format", Eq(x, new byte[] { 1, 2, 3, 0, 0, 0, 0, 0 }));
    x = PaddingService.AddPadding(new byte[8], 8, AppPad.Zeros);
    Check("Zeros no extra block", x.Length == 8);
    // некорректная набивка -> исключение
    bool Throws(Action a) { try { a(); return false; } catch (CryptographicException) { return true; } }
    Check("PKCS7 bad value", Throws(() => PaddingService.RemovePadding(new byte[] { 1, 2, 3, 4, 5, 6, 7, 9 }, 8, AppPad.PKCS7)));
    Check("PKCS7 bad body", Throws(() => PaddingService.RemovePadding(new byte[] { 1, 2, 3, 4, 5, 6, 3, 3 }, 8, AppPad.PKCS7)));
    Check("PKCS7 zero", Throws(() => PaddingService.RemovePadding(new byte[] { 1, 2, 3, 4, 5, 6, 7, 0 }, 8, AppPad.PKCS7)));
    Check("X923 bad body", Throws(() => PaddingService.RemovePadding(new byte[] { 1, 2, 3, 4, 5, 9, 0, 3 }, 8, AppPad.AnsiX923)));
    Check("ISO bad value", Throws(() => PaddingService.RemovePadding(new byte[] { 1, 2, 3, 4, 5, 6, 7, 200 }, 8, AppPad.Iso10126)));
    Check("len not multiple", Throws(() => PaddingService.RemovePadding(new byte[7], 8, AppPad.PKCS7)));
}

// ---------- 3. Эталонная (наивная) реализация режимов для сверки ----------
BigInteger Mod128 = BigInteger.One << 128;
byte[] BE(BigInteger v)
{
    v = ((v % Mod128) + Mod128) % Mod128;
    var b = v.ToByteArray(isUnsigned: true, isBigEndian: true);
    var r = new byte[16]; Buffer.BlockCopy(b, 0, r, 16 - b.Length, b.Length); return r;
}
BigInteger Int(byte[] a) => new BigInteger(a, isUnsigned: true, isBigEndian: true);
byte[] Xor(byte[] a, byte[] b) { var r = new byte[a.Length]; for (int i = 0; i < a.Length; i++) r[i] = (byte)(a[i] ^ b[i]); return r; }
byte[] Ref(ISymmetricCipher c, CipherMode m, byte[] padded, byte[] iv, byte[] delta)
{
    var res = new byte[padded.Length];
    int n = padded.Length / 16;
    byte[] prev = iv?.ToArray(), prevP = new byte[16];
    for (int i = 0; i < n; i++)
    {
        var p = padded[(i * 16)..(i * 16 + 16)];
        byte[] o;
        switch (m)
        {
            case CipherMode.ECB: o = c.EncryptBlock(p); break;
            case CipherMode.CBC: o = c.EncryptBlock(Xor(p, prev)); prev = o; break;
            case CipherMode.PCBC: o = c.EncryptBlock(Xor(Xor(p, prevP), prev)); prevP = p; prev = o; break;
            case CipherMode.CFB: o = Xor(p, c.EncryptBlock(prev)); prev = o; break;
            case CipherMode.OFB: prev = c.EncryptBlock(prev); o = Xor(p, prev); break;
            case CipherMode.CTR: o = Xor(p, c.EncryptBlock(BE(Int(iv) + i))); break;
            case CipherMode.RandomDelta: o = Xor(p, c.EncryptBlock(BE(Int(iv) + (BigInteger)i * Int(delta)))); break;
            default: throw new Exception();
        }
        Buffer.BlockCopy(o, 0, res, i * 16, 16);
    }
    return res;
}

var key16 = H("000102030405060708090a0b0c0d0e0f");
var iv = H("f0e0d0c0b0a090807060504030201000");
var deltaIn = H("0123456789abcdef0123456789abcdee"); // чётная: контекст сделает нечётной
var deltaEff = deltaIn.ToArray(); deltaEff[15] |= 1;
var rnd = new Random(12345);

// ---------- 4. Сверка контекста с эталоном (малые порции -> проверка границ порций) ----------
foreach (var cipherName in new[] { "RC6", "AES", "Twofish" })
{
    Func<ISymmetricCipher> mk = cipherName switch { "RC6" => () => new RC6Cipher(), "AES" => () => new AesBlock(), _ => () => new TwofishCipher() };
    var refc = mk(); refc.SetKey(key16);
    int[] lens = cipherName == "Twofish" ? new[] { 0, 1, 16, 113, 400 } : new[] { 0, 1, 15, 16, 17, 111, 112, 113, 224, 225, 1500, 9000 };
    foreach (CipherMode m in Enum.GetValues(typeof(CipherMode)))
        foreach (int len in lens)
        {
            var data = new byte[len]; rnd.NextBytes(data);
            var padded = PaddingService.AddPadding(data, 16, AppPad.PKCS7);
            var expected = Ref(refc, m, padded, m == CipherMode.ECB ? null : iv, deltaEff);
            foreach (int cb in new[] { 7, 1, 65536 })
            {
                var ctx = new SymmetricCryptoContext(mk(), key16, m, AppPad.PKCS7, m == CipherMode.ECB ? null : iv, deltaIn) { ChunkBlocks = cb };
                ctx.Encrypt(data, out var enc);
                Check($"{cipherName} {m} len={len} chunk={cb} == reference", Eq(enc, expected));
                ctx.Decrypt(enc, out var dec);
                Check($"{cipherName} {m} len={len} chunk={cb} roundtrip", Eq(dec, data));
            }
        }
}

// ---------- 5. Сверка с System.Security.Cryptography (AES) ----------
{
    var aes = Aes.Create(); aes.Key = key16;
    foreach (int len in new[] { 0, 5, 16, 100, 1000 })
    {
        var d = new byte[len]; rnd.NextBytes(d);
        var cbc = aes.EncryptCbc(d, iv, System.Security.Cryptography.PaddingMode.PKCS7);
        var ecb = aes.EncryptEcb(d, System.Security.Cryptography.PaddingMode.PKCS7);
        var cfb = aes.EncryptCfb(d, iv, System.Security.Cryptography.PaddingMode.PKCS7, 128);
        foreach (var (m, exp) in new[] { (CipherMode.CBC, cbc), (CipherMode.ECB, ecb), (CipherMode.CFB, cfb) })
        {
            var ctx = new SymmetricCryptoContext(new AesBlock(), key16, m, AppPad.PKCS7, m == CipherMode.ECB ? null : iv) { ChunkBlocks = 3 };
            ctx.Encrypt(d, out var e);
            Check($"AES-{m} == .NET (len={len})", Eq(e, exp));
        }
    }
}

// ---------- 6. Round-trip: все режимы x все набивки ----------
foreach (var cipherName in new[] { "RC6", "Twofish" })
    foreach (CipherMode m in Enum.GetValues(typeof(CipherMode)))
        foreach (AppPad pm in Enum.GetValues(typeof(AppPad)))
            foreach (int len in new[] { 0, 1, 15, 16, 17, 64, 333 })
            {
                ISymmetricCipher c = cipherName == "RC6" ? new RC6Cipher() : new TwofishCipher();
                var d = new byte[len]; rnd.NextBytes(d); if (len > 0) d[len - 1] |= 1;
                var ctx = new SymmetricCryptoContext(c, key16, m, pm, m == CipherMode.ECB ? null : iv) { ChunkBlocks = 5 };
                ctx.Encrypt(d, out var e); ctx.Decrypt(e, out var r);
                Check($"{cipherName} {m}/{pm} len={len}", Eq(r, d));
            }

// ---------- 7. Валидация параметров ----------
{
    bool Thr<T>(Action a) where T : Exception { try { a(); return false; } catch (T) { return true; } }
    Check("CBC without IV", Thr<ArgumentException>(() => new SymmetricCryptoContext(new RC6Cipher(), key16, CipherMode.CBC, AppPad.PKCS7, null)));
    Check("IV wrong length", Thr<ArgumentException>(() => new SymmetricCryptoContext(new RC6Cipher(), key16, CipherMode.CBC, AppPad.PKCS7, new byte[8])));
    Check("ECB without IV ok", !Thr<Exception>(() => new SymmetricCryptoContext(new RC6Cipher(), key16, CipherMode.ECB, AppPad.PKCS7, null)));
    var bad = new SymmetricCryptoContext(new RC6Cipher(), key16, CipherMode.CBC, AppPad.PKCS7, iv);
    Check("ciphertext not multiple of block", Thr<CryptographicException>(() => bad.Decrypt(new byte[17], out _)));
    Check("empty ciphertext", Thr<CryptographicException>(() => bad.Decrypt(new byte[0], out _)));
    // неверный ключ -> (детерминированно для этих значений) ошибка набивки
    var enc = new SymmetricCryptoContext(new RC6Cipher(), key16, CipherMode.CBC, AppPad.PKCS7, iv);
    enc.Encrypt(Enumerable.Range(0, 100).Select(i => (byte)i).ToArray(), out var ct);
    var wk = key16.ToArray(); wk[0] ^= 1;
    var wrong = new SymmetricCryptoContext(new RC6Cipher(), wk, CipherMode.CBC, AppPad.PKCS7, iv);
    Check("wrong key -> padding error", Thr<CryptographicException>(() => wrong.Decrypt(ct, out _)));
    var g1 = SymmetricCryptoContext.GenerateIv(16); var g2 = SymmetricCryptoContext.GenerateIv(16);
    Check("GenerateIv", g1.Length == 16 && !Eq(g1, g2));
    Check("GenerateDelta odd", (SymmetricCryptoContext.GenerateDelta(16)[15] & 1) == 1);
}

// ---------- 8. Файлы, прогресс, отмена (порция по умолчанию 1 МиБ) ----------
{
    string dir = Path.Combine(Path.GetTempPath(), "cryptotest_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    string src = Path.Combine(dir, "src.bin"), enc = Path.Combine(dir, "enc.bin"), dec = Path.Combine(dir, "dec.bin");
    var big = new byte[3 * 1024 * 1024 + 123]; rnd.NextBytes(big); big[^1] |= 1;
    File.WriteAllBytes(src, big);

    foreach (var m in new[] { CipherMode.ECB, CipherMode.CBC, CipherMode.PCBC, CipherMode.CFB, CipherMode.OFB, CipherMode.CTR, CipherMode.RandomDelta })
    {
        var ctx = new SymmetricCryptoContext(new RC6Cipher(), key16, m, AppPad.PKCS7, m == CipherMode.ECB ? null : iv);
        var reports = new List<double>();
        var pr = new SyncProgress(reports.Add);
        await ctx.EncryptFileAsync(src, enc, pr);
        bool mono = true; for (int i = 1; i < reports.Count; i++) if (reports[i] < reports[i - 1]) mono = false;
        Check($"file {m} progress monotonic & reaches 1.0", mono && reports.Count > 2 && reports[^1] == 1.0);
        Check($"file {m} ciphertext size", new FileInfo(enc).Length == ((big.Length / 16) + 1) * 16);
        await ctx.DecryptFileAsync(enc, dec);
        Check($"file {m} roundtrip 3MB", Eq(File.ReadAllBytes(dec), big));
        // тот же результат, что и в памяти
        ctx.Encrypt(big, out var mem);
        Check($"file {m} == in-memory", Eq(File.ReadAllBytes(enc), mem));
    }

    // файл, кратный размеру порции ровно (1 МиБ): набивка = целый блок
    var exact = new byte[1024 * 1024]; rnd.NextBytes(exact);
    File.WriteAllBytes(src, exact);
    var c2 = new SymmetricCryptoContext(new RC6Cipher(), key16, CipherMode.CBC, AppPad.PKCS7, iv);
    await c2.EncryptFileAsync(src, enc); await c2.DecryptFileAsync(enc, dec);
    Check("file exactly one chunk", Eq(File.ReadAllBytes(dec), exact) && new FileInfo(enc).Length == exact.Length + 16);

    // отмена
    File.WriteAllBytes(src, big);
    var cts = new CancellationTokenSource();
    var c3 = new SymmetricCryptoContext(new RC6Cipher(), key16, CipherMode.CBC, AppPad.PKCS7, iv);
    var pr3 = new SyncProgress(p => { if (p > 0.3) cts.Cancel(); });
    bool cancelled = false;
    try { await c3.EncryptFileAsync(src, enc, pr3, cts.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    Check("cancel -> OperationCanceledException", cancelled);
    Check("cancel -> partial output deleted", !File.Exists(enc));

    // отмена до старта
    var cts2 = new CancellationTokenSource(); cts2.Cancel();
    bool cancelled2 = false;
    try { await c3.EncryptFileAsync(src, enc, null, cts2.Token); } catch (OperationCanceledException) { cancelled2 = true; }
    Check("pre-cancelled token", cancelled2);

    // неверный ключ при дешифровании файла: ошибка и нет мусорного файла
    await c2.EncryptFileAsync(src, enc);
    var wk = key16.ToArray(); wk[3] ^= 0x40;
    var cw = new SymmetricCryptoContext(new RC6Cipher(), wk, CipherMode.CBC, AppPad.PKCS7, iv);
    bool wrongKeyErr = false;
    try { await cw.DecryptFileAsync(enc, dec); } catch (CryptographicException) { wrongKeyErr = true; }
    Check("file wrong key -> CryptographicException", wrongKeyErr && !File.Exists(dec));

    Directory.Delete(dir, true);
}

Console.WriteLine($"\nPASSED: {passes}   FAILED: {fails}");
return fails == 0 ? 0 : 1;

class SyncProgress : IProgress<double>
{
    readonly Action<double> a; public SyncProgress(Action<double> a) { this.a = a; }
    public void Report(double v) => a(v);   // синхронно, без SynchronizationContext
}

// AES в роли "эталонного" блочного шифра для сверки режимов с System.Security.Cryptography
class AesBlock : ISymmetricCipher
{
    Aes aes;
    public int BlockSizeBytes => 16;
    public void SetKey(byte[] key) { aes = Aes.Create(); aes.Key = key; }
    public byte[] EncryptBlock(byte[] b) => aes.EncryptEcb(b, System.Security.Cryptography.PaddingMode.None);
    public byte[] DecryptBlock(byte[] b) => aes.DecryptEcb(b, System.Security.Cryptography.PaddingMode.None);
}

