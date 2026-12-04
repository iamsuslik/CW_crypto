using System;
using System.Security.Cryptography;
using MyCryptoProject.Core.Enums;
using AppPaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

namespace MyCryptoProject.Core.Padding
{
    public static class PaddingService
    {
        public static byte[] AddPadding(byte[] input, int blockSize, AppPaddingMode mode)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (blockSize < 1 || blockSize > 255)
                throw new ArgumentOutOfRangeException(nameof(blockSize), "Размер блока должен быть в диапазоне 1..255.");

            int rem = input.Length % blockSize;

            if (mode == AppPaddingMode.Zeros && rem == 0)
                return (byte[])input.Clone();

            int padLen = blockSize - rem;
            byte[] padded = new byte[input.Length + padLen];
            Buffer.BlockCopy(input, 0, padded, 0, input.Length);

            switch (mode)
            {
                case AppPaddingMode.Zeros:
                    break;
                case AppPaddingMode.PKCS7:
                    for (int i = input.Length; i < padded.Length; i++)
                        padded[i] = (byte)padLen;
                    break;
                case AppPaddingMode.AnsiX923:
                    padded[padded.Length - 1] = (byte)padLen;
                    break;
                case AppPaddingMode.Iso10126:
                    if (padLen > 1)
                    {
                        byte[] rnd = new byte[padLen - 1];
                        RandomNumberGenerator.Fill(rnd);
                        Buffer.BlockCopy(rnd, 0, padded, input.Length, padLen - 1);
                    }
                    padded[padded.Length - 1] = (byte)padLen;
                    break;
                default:
                    throw new NotSupportedException($"Режим набивки {mode} не поддерживается.");
            }
            return padded;
        }

        public static byte[] RemovePadding(byte[] input, int blockSize, AppPaddingMode mode)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (blockSize < 1 || blockSize > 255)
                throw new ArgumentOutOfRangeException(nameof(blockSize));
            if (input.Length == 0) return input;
            if (input.Length % blockSize != 0)
                throw new CryptographicException("Длина данных не кратна размеру блока.");

            int padLen;
            switch (mode)
            {
                case AppPaddingMode.Zeros:
                    padLen = 0;
                    while (padLen < blockSize - 1 && padLen < input.Length
                           && input[input.Length - 1 - padLen] == 0)
                        padLen++;
                    break;

                case AppPaddingMode.PKCS7:
                    padLen = input[input.Length - 1];
                    CheckRange(padLen, blockSize, input.Length);
                    for (int i = input.Length - padLen; i < input.Length; i++)
                        if (input[i] != padLen)
                            throw new CryptographicException("Некорректная набивка PKCS7.");
                    break;

                case AppPaddingMode.AnsiX923:
                    padLen = input[input.Length - 1];
                    CheckRange(padLen, blockSize, input.Length);
                    for (int i = input.Length - padLen; i < input.Length - 1; i++)
                        if (input[i] != 0)
                            throw new CryptographicException("Некорректная набивка ANSI X.923.");
                    break;

                case AppPaddingMode.Iso10126:
                    padLen = input[input.Length - 1];
                    CheckRange(padLen, blockSize, input.Length);
                    break;

                default:
                    throw new NotSupportedException($"Режим набивки {mode} не поддерживается.");
            }

            byte[] result = new byte[input.Length - padLen];
            Buffer.BlockCopy(input, 0, result, 0, result.Length);
            return result;
        }

        private static void CheckRange(int padLen, int blockSize, int total)
        {
            if (padLen < 1 || padLen > blockSize || padLen > total)
                throw new CryptographicException("Некорректная длина набивки (неверный ключ, IV или режим?).");
        }
    }
}
