using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;
using MyCryptoProject.Server.Security;

namespace MyCryptoProject.Server.Services
{
    public enum AuthStatus { Ok, InvalidInput, LoginTaken, InvalidCredentials, Throttled }

    public sealed record AuthResult<T>(AuthStatus Status, T Value, string Message)
    {
        public bool IsOk => Status == AuthStatus.Ok;
        public static AuthResult<T> Success(T value) => new(AuthStatus.Ok, value, null);
        public static AuthResult<T> Fail(AuthStatus status, string message) => new(status, default, message);
    }

    public sealed record AuthenticatedUser(Guid UserId, string Login, Guid SessionId);

    public sealed class AuthService
    {
        private const string InvalidCredentialsMessage = "Неверный логин или пароль.";

        private readonly IUserStore _users;
        private readonly ISessionStore _sessions;
        private readonly PasswordHasher _hasher;
        private readonly ILoginThrottle _throttle;
        private readonly TimeProvider _time;
        private readonly AuthOptions _opt;

        public AuthService(IUserStore users, ISessionStore sessions, PasswordHasher hasher,
            ILoginThrottle throttle, TimeProvider time, IOptions<AuthOptions> options)
        {
            _users = users;
            _sessions = sessions;
            _hasher = hasher;
            _throttle = throttle;
            _time = time;
            _opt = options.Value;
        }

        private DateTime Now => _time.GetUtcNow().UtcDateTime;

        // Регистрация

        public async Task<AuthResult<UserInfo>> RegisterAsync(string login, string password, CancellationToken ct = default)
        {
            string error = ValidateLogin(login, out string display) ?? ValidatePassword(password);
            if (error != null)
                return AuthResult<UserInfo>.Fail(AuthStatus.InvalidInput, error);

            var user = new User
            {
                Id = Guid.NewGuid(),
                Login = display,
                LoginKey = display.ToLowerInvariant(),
                PasswordHash = _hasher.Hash(password),
                CreatedAtUtc = Now
            };

            if (!await _users.TryAddAsync(user, ct))
                return AuthResult<UserInfo>.Fail(AuthStatus.LoginTaken, "Этот логин уже занят.");

            return AuthResult<UserInfo>.Success(new UserInfo(user.Id, user.Login));
        }

        // Вход

        public async Task<AuthResult<AuthResponse>> LoginAsync(string login, string password, CancellationToken ct = default)
        {
            string key = ValidateLogin(login, out string display) == null ? display.ToLowerInvariant() : null;

            if (key != null && _throttle.IsBlocked(key))
                return AuthResult<AuthResponse>.Fail(AuthStatus.Throttled,
                    "Слишком много неудачных попыток входа. Повторите позже.");

            User user = key == null ? null : await _users.FindByLoginKeyAsync(key, ct);

            bool passwordOk = _hasher.Verify(password, user?.PasswordHash ?? _hasher.DummyHash);

            if (user == null || !passwordOk)
            {
                if (key != null) _throttle.RegisterFailure(key);
                return AuthResult<AuthResponse>.Fail(AuthStatus.InvalidCredentials, InvalidCredentialsMessage);
            }

            _throttle.Reset(key);

            var (token, tokenHash) = TokenService.Create();
            DateTime now = Now;
            var session = new Session
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                TokenHash = tokenHash,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(_opt.TokenLifetimeMinutes)
            };
            await _sessions.AddAsync(session, ct);
            await _sessions.DeleteExpiredAsync(now, ct);

            return AuthResult<AuthResponse>.Success(new AuthResponse(user.Id, user.Login, token, session.ExpiresAtUtc));
        }

        // Проверка токена и выход

        public async Task<AuthenticatedUser> AuthenticateAsync(string token, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(token) || token.Length > TokenService.MaxTokenLength)
                return null;

            Session session = await _sessions.FindByTokenHashAsync(TokenService.HashToken(token), ct);
            if (session == null) return null;

            if (session.ExpiresAtUtc <= Now)
            {
                await _sessions.DeleteAsync(session.Id, ct);
                return null;
            }

            User user = await _users.FindByIdAsync(session.UserId, ct);
            if (user == null) return null;

            return new AuthenticatedUser(user.Id, user.Login, session.Id);
        }

        public Task LogoutAsync(Guid sessionId, CancellationToken ct = default)
            => _sessions.DeleteAsync(sessionId, ct);

        // Проверка ввода

        private string ValidateLogin(string login, out string display)
        {
            display = login?.Trim();
            if (string.IsNullOrEmpty(display))
                return "Введите логин.";
            if (display.Length < _opt.MinLoginLength || display.Length > _opt.MaxLoginLength)
                return $"Длина логина: от {_opt.MinLoginLength} до {_opt.MaxLoginLength} символов.";
            foreach (char c in display)
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-'))
                    return "Логин может содержать только буквы, цифры и символы _ . -";
            return null;
        }

        private string ValidatePassword(string password)
        {
            if (string.IsNullOrEmpty(password))
                return "Введите пароль.";
            if (password.Length < _opt.MinPasswordLength || password.Length > _opt.MaxPasswordLength)
                return $"Длина пароля: от {_opt.MinPasswordLength} до {_opt.MaxPasswordLength} символов.";
            return null;
        }
    }
}
