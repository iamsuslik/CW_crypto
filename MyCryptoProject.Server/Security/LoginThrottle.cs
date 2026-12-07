using Microsoft.Extensions.Options;

namespace MyCryptoProject.Server.Security
{
    public interface ILoginThrottle
    {
        bool IsBlocked(string loginKey);
        void RegisterFailure(string loginKey);
        void Reset(string loginKey);
    }

    public sealed class LoginThrottle : ILoginThrottle
    {
        private sealed class Entry
        {
            public int Failures;
            public DateTime WindowStartUtc;
            public DateTime BlockedUntilUtc;   // default = не заблокирован
        }

        private const int PurgeThreshold = 10_000;

        private readonly Dictionary<string, Entry> _map = new();
        private readonly object _lock = new();
        private readonly TimeProvider _time;
        private readonly int _maxFailures;
        private readonly TimeSpan _window;
        private readonly TimeSpan _lockout;

        public LoginThrottle(IOptions<AuthOptions> options, TimeProvider time)
        {
            var o = options.Value;
            _time = time;
            _maxFailures = o.MaxFailedLogins;
            _window = TimeSpan.FromMinutes(o.FailedLoginWindowMinutes);
            _lockout = TimeSpan.FromMinutes(o.LockoutMinutes);
        }

        private DateTime Now => _time.GetUtcNow().UtcDateTime;

        public bool IsBlocked(string loginKey)
        {
            lock (_lock)
            {
                if (!_map.TryGetValue(loginKey, out var e)) return false;
                DateTime now = Now;
                if (e.BlockedUntilUtc > now) return true;

                // блокировка закончилась или окно подсчёта истекло - забываем историю
                if (e.BlockedUntilUtc != default || now - e.WindowStartUtc > _window)
                    _map.Remove(loginKey);
                return false;
            }
        }

        public void RegisterFailure(string loginKey)
        {
            lock (_lock)
            {
                DateTime now = Now;
                if (!_map.TryGetValue(loginKey, out var e) || now - e.WindowStartUtc > _window)
                {
                    e = new Entry { WindowStartUtc = now };
                    _map[loginKey] = e;
                }

                e.Failures++;
                if (e.Failures >= _maxFailures)
                    e.BlockedUntilUtc = now + _lockout;

                if (_map.Count > PurgeThreshold) Purge(now);
            }
        }

        public void Reset(string loginKey)
        {
            lock (_lock) _map.Remove(loginKey);
        }

        // чтобы словарь не рос бесконечно от случайных логинов
        private void Purge(DateTime now)
        {
            foreach (var key in _map.Where(p => p.Value.BlockedUntilUtc <= now && now - p.Value.WindowStartUtc > _window)
                                    .Select(p => p.Key).ToList())
                _map.Remove(key);
        }
    }
}
