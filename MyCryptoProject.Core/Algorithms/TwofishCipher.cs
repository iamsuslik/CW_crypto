using System;
using System.Buffers.Binary;
using System.Numerics;
using MyCryptoProject.Core.Interfaces;

namespace MyCryptoProject.Core.Algorithms
{
    public class TwofishCipher : ISymmetricCipher
    {
        public int BlockSizeBytes => 16;

        private static readonly byte[,] MDS_Matrix = {
            { 0x01, 0xEF, 0x5B, 0x5B },
            { 0x5B, 0xEF, 0xEF, 0x01 },
            { 0xEF, 0x5B, 0x01, 0xEF },
            { 0xEF, 0x01, 0xEF, 0x5B }
        };

        private static readonly byte[,] RS_Matrix = {
            { 0x01, 0xA4, 0x55, 0x87, 0x5A, 0x58, 0xDB, 0x9E },
            { 0xA4, 0x56, 0x82, 0xF3, 0x1E, 0xC6, 0x68, 0xE5 },
            { 0x02, 0xA1, 0xFC, 0xC1, 0x47, 0xAE, 0x3D, 0x19 },
            { 0xA4, 0x55, 0x87, 0x5A, 0x58, 0xDB, 0x9E, 0x03 }
        };

        // Фиксированные 4-битные S-блоки для q0 и q1
        private static readonly byte[] q0_t0 = { 0x8, 0x1, 0x7, 0xD, 0x6, 0xF, 0x3, 0x2, 0x0, 0xB, 0x5, 0x9, 0xE, 0xC, 0xA, 0x4 };
        private static readonly byte[] q0_t1 = { 0xE, 0xC, 0xB, 0x8, 0x1, 0x2, 0x3, 0x5, 0xF, 0x4, 0xA, 0x6, 0x7, 0x0, 0x9, 0xD };
        private static readonly byte[] q0_t2 = { 0xB, 0xA, 0x5, 0xE, 0x6, 0xD, 0x9, 0x0, 0xC, 0x8, 0xF, 0x3, 0x2, 0x4, 0x7, 0x1 };
        private static readonly byte[] q0_t3 = { 0xD, 0x7, 0xF, 0x4, 0x1, 0x2, 0x6, 0xE, 0x9, 0xB, 0x3, 0x0, 0x8, 0x5, 0xC, 0xA };

        private static readonly byte[] q1_t0 = { 0x2, 0x8, 0xB, 0xD, 0xF, 0x7, 0x6, 0xE, 0x3, 0x1, 0x9, 0x4, 0x0, 0xA, 0xC, 0x5 };
        private static readonly byte[] q1_t1 = { 0x1, 0xE, 0x2, 0xB, 0x4, 0xC, 0x3, 0x7, 0x6, 0xD, 0xA, 0x5, 0xF, 0x9, 0x0, 0x8 };
        private static readonly byte[] q1_t2 = { 0x4, 0xC, 0x7, 0x5, 0x1, 0x6, 0x9, 0xA, 0x0, 0xE, 0xD, 0x8, 0x2, 0xB, 0x3, 0xF };
        private static readonly byte[] q1_t3 = { 0xB, 0x9, 0x5, 0x1, 0xC, 0x3, 0xD, 0xE, 0x6, 0x4, 0x7, 0xF, 0x2, 0x0, 0x8, 0xA };

        private uint[] _subKeys = new uint[40];
        private byte[,] _sBoxes = new byte[4, 256]; // 4 ключезависимых S-блока по 256 байт

        private const byte MDS_POLY = 0x69; // 0x169
        private const byte RS_POLY = 0x4D; // 0x14D

        private static byte Ror4(byte x, int n) => (byte)(((x >> n) | (x << (4 - n))) & 0x0F);

