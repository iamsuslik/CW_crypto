using System;
using MyCryptoProject.Core.Context;
using MyCryptoProject.Core.Enums;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class CipherParams
    {
        public const byte CurrentVersion = 1;

        public byte Version { get; }
        public byte[] Iv { get; }
        public byte[] Delta { get; }

        public CipherParams(byte version, byte[] iv, byte[] delta)
        {
            Version = version;
            Iv = iv == null ? Array.Empty<byte>() : (byte[])iv.Clone();
            Delta = delta == null ? Array.Empty<byte>() : (byte[])delta.Clone();
        }

        public static CipherParams Create(CipherMode mode, int blockSize)
        {
            byte[] iv = mode == CipherMode.ECB ? null : SymmetricCryptoContext.GenerateIv(blockSize);
            byte[] delta = mode == CipherMode.RandomDelta ? SymmetricCryptoContext.GenerateDelta(blockSize) : null;
            return new CipherParams(CurrentVersion, iv, delta);
        }

        public void Validate(CipherMode mode, int blockSize)
        {
            if (Version != CurrentVersion)
                throw new MessageFormatException($"Неподдерживаемая версия формата: {Version}.");

            int needIv = mode == CipherMode.ECB ? 0 : blockSize;
            int needDelta = mode == CipherMode.RandomDelta ? blockSize : 0;
            if (Iv.Length != needIv)
                throw new MessageFormatException($"Длина IV должна быть {needIv} байт для режима {mode}, получено {Iv.Length}.");
            if (Delta.Length != needDelta)
                throw new MessageFormatException($"Длина Δ должна быть {needDelta} байт для режима {mode}, получено {Delta.Length}.");
        }

        public bool SameAs(CipherParams other) =>
            other != null && Version == other.Version
            && Iv.AsSpan().SequenceEqual(other.Iv) && Delta.AsSpan().SequenceEqual(other.Delta);
    }
}
