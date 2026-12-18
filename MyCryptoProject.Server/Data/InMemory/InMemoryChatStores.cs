using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.InMemory
{
    public sealed class InMemoryContactStore : IContactStore
    {
        private readonly object _lock = new();
        private readonly Dictionary<(Guid, Guid), Contact> _items = new();

        private static Contact Copy(Contact c) => new()
        {
            OwnerId = c.OwnerId, ContactUserId = c.ContactUserId, Status = c.Status, CreatedAtUtc = c.CreatedAtUtc
        };

        public Task<bool> TryAddAsync(Contact contact, CancellationToken ct = default)
        {
            lock (_lock)
                return Task.FromResult(_items.TryAdd((contact.OwnerId, contact.ContactUserId), Copy(contact)));
        }

        public Task<Contact> FindAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
        {
            lock (_lock)
                return Task.FromResult(_items.TryGetValue((ownerId, contactUserId), out var c) ? Copy(c) : null);
        }

        public Task<bool> AcceptAsync(Guid requesterId, Guid accepterId, DateTime nowUtc, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (!_items.TryGetValue((requesterId, accepterId), out var req) || req.Status != ContactStatus.Pending)
                    return Task.FromResult(false);
                req.Status = ContactStatus.Accepted;
                if (_items.TryGetValue((accepterId, requesterId), out var back))
                    back.Status = ContactStatus.Accepted;
                else
                    _items[(accepterId, requesterId)] = new Contact
                    {
                        OwnerId = accepterId, ContactUserId = requesterId, Status = ContactStatus.Accepted, CreatedAtUtc = nowUtc
                    };
                return Task.FromResult(true);
            }
        }

        public Task<bool> RemovePendingAsync(Guid requesterId, Guid recipientId, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (!_items.TryGetValue((requesterId, recipientId), out var c) || c.Status != ContactStatus.Pending)
                    return Task.FromResult(false);
                return Task.FromResult(_items.Remove((requesterId, recipientId)));
            }
        }

        public Task<bool> RemoveAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
        {
            lock (_lock) return Task.FromResult(_items.Remove((ownerId, contactUserId)));
        }

        public Task<bool> ExistsAsync(Guid ownerId, Guid contactUserId, CancellationToken ct = default)
        {
            lock (_lock)
                return Task.FromResult(_items.TryGetValue((ownerId, contactUserId), out var c) && c.Status == ContactStatus.Accepted);
        }

        public Task<IReadOnlyList<Contact>> ListAsync(Guid ownerId, CancellationToken ct = default)
        {
            lock (_lock)
            {
                IReadOnlyList<Contact> list = _items.Values
                    .Where(c => c.OwnerId == ownerId)
                    .OrderBy(c => c.CreatedAtUtc)
                    .Select(Copy)
                    .ToList();
                return Task.FromResult(list);
            }
        }

        public Task<IReadOnlyList<Contact>> ListIncomingAsync(Guid userId, CancellationToken ct = default)
        {
            lock (_lock)
            {
                IReadOnlyList<Contact> list = _items.Values
                    .Where(c => c.ContactUserId == userId && c.Status == ContactStatus.Pending)
                    .OrderBy(c => c.CreatedAtUtc)
                    .Select(Copy)
                    .ToList();
                return Task.FromResult(list);
            }
        }

        public Task<int> CountAsync(Guid ownerId, CancellationToken ct = default)
        {
            lock (_lock) return Task.FromResult(_items.Values.Count(c => c.OwnerId == ownerId));
        }
    }


    public sealed class InMemoryChatStore : IChatStore
    {
        private readonly object _lock = new();
        private readonly Dictionary<Guid, Chat> _items = new();

        private static void CloseInPlace(Chat c, DateTime nowUtc)
        {
            c.State = ChatState.Closed;
            c.InitiatorPublicKey = null;
            c.PeerPublicKey = null;
            c.InitiatorConnected = false;
            c.PeerConnected = false;
            c.ClosedAtUtc = nowUtc;
        }

        public Task AddAsync(Chat chat, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (!_items.TryAdd(chat.Id, chat.Clone()))
                    throw new InvalidOperationException("Чат с таким идентификатором уже существует.");
            }
            return Task.CompletedTask;
        }

        public Task<Chat> FindByIdAsync(Guid id, CancellationToken ct = default)
        {
            lock (_lock) return Task.FromResult(_items.TryGetValue(id, out var c) ? c.Clone() : null);
        }

        public Task<IReadOnlyList<Chat>> ListForUserAsync(Guid userId, CancellationToken ct = default)
        {
            lock (_lock)
            {
                IReadOnlyList<Chat> list = _items.Values
                    .Where(c => c.InitiatorId == userId || c.PeerId == userId)
                    .OrderByDescending(c => c.CreatedAtUtc)
                    .Select(c => c.Clone())
                    .ToList();
                return Task.FromResult(list);
            }
        }

        public Task<int> CountOpenForUserAsync(Guid userId, CancellationToken ct = default)
        {
            lock (_lock)
                return Task.FromResult(_items.Values.Count(c =>
                    (c.InitiatorId == userId || c.PeerId == userId) && c.State != ChatState.Closed));
        }

        public Task<bool> TryAcceptAsync(Guid chatId, Guid peerId, byte[] peerPublicKey, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (!_items.TryGetValue(chatId, out var c) || c.State != ChatState.Pending || c.PeerId != peerId)
                    return Task.FromResult(false);
                c.State = ChatState.Active;
                c.PeerPublicKey = (byte[])peerPublicKey.Clone();
                return Task.FromResult(true);
            }
        }

        public Task<bool> TryCloseAsync(Guid chatId, DateTime nowUtc, bool pendingOnly, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (!_items.TryGetValue(chatId, out var c) || c.State == ChatState.Closed)
                    return Task.FromResult(false);
                if (pendingOnly && c.State != ChatState.Pending)
                    return Task.FromResult(false);
                CloseInPlace(c, nowUtc);
                return Task.FromResult(true);
            }
        }

        public Task<bool> TrySetConnectedAsync(Guid chatId, Guid userId, bool connected, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (!_items.TryGetValue(chatId, out var c) || c.State != ChatState.Active)
                    return Task.FromResult(false);
                if (userId == c.InitiatorId) c.InitiatorConnected = connected;
                else if (userId == c.PeerId) c.PeerConnected = connected;
                else return Task.FromResult(false);
                return Task.FromResult(true);
            }
        }

        public Task<int> CloseStalePendingAsync(DateTime createdBeforeUtc, DateTime nowUtc, CancellationToken ct = default)
        {
            lock (_lock)
            {
                int n = 0;
                foreach (var c in _items.Values)
                    if (c.State == ChatState.Pending && c.CreatedAtUtc < createdBeforeUtc)
                    {
                        CloseInPlace(c, nowUtc);
                        n++;
                    }
                return Task.FromResult(n);
            }
        }

        public Task<int> DeleteClosedBeforeAsync(DateTime closedBeforeUtc, CancellationToken ct = default)
        {
            lock (_lock)
            {
                var old = _items.Values
                    .Where(c => c.State == ChatState.Closed && c.ClosedAtUtc.HasValue && c.ClosedAtUtc.Value < closedBeforeUtc)
                    .Select(c => c.Id)
                    .ToList();
                foreach (var id in old) _items.Remove(id);
                return Task.FromResult(old.Count);
            }
        }
    }
}
