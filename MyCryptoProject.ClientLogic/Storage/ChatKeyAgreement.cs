using System.Security.Cryptography;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;

namespace MyCryptoProject.ClientLogic.Storage
{
    public sealed class InitiatorHandshake
    {
        public byte[] PublicKey { get; init; }
        public byte[] PrivateKey { get; init; }
        public void Wipe() => CryptographicOperations.ZeroMemory(PrivateKey);
    }

    public sealed class InviteeHandshake
    {
        public byte[] PublicKey { get; init; }
        public byte[] ChatKey { get; init; }
        public void Wipe() => CryptographicOperations.ZeroMemory(ChatKey);
    }

    public sealed class ChatKeyAgreement
    {
        private readonly ILocalStore _store;
        private readonly KeyStore _keys;

        public ChatKeyAgreement(ILocalStore store, KeyStore keys)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        }

        private static DhGroup Group(string groupId) =>
            groupId == ChatConstants.DhGroupModp2048 ? DhGroup.Modp2048
            : throw new NotSupportedException($"Группа Диффи-Хеллмана '{groupId}' не поддерживается.");

        public static InitiatorHandshake StartInitiator(string groupId = ChatConstants.DhGroupModp2048)
        {
            var dh = new DiffieHellman(Group(groupId));
            return new InitiatorHandshake { PublicKey = dh.GetPublicKeyBytes(), PrivateKey = dh.ExportPrivateKey() };
        }

        public async Task<bool> SaveInitiatorChatAsync(LocalChat chat, InitiatorHandshake handshake, CancellationToken ct = default)
        {
            var row = chat.Clone();
            row.Role = LocalChatRole.Initiator;
            row.MyPublicKey = handshake.PublicKey;
            row.PeerPublicKey = null;
            bool added = await _keys.AddChatWithSecretAsync(row, handshake.PrivateKey, ct).ConfigureAwait(false);
            handshake.Wipe();
            return added;
        }

        public async Task<bool> CompleteInitiatorAsync(Guid chatId, byte[] peerPublicKey, CancellationToken ct = default)
        {
            LocalChat chat = await _store.GetChatAsync(chatId, ct).ConfigureAwait(false);
            if (chat == null || chat.State != LocalChatState.Pending || chat.SecretBlob == null) return false;

            byte[] x = await _keys.LoadDhSecretAsync(chatId, ct).ConfigureAwait(false);
            byte[] shared = null, key = null;
            try
            {
                var dh = DiffieHellman.FromPrivateKey(DhGroup.Modp2048, x);
                shared = dh.ComputeSharedSecret(peerPublicKey);
                key = ChatKeyDerivation.DeriveChatKey(shared, chatId, chat.Algorithm);
                return await _keys.ActivateAsync(chatId, key, peerPublicKey, ct).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(x);
                if (shared != null) CryptographicOperations.ZeroMemory(shared);
                if (key != null) CryptographicOperations.ZeroMemory(key);
            }
        }

        public static InviteeHandshake AcceptInvitation(Guid chatId, CipherAlgorithm algorithm, string groupId, byte[] initiatorPublicKey)
        {
            var dh = new DiffieHellman(Group(groupId));
            byte[] shared = dh.ComputeSharedSecret(initiatorPublicKey);
            try
            {
                return new InviteeHandshake
                {
                    PublicKey = dh.GetPublicKeyBytes(),
                    ChatKey = ChatKeyDerivation.DeriveChatKey(shared, chatId, algorithm)
                };
            }
            finally { CryptographicOperations.ZeroMemory(shared); }
        }

        public async Task<bool> SaveInviteeChatAsync(LocalChat chat, InviteeHandshake handshake, byte[] initiatorPublicKey, CancellationToken ct = default)
        {
            var row = chat.Clone();
            row.Role = LocalChatRole.Invitee;
            row.MyPublicKey = handshake.PublicKey;
            row.PeerPublicKey = initiatorPublicKey;
            bool added = await _keys.AddActiveChatAsync(row, handshake.ChatKey, ct).ConfigureAwait(false);
            handshake.Wipe();
            return added;
        }
    }
}
