#nullable disable
using System;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MyCryptoProject.Core.KeyExchange
{
    public sealed class DhGroup
    {
        private const string Hex2048 =
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74" +
            "020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F1437" +
            "4FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF05" +
            "98DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB" +
            "9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
            "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
            "3995497CEA956AE515D2261898FA051015728E5A8AACAA68FFFFFFFFFFFFFFFF";

        private const string Hex3072 =
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74" +
            "020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F1437" +
            "4FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF05" +
            "98DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB" +
            "9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
            "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
            "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33" +
            "A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
            "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864" +
            "D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E2" +
            "08E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF";

        public string Name { get; }
        public BigInteger P { get; }
        public BigInteger G { get; }
        public BigInteger Q { get; }
        public int ByteLength { get; }

        private DhGroup(string name, string hex, int g)
        {
            Name = name;
            P = BigInteger.Parse("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            G = g;
            Q = (P - 1) / 2;
            ByteLength = (int)((P.GetBitLength() + 7) / 8);
        }

        public static readonly DhGroup Modp2048 = new DhGroup("MODP-2048 (RFC 3526, group 14)", Hex2048, 2);
        public static readonly DhGroup Modp3072 = new DhGroup("MODP-3072 (RFC 3526, group 15)", Hex3072, 2);
    }

    public sealed class DiffieHellman
    {
        public DhGroup Group { get; }
        private readonly BigInteger _x; // личный секретный ключ участника

        public BigInteger PublicKey { get; } // публичный ключ y = g^x mod p

        public DiffieHellman(DhGroup group) : this(group, GeneratePrivateKey(group)) { }

        private DiffieHellman(DhGroup group, BigInteger x)
        {
            Group = group ?? throw new ArgumentNullException(nameof(group));
            _x = x;
            PublicKey = ModPow(group.G, x, group.P);
        }


        public static DiffieHellman FromPrivateKeyForTesting(DhGroup group, BigInteger x)
        {
            if (x < 2 || x >= group.Q) throw new ArgumentOutOfRangeException(nameof(x));
            return new DiffieHellman(group, x);
        }

        public byte[] ExportPrivateKey() => ToFixedBytes(_x, Group.ByteLength);

        public static DiffieHellman FromPrivateKey(DhGroup group, byte[] x)
        {
            if (group == null) throw new ArgumentNullException(nameof(group));
            if (x == null) throw new ArgumentNullException(nameof(x));
            if (x.Length != group.ByteLength)
                throw new CryptographicException($"Закрытое значение должно занимать {group.ByteLength} байт, получено {x.Length}.");
            var value = new BigInteger(x, isUnsigned: true, isBigEndian: true);
            if (value < 2 || value >= group.Q) throw new CryptographicException("Закрытое значение вне допустимого диапазона.");
            return new DiffieHellman(group, value);
        }

        public byte[] GetPublicKeyBytes() => ToFixedBytes(PublicKey, Group.ByteLength);

        public static bool IsValidPublicKey(DhGroup group, BigInteger y)
        {
            if (y < 2 || y > group.P - 2) return false;
            return ModPow(y, group.Q, group.P).IsOne;
        }

        public byte[] ComputeSharedSecret(byte[] peerPublicKey)
        {
            if (peerPublicKey == null) throw new ArgumentNullException(nameof(peerPublicKey));
            if (peerPublicKey.Length != Group.ByteLength)
                throw new CryptographicException(
                    $"Открытое значение должно занимать {Group.ByteLength} байт, получено {peerPublicKey.Length}.");

            var y = new BigInteger(peerPublicKey, isUnsigned: true, isBigEndian: true);
            if (!IsValidPublicKey(Group, y))
                throw new CryptographicException("Недопустимое открытое значение Диффи-Хеллмана.");

            BigInteger z = ModPow(y, _x, Group.P);
            if (z.IsOne) throw new CryptographicException("Вырожденный общий секрет.");
            return ToFixedBytes(z, Group.ByteLength);
        }

        public static byte[] DeriveKey(byte[] sharedSecret, int keyLength, byte[] info = null)
        {
            if (sharedSecret == null) throw new ArgumentNullException(nameof(sharedSecret));
            if (keyLength < 1) throw new ArgumentOutOfRangeException(nameof(keyLength));
            info ??= Array.Empty<byte>();

            byte[] result = new byte[keyLength];
            int offset = 0;
            uint counter = 1;
            while (offset < keyLength)
            {
                byte[] input = new byte[4 + sharedSecret.Length + info.Length];
                input[0] = (byte)(counter >> 24);
                input[1] = (byte)(counter >> 16);
                input[2] = (byte)(counter >> 8);
                input[3] = (byte)counter;
                Buffer.BlockCopy(sharedSecret, 0, input, 4, sharedSecret.Length);
                Buffer.BlockCopy(info, 0, input, 4 + sharedSecret.Length, info.Length);

                byte[] hash = SHA256.HashData(input);
                int n = Math.Min(hash.Length, keyLength - offset);
                Buffer.BlockCopy(hash, 0, result, offset, n);
                offset += n;
                counter++;
            }
            return result;
        }

        public static string Fingerprint(byte[] publicKeyA, byte[] publicKeyB)
        {
            byte[] first = publicKeyA, second = publicKeyB;
            if (publicKeyA.AsSpan().SequenceCompareTo(publicKeyB) > 0) { first = publicKeyB; second = publicKeyA; }

            byte[] data = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, data, 0, first.Length);
            Buffer.BlockCopy(second, 0, data, first.Length, second.Length);

            string hex = Convert.ToHexString(SHA256.HashData(data)).Substring(0, 32);
            var sb = new StringBuilder();
            for (int i = 0; i < hex.Length; i += 4)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(hex, i, 4);
            }
            return sb.ToString();
        }

        private static BigInteger GeneratePrivateKey(DhGroup group)
        {
            int qBits = (int)group.Q.GetBitLength();
            int bytes = (qBits + 7) / 8;
            int extraBits = bytes * 8 - qBits;
            byte[] buf = new byte[bytes];
            while (true)
            {
                RandomNumberGenerator.Fill(buf);
                buf[0] &= (byte)(0xFF >> extraBits);
                var x = new BigInteger(buf, isUnsigned: true, isBigEndian: true);
                if (x >= 2 && x < group.Q) return x;
            }
        }

        public static BigInteger ModPow(BigInteger value, BigInteger exponent, BigInteger modulus)
        {
            if (modulus.Sign <= 0) throw new ArgumentOutOfRangeException(nameof(modulus));
            if (exponent.Sign < 0) throw new ArgumentOutOfRangeException(nameof(exponent));
            if (modulus.IsOne) return BigInteger.Zero;

            BigInteger baseNum = ((value % modulus) + modulus) % modulus;
            BigInteger result = BigInteger.One;

            while (exponent > 0)
            {
                if (!exponent.IsEven)
                {
                    result = (result * baseNum) % modulus;
                }
                
                baseNum = (baseNum * baseNum) % modulus;
                
                exponent /= 2;
            }

            return result;
        }

        private static byte[] ToFixedBytes(BigInteger v, int length)
        {
            byte[] raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (raw.Length > length) throw new ArgumentException("Число длиннее заданной длины.");
            byte[] r = new byte[length];
            Buffer.BlockCopy(raw, 0, r, length - raw.Length, raw.Length);
            return r;
        }
    }
}
