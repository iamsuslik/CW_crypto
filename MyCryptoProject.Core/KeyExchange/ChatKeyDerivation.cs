using System;
using System.Text;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;

namespace MyCryptoProject.Core.KeyExchange
{
    // Вывод ключа чата из общего секрета Диффи-Хеллмана
    public static class ChatKeyDerivation
    {
        public static byte[] DeriveChatKey(byte[] sharedSecret, Guid chatId, CipherAlgorithm algorithm)
        {
            if (sharedSecret == null) throw new ArgumentNullException(nameof(sharedSecret));
            if (sharedSecret.Length == 0) throw new ArgumentException("Общий секрет пуст.", nameof(sharedSecret));
            if (chatId == Guid.Empty) throw new ArgumentException("Идентификатор чата не задан.", nameof(chatId));

            string name = CipherFactory.ToName(algorithm);
            byte[] info = Encoding.UTF8.GetBytes(chatId.ToString("D") + "|" + name);
            return DiffieHellman.DeriveKey(sharedSecret, CipherFactory.ChatKeyLength, info);
        }
    }
}
