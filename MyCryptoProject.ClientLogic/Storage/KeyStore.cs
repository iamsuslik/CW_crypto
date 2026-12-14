using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MyCryptoProject.ClientLogic.Storage
{
    public sealed class KeyStore : IDisposable
    {
        public const string MetaSalt = "kdf.salt";
        public const string MetaIterations = "kdf.iterations";
        public const string MetaCheck = "kdf.check";

        private readonly ILocalStore _store;
        private readonly PasswordKeyProtector _protector;

        private KeyStore(ILocalStore store, PasswordKeyProtector protector)
        {
            _store = store;
            _protector = protector;
        }


        public static async Task<KeyStore> OpenAsync(ILocalStore store, string password,
            int iterations = PasswordKdf.DefaultIterations, CancellationToken ct = default)
        {
            if (store == null) throw new ArgumentNullException(nameof(store));
            if (string.IsNullOrEmpty(password)) throw new ArgumentException("Пароль пуст.", nameof(password));
            await store.InitializeAsync(ct).ConfigureAwait(false);

            byte[] check = await store.GetMetaAsync(MetaCheck, ct).ConfigureAwait(false);
            byte[] master;
            if (check == null)
            {
                if (iterations < PasswordKdf.MinIterations || iterations > PasswordKdf.MaxIterations)
                    throw new ArgumentOutOfRangeException(nameof(iterations));
                byte[] salt = PasswordKdf.NewSalt();
                master = PasswordKdf.DeriveMasterKey(password, salt, iterations);
                byte[] iterBytes = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(iterBytes, iterations);
                await store.SetMetaAsync(MetaSalt, salt, ct).ConfigureAwait(false);
                await store.SetMetaAsync(MetaIterations, iterBytes, ct).ConfigureAwait(false);
                await store.SetMetaAsync(MetaCheck, PasswordKdf.MakeCheck(master), ct).ConfigureAwait(false);
            }
            else
            {
                byte[] salt = await store.GetMetaAsync(MetaSalt, ct).ConfigureAwait(false);
                byte[] iterBytes = await store.GetMetaAsync(MetaIterations, ct).ConfigureAwait(false);
                if (salt == null || salt.Length != PasswordKdf.SaltLength || iterBytes == null || iterBytes.Length != 4 || check.Length != 32)
                    throw new LocalStoreException("Служебные данные защиты ключей повреждены.");
                int stored = BinaryPrimitives.ReadInt32BigEndian(iterBytes);
                if (stored < PasswordKdf.MinIterations || stored > PasswordKdf.MaxIterations)
                    throw new LocalStoreException("Служебные данные защиты ключей повреждены.");

                master = PasswordKdf.DeriveMasterKey(password, salt, stored);
                if (!CryptographicOperations.FixedTimeEquals(PasswordKdf.MakeCheck(master), check))
                {
                    CryptographicOperations.ZeroMemory(master);
                    throw new WrongLocalPasswordException();
                }
            }

            var protector = new PasswordKeyProtector(master);
            CryptographicOperations.ZeroMemory(master);
            return new KeyStore(store, protector);
        }

        public Task<bool> AddChatWithSecretAsync(LocalChat chat, byte[] dhPrivate, CancellationToken ct = default)
        {
            if (chat == null) throw new ArgumentNullException(nameof(chat));
            var row = chat.Clone();
            row.State = LocalChatState.Pending;
            row.KeyBlob = null;
            row.SecretBlob = _protector.Protect(SecretPurpose.DhPrivate, row.ChatId, dhPrivate);
            return _store.AddChatAsync(row, ct);
        }

        public Task<bool> AddActiveChatAsync(LocalChat chat, byte[] chatKey, CancellationToken ct = default)
        {
            if (chat == null) throw new ArgumentNullException(nameof(chat));
            var row = chat.Clone();
            row.State = LocalChatState.Active;
            row.SecretBlob = null;
            row.KeyBlob = _protector.Protect(SecretPurpose.ChatKey, row.ChatId, chatKey);
            return _store.AddChatAsync(row, ct);
        }

        public async Task<byte[]> LoadDhSecretAsync(Guid chatId, CancellationToken ct = default)
        {
            LocalChat c = await _store.GetChatAsync(chatId, ct).ConfigureAwait(false);
            return c?.SecretBlob == null ? null : _protector.Unprotect(SecretPurpose.DhPrivate, chatId, c.SecretBlob);
        }

        public async Task<byte[]> LoadChatKeyAsync(Guid chatId, CancellationToken ct = default)
        {
            LocalChat c = await _store.GetChatAsync(chatId, ct).ConfigureAwait(false);
            return c?.KeyBlob == null ? null : _protector.Unprotect(SecretPurpose.ChatKey, chatId, c.KeyBlob);
        }

        public Task<bool> ActivateAsync(Guid chatId, byte[] chatKey, byte[] peerPublicKey, CancellationToken ct = default) =>
            _store.ActivateChatAsync(chatId, _protector.Protect(SecretPurpose.ChatKey, chatId, chatKey), peerPublicKey, ct);


        public Task<int> CloseChatAsync(Guid chatId, DateTime closedAtUtc, string reason, CancellationToken ct = default) =>
            _store.CloseChatAsync(chatId, closedAtUtc, reason, ct);

        public void Dispose() => _protector.Dispose();
    }
}
