using System;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Context;
using MyCryptoProject.Core.Enums;

namespace MyCryptoProject.Core.Messaging
{
    public static class MessageCrypto
    {
        public static SymmetricCryptoContext CreateContext(
            CipherAlgorithm algorithm, byte[] key, CipherMode mode, PaddingMode padding, CipherParams p)
        {
            if (p == null) throw new ArgumentNullException(nameof(p));
            CipherFactory.CheckKey(key);
            var cipher = CipherFactory.CreateWithoutKey(algorithm); // ключ установит конструктор контекста (один раз)
            p.Validate(mode, cipher.BlockSizeBytes);

            byte[] iv = mode == CipherMode.ECB ? null : p.Iv;
            if (mode == CipherMode.RandomDelta)
                return new SymmetricCryptoContext(cipher, key, mode, padding, iv, new object[] { p.Delta });
            return new SymmetricCryptoContext(cipher, key, mode, padding, iv);
        }
    }
}
