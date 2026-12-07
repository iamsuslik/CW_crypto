using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Ef
{
    public sealed class EfUserStore : IUserStore
    {
        private const int SqliteConstraint = 19;

        private readonly AppDbContext _db;
        public EfUserStore(AppDbContext db) => _db = db;

        public Task<User> FindByLoginKeyAsync(string loginKey, CancellationToken ct = default)
            => _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.LoginKey == loginKey, ct);

        public Task<User> FindByIdAsync(Guid id, CancellationToken ct = default)
            => _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);

        public async Task<bool> TryAddAsync(User user, CancellationToken ct = default)
        {
            _db.Users.Add(user);
            try
            {
                await _db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: SqliteConstraint })
            {
                // такой логин уже есть
                _db.Entry(user).State = EntityState.Detached;
                return false;
            }
        }
    }

    public sealed class EfSessionStore : ISessionStore
    {
        private readonly AppDbContext _db;
        public EfSessionStore(AppDbContext db) => _db = db;

        public async Task AddAsync(Session session, CancellationToken ct = default)
        {
            _db.Sessions.Add(session);
            await _db.SaveChangesAsync(ct);
        }

        public Task<Session> FindByTokenHashAsync(byte[] tokenHash, CancellationToken ct = default)
            => _db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.TokenHash == tokenHash, ct);

        public Task DeleteAsync(Guid sessionId, CancellationToken ct = default)
            => _db.Sessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync(ct);

        public Task DeleteExpiredAsync(DateTime nowUtc, CancellationToken ct = default)
            => _db.Sessions.Where(s => s.ExpiresAtUtc <= nowUtc).ExecuteDeleteAsync(ct);
    }
}
