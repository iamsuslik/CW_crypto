using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Ef
{
    public sealed class EfContactStore : IContactStore
    {
        private const int SqliteConstraint = 19;

        private readonly AppDbContext _db;
        public EfContactStore(AppDbContext db) => _db = db;

        public async Task<bool> TryAddAsync(Contact contact, CancellationToken ct = default)
        {
            _db.Contacts.Add(contact);
            try
            {
                await _db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: SqliteConstraint })
            {
                return false;
            }
            finally
            {
                _db.Entry(contact).State = EntityState.Detached;
            }
        }

        public Task<Contact> FindAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
            => _db.Contacts.AsNoTracking().FirstOrDefaultAsync(c => c.OwnerId == ownerId && c.ContactUserId == contactUserId, ct);

        public async Task<bool> AcceptAsync(Guid requesterId, Guid accepterId, DateTime nowUtc, CancellationToken ct = default)
        {
            // Обе записи меняются в одной транзакции: либо контакт появляется у обоих, либо ни у кого
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            int rows = await _db.Contacts
                .Where(c => c.OwnerId == requesterId && c.ContactUserId == accepterId && c.Status == ContactStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ContactStatus.Accepted), ct);
            if (rows != 1) return false;

            // Встречная строка: если была встречная заявка — подтверждаем её, иначе создаём
            int back = await _db.Contacts
                .Where(c => c.OwnerId == accepterId && c.ContactUserId == requesterId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ContactStatus.Accepted), ct);
            if (back == 0)
            {
                var mirror = new Contact { OwnerId = accepterId, ContactUserId = requesterId, Status = ContactStatus.Accepted, CreatedAtUtc = nowUtc };
                _db.Contacts.Add(mirror);
                await _db.SaveChangesAsync(ct);
                _db.Entry(mirror).State = EntityState.Detached;
            }
            await tx.CommitAsync(ct);
            return true;
        }

        public async Task<bool> RemovePendingAsync(Guid requesterId, Guid recipientId, CancellationToken ct = default)
            => await _db.Contacts
                   .Where(c => c.OwnerId == requesterId && c.ContactUserId == recipientId && c.Status == ContactStatus.Pending)
                   .ExecuteDeleteAsync(ct) > 0;

        public async Task<bool> RemoveAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
            => await _db.Contacts.Where(c => c.OwnerId == ownerId && c.ContactUserId == contactUserId)
                   .ExecuteDeleteAsync(ct) > 0;

        public Task<bool> ExistsAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
            => _db.Contacts.AsNoTracking().AnyAsync(c => c.OwnerId == ownerId && c.ContactUserId == contactUserId
                                                         && c.Status == ContactStatus.Accepted, ct);

        public async Task<IReadOnlyList<Contact>> ListAsync(Guid ownerId, CancellationToken ct = default)
            => await _db.Contacts.AsNoTracking()
                   .Where(c => c.OwnerId == ownerId)
                   .OrderBy(c => c.CreatedAtUtc)
                   .ToListAsync(ct);

        public async Task<IReadOnlyList<Contact>> ListIncomingAsync(Guid userId, CancellationToken ct = default)
            => await _db.Contacts.AsNoTracking()
                   .Where(c => c.ContactUserId == userId && c.Status == ContactStatus.Pending)
                   .OrderBy(c => c.CreatedAtUtc)
                   .ToListAsync(ct);

        public Task<int> CountAsync(Guid ownerId, CancellationToken ct = default)
            => _db.Contacts.AsNoTracking().CountAsync(c => c.OwnerId == ownerId, ct);
    }

    public sealed class EfChatStore : IChatStore
    {
        private readonly AppDbContext _db;
        public EfChatStore(AppDbContext db) => _db = db;

        public async Task AddAsync(Chat chat, CancellationToken ct = default)
        {
            _db.Chats.Add(chat);
            await _db.SaveChangesAsync(ct);
            _db.Entry(chat).State = EntityState.Detached;
        }

        public Task<Chat> FindByIdAsync(Guid id, CancellationToken ct = default)
            => _db.Chats.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);

        public async Task<IReadOnlyList<Chat>> ListForUserAsync(Guid userId, CancellationToken ct = default)
            => await _db.Chats.AsNoTracking()
                   .Where(c => c.InitiatorId == userId || c.PeerId == userId)
                   .OrderByDescending(c => c.CreatedAtUtc)
                   .ToListAsync(ct);

        public Task<int> CountOpenForUserAsync(Guid userId, CancellationToken ct = default)
            => _db.Chats.AsNoTracking().CountAsync(c =>
                (c.InitiatorId == userId || c.PeerId == userId) && c.State != ChatState.Closed, ct);

        public async Task<bool> TryAcceptAsync(Guid chatId, Guid peerId, byte[] peerPublicKey, CancellationToken ct = default)
        {
            int rows = await _db.Chats
                .Where(c => c.Id == chatId && c.PeerId == peerId && c.State == ChatState.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.State, ChatState.Active)
                    .SetProperty(c => c.PeerPublicKey, peerPublicKey), ct);
            return rows == 1;
        }

        public async Task<bool> TryCloseAsync(Guid chatId, DateTime nowUtc, bool pendingOnly, CancellationToken ct = default)
        {
            var query = _db.Chats.Where(c => c.Id == chatId && c.State != ChatState.Closed);
            if (pendingOnly) query = query.Where(c => c.State == ChatState.Pending);

            int rows = await query.ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, ChatState.Closed)
                .SetProperty(c => c.InitiatorPublicKey, (byte[])null)
                .SetProperty(c => c.PeerPublicKey, (byte[])null)
                .SetProperty(c => c.InitiatorConnected, false)
                .SetProperty(c => c.PeerConnected, false)
                .SetProperty(c => c.ClosedAtUtc, (DateTime?)nowUtc), ct);
            return rows == 1;
        }

        public async Task<bool> TrySetConnectedAsync(Guid chatId, Guid userId, bool connected, CancellationToken ct = default)
        {
            int rows = await _db.Chats
                .Where(c => c.Id == chatId && c.InitiatorId == userId && c.State == ChatState.Active)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.InitiatorConnected, connected), ct);
            if (rows == 1) return true;

            rows = await _db.Chats
                .Where(c => c.Id == chatId && c.PeerId == userId && c.State == ChatState.Active)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.PeerConnected, connected), ct);
            return rows == 1;
        }

        public Task<int> CloseStalePendingAsync(DateTime createdBeforeUtc, DateTime nowUtc, CancellationToken ct = default)
            => _db.Chats
                .Where(c => c.State == ChatState.Pending && c.CreatedAtUtc < createdBeforeUtc)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.State, ChatState.Closed)
                    .SetProperty(c => c.InitiatorPublicKey, (byte[])null)
                    .SetProperty(c => c.PeerPublicKey, (byte[])null)
                    .SetProperty(c => c.InitiatorConnected, false)
                    .SetProperty(c => c.PeerConnected, false)
                    .SetProperty(c => c.ClosedAtUtc, (DateTime?)nowUtc), ct);

        public Task<int> DeleteClosedBeforeAsync(DateTime closedBeforeUtc, CancellationToken ct = default)
            => _db.Chats
                .Where(c => c.State == ChatState.Closed && c.ClosedAtUtc != null && c.ClosedAtUtc < closedBeforeUtc)
                .ExecuteDeleteAsync(ct);
    }
}
