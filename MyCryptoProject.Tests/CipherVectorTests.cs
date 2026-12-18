using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Interfaces;

namespace MyCryptoProject.Tests;

public class CipherVectorTests
{
    private static byte[] H(string hex) => Convert.FromHexString(hex);

    private static void AssertVector(ISymmetricCipher cipher, string key, string plain, string expected)
    {
        cipher.SetKey(H(key));
        byte[] ct = cipher.EncryptBlock(H(plain));
        Assert.Equal(expected, Convert.ToHexString(ct), ignoreCase: true);
        Assert.Equal(H(plain), cipher.DecryptBlock(ct));
    }

    [Theory]
    [InlineData("00000000000000000000000000000000", "00000000000000000000000000000000", "8fc3a53656b1f778c129df4e9848a41e")]
    [InlineData("0123456789abcdef0112233445566778", "02132435465768798a9bacbdcedfe0f1", "524e192f4715c6231f51f6367ea43f18")]
    [InlineData("000000000000000000000000000000000000000000000000", "00000000000000000000000000000000", "6cd61bcb190b30384e8a3f168690ae82")]
    [InlineData("0123456789abcdef0112233445566778899aabbccddeeff0", "02132435465768798a9bacbdcedfe0f1", "688329d019e505041e52e92af95291d4")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000", "00000000000000000000000000000000", "8f5fbd0510d15fa893fa3fda6e857ec2")]
    [InlineData("0123456789abcdef0112233445566778899aabbccddeeff01032547698badcfe", "02132435465768798a9bacbdcedfe0f1", "c8241816f0d7e48920ad16a1674e5d48")]
    public void RC6_MatchesOfficialVectors(string key, string plain, string expected)
        => AssertVector(new RC6Cipher(), key, plain, expected);

    [Theory]
    [InlineData("00000000000000000000000000000000", "00000000000000000000000000000000", "9F589F5CF6122C32B6BFEC2F2AE8C35A")]
    [InlineData("0123456789ABCDEFFEDCBA98765432100011223344556677", "00000000000000000000000000000000", "CFD1D2E5A9BE9CDF501F13B892BD2248")]
    [InlineData("0123456789ABCDEFFEDCBA987654321000112233445566778899AABBCCDDEEFF", "00000000000000000000000000000000", "37527BE0052334B89F0CFCCAE87CFA20")]
    public void Twofish_MatchesOfficialVectors(string key, string plain, string expected)
        => AssertVector(new TwofishCipher(), key, plain, expected);

    [Fact]
    public void Twofish128_IterationTest_49Steps()
    {
        byte[] key = new byte[16], pt = new byte[16];
        for (int i = 0; i < 49; i++)
        {
            var c = new TwofishCipher();
            c.SetKey(key);
            byte[] ct = c.EncryptBlock(pt);
            key = pt;
            pt = ct;
        }
        Assert.Equal("5D9D4EEFFA9151575524F115815A12E0", Convert.ToHexString(pt));
    }
}
