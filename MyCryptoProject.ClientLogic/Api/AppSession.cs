using MyCryptoProject.Contracts.Auth;

namespace MyCryptoProject.ClientLogic.Api
{
    public enum SessionEndReason
    {
        LoggedOut,

        Expired
    }

    public sealed class SessionEndedEventArgs : EventArgs
    {
        public SessionEndReason Reason { get; }
        public SessionEndedEventArgs(SessionEndReason reason) { Reason = reason; }
    }

    public sealed class AppSession
    {
        private readonly object _gate = new();
        private readonly TimeProvider _time;
        private string _token;
        private Guid _userId;
        private string _login;
        private DateTime _expiresAtUtc;

        public AppSession(TimeProvider time = null) { _time = time ?? TimeProvider.System; }

        public event EventHandler<SessionEndedEventArgs> Ended;

        public string Token
        {
            get { lock (_gate) return IsAliveUnsafe() ? _token : null; }
        }

        public bool IsAuthenticated => Token != null;
        public Guid UserId { get { lock (_gate) return _userId; } }
        public string Login { get { lock (_gate) return _login; } }
        public DateTime ExpiresAtUtc { get { lock (_gate) return _expiresAtUtc; } }

        private bool IsAliveUnsafe() => _token != null && _time.GetUtcNow().UtcDateTime < _expiresAtUtc;

        public void Start(AuthResponse response)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            if (string.IsNullOrEmpty(response.Token)) throw new ArgumentException("Сервер не вернул токен.", nameof(response));
            lock (_gate)
            {
                _token = response.Token;
                _userId = response.UserId;
                _login = response.Login;
                _expiresAtUtc = response.ExpiresAtUtc;
            }
        }

        public bool End(SessionEndReason reason)
        {
            lock (_gate)
            {
                if (_token == null) return false;
                _token = null;
                _userId = Guid.Empty;
                _login = null;
                _expiresAtUtc = default;
            }
            Ended?.Invoke(this, new SessionEndedEventArgs(reason));
            return true;
        }
    }
}
