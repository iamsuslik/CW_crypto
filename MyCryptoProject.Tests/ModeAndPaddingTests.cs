using System.Security.Cryptography;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Context;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Padding;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

namespace MyCryptoProject.Tests;

public class ModeAndPaddingTests
{
    public static IEnumerable<object[]> AllCombinations()
    {
        foreach (CipherAlgorithm a in Enum.GetValues<CipherAlgorithm>())
            foreach (CipherMode m in Enum.GetValues<CipherMode>())
                foreach (PaddingMode p in Enum.GetValues<PaddingMode>())
                    yield return new object[] { a, m, p };
    }

    [Theory]
    [MemberData(nameof(AllCombinations))]
    public void RoundTrip_AllLengths(CipherAlgorithm alg, CipherMode mode, PaddingMode padding)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[]? iv = mode == CipherMode.ECB ? null : SymmetricCryptoContext.GenerateIv(16);
        object[] extra = mode == CipherMode.RandomDelta ? new object[] { SymmetricCryptoContext.GenerateDelta(16) } : Array.Empty<object>();

        foreach (int len in new[] { 0, 1, 15, 16, 17, 100, 5000 })
        {
            byte[] data = RandomNumberGenerator.GetBytes(len);
            if (len > 0) data[^1] |= 1; // для Zeros: данные не должны оканчиваться нулём
            var ctx = new SymmetricCryptoContext(CipherFactory.CreateWithoutKey(alg), key, mode, padding, iv, extra) { ChunkBlocks = 7 };
            ctx.Encrypt(data, out byte[] enc);
            Assert.True(enc.Length % 16 == 0, "шифртекст кратен блоку");
            ctx.Decrypt(enc, out byte[] dec);
            Assert.Equal(data, dec);
        }
    }

    [Fact]
    public void Ecb_EqualBlocksGiveEqualCiphertext_CbcDoesNot()
    {
        byte[] key = new byte[16], iv = new byte[16];
        byte[] twoEqualBlocks = new byte[32];
        new SymmetricCryptoContext(new RC6Cipher(), key, CipherMode.ECB, PaddingMode.Zeros).Encrypt(twoEqualBlocks, out var ecb);
        new SymmetricCryptoContext(new RC6Cipher(), key, CipherMode.CBC, PaddingMode.Zeros, iv).Encrypt(twoEqualBlocks, out var cbc);
        Assert.Equal(ecb[..16], ecb[16..32]);
        Assert.NotEqual(cbc[..16], cbc[16..32]);
    }

    [Theory]
    [InlineData(PaddingMode.PKCS7, 13, new byte[] { 3, 3, 3 })]
    [InlineData(PaddingMode.AnsiX923, 13, new byte[] { 0, 0, 3 })]
    [InlineData(PaddingMode.Zeros, 13, new byte[] { 0, 0, 0 })]
    public void Padding_AddsExpectedBytes(PaddingMode mode, int len, byte[] tail)
    {
        byte[] padded = PaddingService.AddPadding(new byte[len], 16, mode);
        Assert.Equal(16, padded.Length);
        Assert.Equal(tail, padded[len..]);
    }

    [Fact]
    public void Pkcs7_FullBlockIsAddedForAlignedData()
    {
        byte[] padded = PaddingService.AddPadding(new byte[16], 16, PaddingMode.PKCS7);
        Assert.Equal(32, padded.Length);
        Assert.All(padded[16..], b => Assert.Equal(16, b));
    }

    [Fact]
    public void Iso10126_LastByteIsLength()
    {
        byte[] padded = PaddingService.AddPadding(new byte[10], 16, PaddingMode.Iso10126);
        Assert.Equal(6, padded[^1]);
        Assert.Equal(new byte[10], PaddingService.RemovePadding(padded, 16, PaddingMode.Iso10126));
    }

    [Fact]
    public void Pkcs7_CorruptedPaddingIsRejected()
    {
        byte[] bad = new byte[16];
        bad[^1] = 5; // остальные байты набивки должны быть 5, а они 0
        Assert.Throws<CryptographicException>(() => PaddingService.RemovePadding(bad, 16, PaddingMode.PKCS7));
    }

    [Fact]
    public void RandomDelta_WithoutExplicitDelta_UsesRandomOddDelta()
    {
        byte[] key = new byte[16], iv = new byte[16];
        var c1 = new SymmetricCryptoContext(new RC6Cipher(), key, CipherMode.RandomDelta, PaddingMode.PKCS7, iv);
        var c2 = new SymmetricCryptoContext(new RC6Cipher(), key, CipherMode.RandomDelta, PaddingMode.PKCS7, iv);
        Assert.NotEqual(c1.Delta, c2.Delta);
        Assert.Equal(1, c1.Delta![^1] & 1);
    }
}
