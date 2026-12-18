using System;
using System.Collections.Generic;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Interfaces;

namespace MyCryptoProject.Core.Algorithms
{
    public static class CipherFactory
    {
        private static readonly int[] KeyLengths = { 16, 24, 32 };

        public const int ChatKeyLength = 32;

        public static IReadOnlyList<CipherAlgorithm> Supported { get; } =
            new[] { CipherAlgorithm.RC6, CipherAlgorithm.Twofish };

        public static IReadOnlyList<int> AllowedKeyLengths => KeyLengths;

        public static bool IsValidKeyLength(int length) => Array.IndexOf(KeyLengths, length) >= 0;

        public static int GetBlockSize(CipherAlgorithm algorithm)
        {
            switch (algorithm)
            {
                case CipherAlgorithm.RC6:
                case CipherAlgorithm.Twofish:
                    return 16;
                default:
                    throw new NotSupportedException($"Алгоритм {algorithm} не поддерживается.");
            }
        }
    
        public static ISymmetricCipher Create(CipherAlgorithm algorithm, byte[] key)
        {
            CheckKey(key);
            ISymmetricCipher cipher = CreateWithoutKey(algorithm);
            cipher.SetKey(key);
            return cipher;
        }

        public static ISymmetricCipher CreateWithoutKey(CipherAlgorithm algorithm)
        {
            switch (algorithm)
            {
                case CipherAlgorithm.RC6: return new RC6Cipher();
                case CipherAlgorithm.Twofish: return new TwofishCipher();
                default: throw new NotSupportedException($"Алгоритм {algorithm} не поддерживается.");
            }
        }

        public static void CheckKey(byte[] key)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (!IsValidKeyLength(key.Length))
                throw new ArgumentException(
                    $"Длина ключа должна быть 16, 24 или 32 байта, получено {key.Length}.", nameof(key));
        }

        public static CipherAlgorithm Parse(string name)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            foreach (var a in Supported)
                if (string.Equals(a.ToString(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return a;
            throw new ArgumentException($"Неизвестный алгоритм \"{name}\".", nameof(name));
        }

        public static string ToName(CipherAlgorithm algorithm)
        {
            GetBlockSize(algorithm);
            return algorithm.ToString();
        }
    }
}
