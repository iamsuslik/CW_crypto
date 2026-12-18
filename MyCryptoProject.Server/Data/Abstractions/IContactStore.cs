using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Abstractions
{
    // Доступ к контактам и заявкам в контакты. Логика (лимиты, проверки) находится в ContactService
    public interface IContactStore
    {
        // Добавляет строку (контакт или заявку). Возвращает false, если такая пара уже есть 
        Task<bool> TryAddAsync(Contact contact, CancellationToken ct = default);

        // Возвращает строку (ownerId -> contactUserId) в любом состоянии или null
        Task<Contact> FindAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default);

        Task<bool> AcceptAsync(Guid requesterId, Guid accepterId, DateTime nowUtc, CancellationToken ct = default);

        // Удаляет ожидающую заявку requesterId -> recipientId. false, если её не было
        Task<bool> RemovePendingAsync(Guid requesterId, Guid recipientId, CancellationToken ct = default);

        // Удаляет строку (в любом состоянии). false, если её не было
        Task<bool> RemoveAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default);

        // true, если contactUserId — подтверждённый контакт ownerId
        Task<bool> ExistsAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default);

        // Строки, где ownerId — владелец
        Task<IReadOnlyList<Contact>> ListAsync(Guid ownerId, CancellationToken ct = default);

        // Входящие заявки: ожидающие строки, адресованные userId
        Task<IReadOnlyList<Contact>> ListIncomingAsync(Guid userId, CancellationToken ct = default);

        // Число строк владельца (контакты + исходящие заявки) для лимита
        Task<int> CountAsync(Guid ownerId, CancellationToken ct = default);
    }
}
