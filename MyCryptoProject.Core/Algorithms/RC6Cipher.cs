using System;
using System.Buffers.Binary;
using System.Numerics;
using MyCryptoProject.Core.Interfaces;

namespace MyCryptoProject.Core.Algorithms
{
    public class RC6Cipher : ISymmetricCipher
    {
        public int BlockSizeBytes => 16; // 128 бит = 16 байт
        private uint[] _S = new uint[44]; // Массив ключей (44 слова)

        public void SetKey(byte[] key)
        {
            // P32 = 0xB7E15163, Q32 = 0x9E3779B9
            uint P = 0xB7E15163;
            uint Q = 0x9E3779B9;


            int c = Math.Max(1, (key.Length + 3) / 4);
            uint[] L = new uint[c];
            for (int k = key.Length - 1; k >= 0; k--)
                L[k / 4] = (L[k / 4] << 8) + key[k];

            _S[0] = P;
            for (int i = 1; i < 44; i++)
                _S[i] = _S[i - 1] + Q;

            int n = 3 * Math.Max(c, 44);
            uint A = 0, B = 0;
            int i_idx = 0, j_idx = 0;

            for (int k = 0; k < n; k++)
            {
                _S[i_idx] = BitOperations.RotateLeft(_S[i_idx] + A + B, 3);
                A = _S[i_idx];
                i_idx = (i_idx + 1) % 44;

                L[j_idx] = BitOperations.RotateLeft(L[j_idx] + A + B, (int)(A + B));
                B = L[j_idx];
                j_idx = (j_idx + 1) % c;
            }
        }

        public byte[] EncryptBlock(byte[] block)
        {
            if (block.Length != 16)
                throw new ArgumentException("RC6 block size must be 16 bytes.");

            // 1. Превращаем 16 байт в 4 слова по 32 бита (Little Endian)
            uint A = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0));
            uint B = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(4));
            uint C = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(8));
            uint D = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(12));

            // 2. Начальное отбеливание (Pre-whitening)
            B += _S[0];
            D += _S[1];

            // 3. 20 раундов шифрования
            for (int i = 1; i <= 20; i++)
            {
                // Вычисляем функции t и u
                // t = (B * (2B + 1)) <<< 5
                uint t = BitOperations.RotateLeft(B * (2 * B + 1), 5);
                // u = (D * (2D + 1)) <<< 5
                uint u = BitOperations.RotateLeft(D * (2 * D + 1), 5);

                // Обновление A и C
                // A = ((A ^ t) <<< u) + S[2*i]
                A = BitOperations.RotateLeft(A ^ t, (int)(u & 31)) + _S[2 * i];
                // C = ((C ^ u) <<< t) + S[2*i + 1]
                C = BitOperations.RotateLeft(C ^ u, (int)(t & 31)) + _S[2 * i + 1];

                // Циклическая перестановка (A, B, C, D) -> (B, C, D, A)
                uint temp = A;
                A = B;
                B = C;
                C = D;
                D = temp;
            }

            // 4. Финишное отбеливание (Post-whitening)
            A += _S[42];
            C += _S[43];

            // 5. Собираем всё обратно в байты
            byte[] result = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), A);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), B);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), C);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), D);

            return result;
        }

        public byte[] DecryptBlock(byte[] block)
        {
            if (block.Length != 16)
                throw new ArgumentException("RC6 block size must be 16 bytes.");
            uint A = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0));
            uint B = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(4));
            uint C = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(8));
            uint D = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(12));

            // 1. Обратное финишное отбеливание (вычитаем S[43] и S[42])
            C -= _S[43];
            A -= _S[42];

            // 2. 20 раундов в обратном порядке
            for (int i = 20; i >= 1; i--)
            {
                // Сначала возвращаем регистры на место (обратная перестановка)
                // (A, B, C, D) = (D, A, B, C)
                uint temp = D;
                D = C;
                C = B;
                B = A;
                A = temp;

                // Вычисляем t и u как при шифровании
                uint t = BitOperations.RotateLeft(B * (2 * B + 1), 5);
                uint u = BitOperations.RotateLeft(D * (2 * D + 1), 5);

                // Обратные операции:
                // C = (C - S[2i + 1]) >>> t  ^ u
                C = BitOperations.RotateRight(C - _S[2 * i + 1], (int)(t & 31)) ^ u;
                // A = (A - S[2i]) >>> u      ^ t
                A = BitOperations.RotateRight(A - _S[2 * i], (int)(u & 31)) ^ t;
            }

            // 3. Обратное начальное отбеливание
            D -= _S[1];
            B -= _S[0];

            // 4. Сборка массива
            byte[] result = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), A);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), B);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), C);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), D);

            return result;
        }
    }
}
