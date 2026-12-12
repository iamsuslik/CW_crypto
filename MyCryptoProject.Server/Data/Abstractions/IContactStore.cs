using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Abstractions
{
    /// <summary>Доступ к спискам контактов. Логика (лимиты, проверки) находится в ContactService.</summary>
    public interface IContactStore
    {
        /// <summary>Добавляет контакт. Возвращает false, если такая пара уже есть (в том числе при гонке двух запросов).</summary>
        Task<bool> TryAddAsync(Contact contact, CancellationToken ct = default);

        /// <summary>Удаляет контакт. Возвращает false, если такого контакта не было.</summary>
        Task<bool> RemoveAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default);

        Task<bool> ExistsAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default);

        Task<IReadOnlyList<Contact>> ListAsync(Guid ownerId, CancellationToken ct = default);

        Task<int> CountAsync(Guid ownerId, CancellationToken ct = default);
    }
}
