using System.Security.Cryptography;
using System.Text;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

namespace MyCryptoProject.ClientLogic.Storage
{
    public enum SecretPurpose : byte { DhPrivate = 1, ChatKey = 2 }

    public interface ISecretProtector
    {
        byte[] Protect(SecretPurpose purpose, Guid chatId, byte[] secret);
        byte[] Unprotect(SecretPurpose purpose, Guid chatId, byte[] blob);
    }

    public static class PasswordKdf
    {
        public const int DefaultIterations = 300_000;
        public const int MinIterations = 1;
        public const int MaxIterations = 10_000_000;
        public const int SaltLength = 16;
        public const int KeyLength = 32;

        public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltLength);

        public static byte[] DeriveMasterKey(string password, byte[] salt, int iterations)
        {
            if (string.IsNullOrEmpty(password)) throw new ArgumentException("Пароль пуст.", nameof(password));
            if (salt == null || salt.Length != SaltLength) throw new ArgumentException("Неверная соль.", nameof(salt));
            if (iterations < MinIterations || iterations > MaxIterations) throw new ArgumentOutOfRangeException(nameof(iterations));
            byte[] pw = Encoding.UTF8.GetBytes(password);
            try { return Rfc2898DeriveBytes.Pbkdf2(pw, salt, iterations, HashAlgorithmName.SHA256, KeyLength); }
            finally { CryptographicOperations.ZeroMemory(pw); }
        }

        public static byte[] MakeCheck(byte[] masterKey) => Labeled("mycrypto.local.check.v1", masterKey);

        internal static byte[] Labeled(string label, byte[] key)
        {
            byte[] label8 = Encoding.UTF8.GetBytes(label);
            byte[] buf = new byte[label8.Length + key.Length];
            label8.CopyTo(buf, 0);
            key.CopyTo(buf, label8.Length);
            try { return SHA256.HashData(buf); }
            finally { CryptographicOperations.ZeroMemory(buf); }
        }
    }


    public sealed class PasswordKeyProtector : ISecretProtector, IDisposable
    {
        private const byte Version = 1;
        private const int TagLength = 32;
        private static readonly int BlockSize = CipherFactory.GetBlockSize(CipherAlgorithm.RC6);

        private readonly byte[] _encKey;
        private readonly byte[] _macKey;

        public PasswordKeyProtector(byte[] masterKey)
        {
            if (masterKey == null || masterKey.Length != PasswordKdf.KeyLength)
                throw new ArgumentException("Мастер-ключ должен занимать 32 байта.", nameof(masterKey));
            _encKey = PasswordKdf.Labeled("mycrypto.local.enc.v1", masterKey);
            _macKey = PasswordKdf.Labeled("mycrypto.local.mac.v1", masterKey);
        }

        public byte[] Protect(SecretPurpose purpose, Guid chatId, byte[] secret)
        {
            if (secret == null || secret.Length == 0) throw new ArgumentException("Секрет пуст.", nameof(secret));

            CipherParams p = CipherParams.Create(CipherMode.CBC, BlockSize);
            var ctx = MessageCrypto.CreateContext(CipherAlgorithm.RC6, _encKey, CipherMode.CBC, PaddingMode.PKCS7, p);
            ctx.Encrypt(secret, out byte[] cipherText);

            byte[] blob = new byte[1 + BlockSize + cipherText.Length + TagLength];
            blob[0] = Version;
            p.Iv.CopyTo(blob, 1);
            cipherText.CopyTo(blob, 1 + BlockSize);
            byte[] tag = Tag(blob.AsSpan(0, blob.Length - TagLength), purpose, chatId);
            tag.CopyTo(blob, blob.Length - TagLength);
            return blob;
        }

        public byte[] Unprotect(SecretPurpose purpose, Guid chatId, byte[] blob)
        {
            if (blob == null) throw new SecretProtectionException("Защищённое значение отсутствует.");
            int bodyLen = blob.Length - 1 - BlockSize - TagLength;
            if (bodyLen < BlockSize || bodyLen % BlockSize != 0 || blob[0] != Version)
                throw new SecretProtectionException("Защищённое значение имеет неверный формат.");

            byte[] expected = Tag(blob.AsSpan(0, blob.Length - TagLength), purpose, chatId);
            if (!CryptographicOperations.FixedTimeEquals(expected, blob.AsSpan(blob.Length - TagLength)))
                throw new SecretProtectionException("Защищённое значение не прошло проверку: оно повреждено, подделано или принадлежит другой записи.");

            try
            {
                byte[] iv = blob.AsSpan(1, BlockSize).ToArray();
                byte[] cipherText = blob.AsSpan(1 + BlockSize, bodyLen).ToArray();
                var p = new CipherParams(CipherParams.CurrentVersion, iv, null);
                var ctx = MessageCrypto.CreateContext(CipherAlgorithm.RC6, _encKey, CipherMode.CBC, PaddingMode.PKCS7, p);
                ctx.Decrypt(cipherText, out byte[] secret);
                if (secret.Length == 0) throw new SecretProtectionException("Защищённое значение пусто.");
                return secret;
            }
            catch (SecretProtectionException) { throw; }
            catch (Exception ex)
            {
                throw new SecretProtectionException("Не удалось расшифровать защищённое значение.", ex);
            }
        }

        private byte[] Tag(ReadOnlySpan<byte> body, SecretPurpose purpose, Guid chatId)
        {
            byte[] data = new byte[body.Length + 1 + 16];
            body.CopyTo(data);
            data[body.Length] = (byte)purpose;
            chatId.ToByteArray().CopyTo(data, body.Length + 1);
            return HMACSHA256.HashData(_macKey, data);
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_encKey);
            CryptographicOperations.ZeroMemory(_macKey);
        }
    }
}