        private byte Q(int perm, byte x)
        {
            byte a0 = (byte)(x >> 4), b0 = (byte)(x & 0x0F);
            byte a1 = (byte)(a0 ^ b0);
            byte b1 = (byte)((a0 ^ Ror4(b0, 1) ^ ((a0 << 3) & 0x0F)) & 0x0F);

            byte a2 = perm == 0 ? q0_t0[a1] : q1_t0[a1];
            byte b2 = perm == 0 ? q0_t1[b1] : q1_t1[b1];

            byte a3 = (byte)(a2 ^ b2);
            byte b3 = (byte)((a2 ^ Ror4(b2, 1) ^ ((a2 << 3) & 0x0F)) & 0x0F);

            byte a4 = perm == 0 ? q0_t2[a3] : q1_t2[a3];
            byte b4 = perm == 0 ? q0_t3[b3] : q1_t3[b3];
            return (byte)((b4 << 4) | a4);
        }

        // какие q применяются на каждом слое (для байта j)
        private static readonly int[] P4 = { 1, 0, 0, 1 };
        private static readonly int[] P3 = { 1, 1, 0, 0 };
        private static readonly int[][] P2 = { new[] { 0, 0, 1 }, new[] { 1, 0, 0 }, new[] { 0, 1, 1 }, new[] { 1, 1, 0 } };

        // L = список 32-битных слов, k = 2,3,4 (128/192/256 бит)
        private byte HByte(int j, byte x, uint[] L, int k)
        {
            int sh = 8 * j;
            if (k == 4) x = (byte)(Q(P4[j], x) ^ (byte)(L[3] >> sh));
            if (k >= 3) x = (byte)(Q(P3[j], x) ^ (byte)(L[2] >> sh));
            x = (byte)(Q(P2[j][0], x) ^ (byte)(L[1] >> sh));
            x = (byte)(Q(P2[j][1], x) ^ (byte)(L[0] >> sh));
            return Q(P2[j][2], x);
        }

        private uint h(uint x, uint[] L, int k)
        {
            byte[] y = new byte[4];
            for (int j = 0; j < 4; j++) y[j] = HByte(j, (byte)(x >> (8 * j)), L, k);
            return ApplyMDS(y);
        }

        public void SetKey(byte[] key)
        {
            int n = key.Length <= 16 ? 16 : key.Length <= 24 ? 24 : 32;
            if (key.Length > 32) throw new ArgumentException("Ключ Twofish: до 32 байт");
            byte[] pk = new byte[n];
            Array.Copy(key, pk, key.Length);

            int k = n / 8;                       // 2, 3 или 4
            uint[] Me = new uint[k], Mo = new uint[k];
            for (int i = 0; i < k; i++)
            {
                Me[i] = BinaryPrimitives.ReadUInt32LittleEndian(pk.AsSpan(8 * i));
                Mo[i] = BinaryPrimitives.ReadUInt32LittleEndian(pk.AsSpan(8 * i + 4));
            }

            // RS: s_i для i = 0..k-1, затем список L = (s_{k-1}, ..., s_0)
            uint[] Sl = new uint[k];
            for (int i = 0; i < k; i++)
            {
                byte[] s = new byte[4];
                for (int r = 0; r < 4; r++)
                {
                    byte sum = 0;
                    for (int c = 0; c < 8; c++)
                        sum ^= GfMult(pk[8 * i + c], RS_Matrix[r, c], RS_POLY);
                    s[r] = sum;
                }
                Sl[k - 1 - i] = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(0));
            }

            const uint rho = 0x01010101;
            for (int i = 0; i < 20; i++)
            {
                uint A = h((uint)(2 * i) * rho, Me, k);
                uint B = BitOperations.RotateLeft(h((uint)(2 * i + 1) * rho, Mo, k), 8);
                _subKeys[2 * i] = A + B;
                _subKeys[2 * i + 1] = BitOperations.RotateLeft(A + 2 * B, 9);
            }

            for (int j = 0; j < 4; j++)
                for (int x = 0; x < 256; x++)
                    _sBoxes[j, x] = HByte(j, (byte)x, Sl, k);
        }

