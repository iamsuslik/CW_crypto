using System.Numerics;
using System.Security.Cryptography;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;

namespace MyCryptoProject.Tests;

public class DiffieHellmanTests
{
    [Fact]
    public void BothSidesComputeTheSameSecret()
    {
        var alice = new DiffieHellman(DhGroup.Modp2048);
        var bob = new DiffieHellman(DhGroup.Modp2048);
        byte[] sA = alice.ComputeSharedSecret(bob.GetPublicKeyBytes());
        byte[] sB = bob.ComputeSharedSecret(alice.GetPublicKeyBytes());
        Assert.Equal(sA, sB);
        Assert.Equal(256, sA.Length);
    }

    [Fact]
    public void ModPow_MatchesBigIntegerModPow()
    {
        for (int i = 0; i < 50; i++)
        {
            var b = new BigInteger(RandomNumberGenerator.GetBytes(64), isUnsigned: true);
            var e = new BigInteger(RandomNumberGenerator.GetBytes(64), isUnsigned: true);
            var m = new BigInteger(RandomNumberGenerator.GetBytes(64), isUnsigned: true) | 1;
            Assert.Equal(BigInteger.ModPow(b, e, m), DiffieHellman.ModPow(b, e, m));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DegeneratePublicValuesAreRejected(int value)
    {
        var dh = new DiffieHellman(DhGroup.Modp2048);
        byte[] y = new byte[256];
        y[^1] = (byte)value;
        Assert.Throws<CryptographicException>(() => dh.ComputeSharedSecret(y));
    }

    [Fact]
    public void PMinusOneIsRejected()
    {
        var dh = new DiffieHellman(DhGroup.Modp2048);
        byte[] y = (DhGroup.Modp2048.P - 1).ToByteArray(isUnsigned: true, isBigEndian: true);
        Assert.Throws<CryptographicException>(() => dh.ComputeSharedSecret(y));
    }

    [Fact]
    public void ChatKeyDependsOnChatAndAlgorithm()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(256);
        Guid chat = Guid.NewGuid();
        byte[] k1 = ChatKeyDerivation.DeriveChatKey(secret, chat, CipherAlgorithm.RC6);
        byte[] k2 = ChatKeyDerivation.DeriveChatKey(secret, chat, CipherAlgorithm.Twofish);
        byte[] k3 = ChatKeyDerivation.DeriveChatKey(secret, Guid.NewGuid(), CipherAlgorithm.RC6);
        Assert.Equal(32, k1.Length);
        Assert.NotEqual(k1, k2);
        Assert.NotEqual(k1, k3);
        Assert.Equal(k1, ChatKeyDerivation.DeriveChatKey(secret, chat, CipherAlgorithm.RC6));
    }
}
