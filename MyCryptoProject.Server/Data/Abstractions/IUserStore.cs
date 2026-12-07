using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Abstractions
{
    public interface IUserStore
    {
        Task<User> FindByLoginKeyAsync(string loginKey, CancellationToken ct = default);
        Task<User> FindByIdAsync(Guid id, CancellationToken ct = default);
        Task<bool> TryAddAsync(User user, CancellationToken ct = default);
    }
}