        private uint ApplyMDS(byte[] y)
        {
            byte[] z = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                z[i] = 0;
                for (int j = 0; j < 4; j++)
                {
                    z[i] ^= GfMult(y[j], MDS_Matrix[i, j], MDS_POLY);
                }
            }
            return (uint)(z[0] | (z[1] << 8) | (z[2] << 16) | (z[3] << 24));
        }

        // Функция g (4 S-бока + MDS)
        private uint G(uint word)
        {
            byte b0 = (byte)(word);
            byte b1 = (byte)(word >> 8);
            byte b2 = (byte)(word >> 16);
            byte b3 = (byte)(word >> 24);

            byte y0 = _sBoxes[0, b0];
            byte y1 = _sBoxes[1, b1];
            byte y2 = _sBoxes[2, b2];
            byte y3 = _sBoxes[3, b3];

            byte[] y = { y0, y1, y2, y3 };
            return ApplyMDS(y);
        }

        // Функция F
        private uint[] F_Func(uint r0, uint r1, int round)
        {
            uint t0 = G(r0);
            uint t1 = G(BitOperations.RotateLeft(r1, 8));

            // PHT смешивание + подключи раунда
            uint f0 = (t0 + t1 + _subKeys[2 * round + 8]) & 0xFFFFFFFF;
            uint f1 = (t0 + 2 * t1 + _subKeys[2 * round + 9]) & 0xFFFFFFFF;

            return new uint[] { f0, f1 };
        }

        public byte[] EncryptBlock(byte[] block)
        {
            // Input Whitening
            uint x0 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0)) ^ _subKeys[0];
            uint x1 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(4)) ^ _subKeys[1];
            uint x2 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(8)) ^ _subKeys[2];
            uint x3 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(12)) ^ _subKeys[3];

            // 16 раундов
            for (int r = 0; r < 16; r++)
            {
                uint[] f = F_Func(x0, x1, r);

                // Сеть Фейстеля + однобитные сдвиги
                uint nextX2 = BitOperations.RotateRight(x2 ^ f[0], 1);
                uint nextX3 = BitOperations.RotateLeft(x3, 1) ^ f[1];

                // Свап
                x2 = x0;
                x3 = x1;
                x0 = nextX2;
                x1 = nextX3;
            }

            // Undo last swap (меняем местами перед выходом)
            uint c0 = x2 ^ _subKeys[4];
            uint c1 = x3 ^ _subKeys[5];
            uint c2 = x0 ^ _subKeys[6];
            uint c3 = x1 ^ _subKeys[7];

            byte[] result = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), c0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), c1);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), c2);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), c3);
            return result;
        }

        public byte[] DecryptBlock(byte[] block)
        {
            uint c0 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0)) ^ _subKeys[4];
            uint c1 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(4)) ^ _subKeys[5];
            uint c2 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(8)) ^ _subKeys[6];
            uint c3 = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(12)) ^ _subKeys[7];

            uint x2 = c0;
            uint x3 = c1;
            uint x0 = c2;
            uint x1 = c3;

            for (int r = 15; r >= 0; r--)
            {
                uint prevX0 = x2;
                uint prevX1 = x3;

                uint[] f = F_Func(prevX0, prevX1, r);

                uint prevX3 = BitOperations.RotateRight(x1 ^ f[1], 1);
                uint prevX2 = BitOperations.RotateLeft(x0, 1) ^ f[0];

                x0 = prevX0;
                x1 = prevX1;
                x2 = prevX2;
                x3 = prevX3;
            }

            uint p0 = x0 ^ _subKeys[0];
            uint p1 = x1 ^ _subKeys[1];
            uint p2 = x2 ^ _subKeys[2];
            uint p3 = x3 ^ _subKeys[3];

            byte[] result = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), p0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), p1);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), p2);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), p3);
            return result;
        }

        // Умножение в поле Галуа GF(2^8) с настраиваемым примитивным полиномом
        private static byte GfMult(byte a, byte b, byte poly)
        {
            byte res = 0;
            for (int i = 0; i < 8; i++)
            {
                if ((b & 1) != 0) res ^= a;
                bool hiBitSet = (a & 0x80) != 0;
                a <<= 1;
                if (hiBitSet) a ^= poly;
                b >>= 1;
            }
            return res;
        }
    }
}
