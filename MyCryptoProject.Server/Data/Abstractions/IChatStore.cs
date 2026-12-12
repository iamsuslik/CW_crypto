using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Abstractions
{
    /// <summary>
    /// Доступ к чатам. Все изменения состояния сделаны как «условное обновление одной командой»
    /// (compare-and-set): условие и запись выполняются атомарно, поэтому при двух одновременных запросах
    /// (например, два раза «принять») успех получит ровно один, а второй увидит false.
    /// Правила (кто имеет право, какие значения допустимы) проверяет ChatService; хранилище отвечает только за атомарность.
    /// </summary>
    public interface IChatStore
    {
        Task AddAsync(Chat chat, CancellationToken ct = default);

        /// <summary>Возвращает копию записи или null.</summary>
        Task<Chat> FindByIdAsync(Guid id, CancellationToken ct = default);

        /// <summary>Все чаты пользователя (где он инициатор или собеседник), новые первыми.</summary>
        Task<IReadOnlyList<Chat>> ListForUserAsync(Guid userId, CancellationToken ct = default);

        /// <summary>Сколько у пользователя чатов в состояниях Pending и Active.</summary>
        Task<int> CountOpenForUserAsync(Guid userId, CancellationToken ct = default);

        /// <summary>
        /// Pending → Active и запись B, если чат сейчас Pending и собеседник именно peerId.
        /// Возвращает false, если условие не выполнилось (уже принят, закрыт, чужой).
        /// </summary>
        Task<bool> TryAcceptAsync(Guid chatId, Guid peerId, byte[] peerPublicKey, CancellationToken ct = default);

        /// <summary>
        /// → Closed: стирает A и B, сбрасывает признаки подключения, ставит время закрытия.
        /// pendingOnly = true: закрыть только если чат ещё Pending (для «отклонить»).
        /// Возвращает false, если чат уже закрыт (или не Pending при pendingOnly).
        /// </summary>
        Task<bool> TryCloseAsync(Guid chatId, DateTime nowUtc, bool pendingOnly, CancellationToken ct = default);

        /// <summary>Выставляет признак подключения участника, только если чат Active. false, если условие не выполнилось.</summary>
        Task<bool> TrySetConnectedAsync(Guid chatId, Guid userId, bool connected, CancellationToken ct = default);

        /// <summary>Закрывает приглашения (Pending), созданные раньше указанного момента. Возвращает число закрытых.</summary>
        Task<int> CloseStalePendingAsync(DateTime createdBeforeUtc, DateTime nowUtc, CancellationToken ct = default);

        /// <summary>Удаляет записи закрытых чатов, закрытых раньше указанного момента.</summary>
        Task<int> DeleteClosedBeforeAsync(DateTime closedBeforeUtc, CancellationToken ct = default);
    }
}
