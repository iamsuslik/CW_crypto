using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.InMemory
{
    public sealed class InMemoryUserStore : IUserStore
    {
        private readonly ConcurrentDictionary<string, User> _byKey = new();
        private readonly ConcurrentDictionary<Guid, User> _byId = new();

        public Task<User> FindByLoginKeyAsync(string loginKey, CancellationToken ct = default)
            => Task.FromResult(_byKey.TryGetValue(loginKey, out var u) ? u : null);

        public Task<User> FindByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(_byId.TryGetValue(id, out var u) ? u : null);

        public Task<bool> TryAddAsync(User user, CancellationToken ct = default)
        {
            // TryAdd атомарен
            if (!_byKey.TryAdd(user.LoginKey, user)) return Task.FromResult(false);
            _byId[user.Id] = user;
            return Task.FromResult(true);
        }
    }

    public sealed class InMemorySessionStore : ISessionStore
    {
        private readonly ConcurrentDictionary<string, Session> _byHash = new();
        private readonly ConcurrentDictionary<Guid, string> _hashById = new();

        public Task AddAsync(Session s, CancellationToken ct = default)
        {
            string key = Convert.ToHexString(s.TokenHash);
            _byHash[key] = s;
            _hashById[s.Id] = key;
            return Task.CompletedTask;
        }

        public Task<Session> FindByTokenHashAsync(byte[] tokenHash, CancellationToken ct = default)
            => Task.FromResult(_byHash.TryGetValue(Convert.ToHexString(tokenHash), out var s) ? s : null);

        public Task DeleteAsync(Guid sessionId, CancellationToken ct = default)
        {
            if (_hashById.TryRemove(sessionId, out var key)) _byHash.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task DeleteExpiredAsync(DateTime nowUtc, CancellationToken ct = default)
        {
            foreach (var pair in _byHash)
                if (pair.Value.ExpiresAtUtc <= nowUtc)
                    DeleteAsync(pair.Value.Id, ct);
            return Task.CompletedTask;
        }

        public int Count => _byHash.Count;
    }

    public static class InMemoryPersistenceExtensions
    {
        public static IServiceCollection AddInMemoryPersistence(this IServiceCollection services)
        {
            services.AddSingleton<IUserStore, InMemoryUserStore>();
            services.AddSingleton<InMemorySessionStore>();
            services.AddSingleton<ISessionStore>(sp => sp.GetRequiredService<InMemorySessionStore>());
            services.AddSingleton<IContactStore, InMemoryContactStore>();
            services.AddSingleton<IChatStore, InMemoryChatStore>();
            return services;
        }
    }
}
