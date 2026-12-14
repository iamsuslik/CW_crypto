namespace MyCryptoProject.ClientLogic.Storage
{
    public interface ILocalStore
    {
        Task InitializeAsync(CancellationToken ct = default);

        Task<byte[]> GetMetaAsync(string name, CancellationToken ct = default);
        Task SetMetaAsync(string name, byte[] value, CancellationToken ct = default);

        Task<bool> AddChatAsync(LocalChat chat, CancellationToken ct = default);
        Task<LocalChat> GetChatAsync(Guid chatId, CancellationToken ct = default);
        Task<IReadOnlyList<LocalChat>> GetChatsAsync(CancellationToken ct = default);

        Task<bool> ActivateChatAsync(Guid chatId, byte[] keyBlob, byte[] peerPublicKey, CancellationToken ct = default);

        Task<int> CloseChatAsync(Guid chatId, DateTime closedAtUtc, string reason, CancellationToken ct = default);

        Task<bool> DeleteChatAsync(Guid chatId, CancellationToken ct = default);


        Task<bool> AddMessageAsync(LocalMessage message, CancellationToken ct = default);
        Task<LocalMessage> GetMessageAsync(Guid messageId, CancellationToken ct = default);
        Task<IReadOnlyList<LocalMessage>> GetMessagesAsync(Guid chatId, CancellationToken ct = default);
        Task<IReadOnlyList<LocalMessage>> GetMessagesByStatusAsync(IReadOnlyCollection<MessageStatus> statuses, CancellationToken ct = default);
        Task<bool> UpdateMessageAsync(LocalMessage message, CancellationToken ct = default);
        Task<int> MarkMessagesAsync(IReadOnlyCollection<MessageStatus> from, MessageStatus to, string error, CancellationToken ct = default);
    }
}
