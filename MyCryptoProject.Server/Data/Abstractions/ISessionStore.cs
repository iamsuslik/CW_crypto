using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Abstractions
{
    public interface ISessionStore
    {
        Task AddAsync(Session session, CancellationToken ct = default);
        Task<Session> FindByTokenHashAsync(byte[] tokenHash, CancellationToken ct = default);
        Task DeleteAsync(Guid sessionId, CancellationToken ct = default);
        Task DeleteExpiredAsync(DateTime nowUtc, CancellationToken ct = default);
    }
}
