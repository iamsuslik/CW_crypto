using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Chats;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Realtime;
using MyCryptoProject.ClientLogic.Storage;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public static class ClientAppCodes
    {
        public const string InvalidInput = "invalid_input";
        public const string WrongLocalPassword = "wrong_local_password";
        public const string LocalError = "local_error";
        public const string Disposed = "disposed";
    }

    public sealed class ClientAppOptions
    {
        public Uri ServerAddress { get; set; }
        
        public string DataRoot { get; set; } = UserDataPaths.DefaultRoot;
        public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(60);
        
        public Func<UserDataPaths, ILocalStore> StoreFactory { get; set; } = p => new LocalDb(p.DbPath);
        
        public Func<HttpMessageHandler> HttpHandlerFactory { get; set; }
        public int KdfIterations { get; set; } = PasswordKdf.DefaultIterations;
        public MessagingOptions Messaging { get; set; } = new();
        public ChatServiceOptions Chats { get; set; } = new();
        public RealtimeOptions Realtime { get; set; } = new();
        
        public TimeSpan PurgeInterval { get; set; } = TimeSpan.FromMinutes(2);

        public void Validate()
        {
            if (ServerAddress == null) throw new InvalidOperationException("Не задан адрес сервера.");
            if (string.IsNullOrWhiteSpace(DataRoot)) throw new InvalidOperationException("Не задана папка данных.");
            if (HttpTimeout <= TimeSpan.Zero || PurgeInterval <= TimeSpan.Zero) throw new InvalidOperationException("Интервалы должны быть положительными.");
            if (StoreFactory == null) throw new InvalidOperationException("Не задан способ создания базы.");
            Messaging?.Validate();
            Chats?.Validate();
            Realtime?.Validate();
        }
    }


    public sealed class SignInResult : MessagingResult
    {
        public UserContext Context { get; init; }
        public static SignInResult Ok(UserContext context) => new() { Context = context };
        public static SignInResult Fail(string code, string message) => new() { ErrorCode = code, ErrorMessage = message };
    }



    public sealed class ClientApp : IAsyncDisposable
    {
        private readonly ClientAppOptions _opt;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly HttpClient _http;
        private UserContext _current;
        private bool _disposed;

        public AppSession Session { get; }
        public ApiClient Api { get; }
        public IUiDispatcher Dispatcher { get; }
        public Uri ServerAddress => _opt.ServerAddress;


        public event EventHandler<SessionEndedEventArgs> SignedOut;

        public ClientApp(ClientAppOptions options, IUiDispatcher dispatcher, AppSession session = null)
        {
            _opt = options ?? throw new ArgumentNullException(nameof(options));
            _opt.Validate();
            Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            Session = session ?? new AppSession();
            HttpMessageHandler handler = _opt.HttpHandlerFactory?.Invoke() ?? new HttpClientHandler();
            _http = new HttpClient(handler) { BaseAddress = _opt.ServerAddress, Timeout = _opt.HttpTimeout };
            Api = new ApiClient(_http, Session);
            Session.Ended += OnSessionEnded;
        }


        public UserContext Current => Volatile.Read(ref _current);

        public async Task<MessagingResult> RegisterAsync(string login, string password, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
                return new MessagingResult { ErrorCode = ClientAppCodes.InvalidInput, ErrorMessage = "Введите логин и пароль." };
            var r = await Api.RegisterAsync(login.Trim(), password, ct).ConfigureAwait(false);
            return r.IsOk ? new MessagingResult() : new MessagingResult { ErrorCode = r.Error.Code, ErrorMessage = ChatService.Text(r.Error) };
        }

        public async Task<SignInResult> LoginAsync(string login, string password, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
                return SignInResult.Fail(ClientAppCodes.InvalidInput, "Введите логин и пароль.");

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_disposed) return SignInResult.Fail(ClientAppCodes.Disposed, "Приложение закрывается.");
                if (Current != null) await SignOutCoreAsync().ConfigureAwait(false);

                var login1 = await Api.LoginAsync(login.Trim(), password, ct).ConfigureAwait(false);
                if (!login1.IsOk) return SignInResult.Fail(login1.Error.Code, ChatService.Text(login1.Error));

                UserContext ctx;
                try
                {
                    ctx = await BuildAsync(password, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await Api.LogoutAsync(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (WrongLocalPasswordException)
                {
                    await Api.LogoutAsync(CancellationToken.None).ConfigureAwait(false);
                    return SignInResult.Fail(ClientAppCodes.WrongLocalPassword,
                        "Локальные данные этого пользователя защищены другим паролем. Войти нельзя.");
                }
                catch (Exception ex)
                {
                    await Api.LogoutAsync(CancellationToken.None).ConfigureAwait(false);
                    return SignInResult.Fail(ClientAppCodes.LocalError, "Не удалось открыть локальные данные: " + ex.Message);
                }

                Volatile.Write(ref _current, ctx);
                if (!Session.IsAuthenticated)
                {
                    await FinishAsync(ctx, SessionEndReason.Expired).ConfigureAwait(false);
                    return SignInResult.Fail(ApiCodes.Unauthorized, "Сеанс завершён: войдите снова.");
                }
                return SignInResult.Ok(ctx);
            }
            finally { _gate.Release(); }
        }

        private async Task<UserContext> BuildAsync(string password, CancellationToken ct)
        {
            var paths = new UserDataPaths(_opt.DataRoot, Session.UserId);
            paths.EnsureCreated();
            ILocalStore store = _opt.StoreFactory(paths);
            KeyStore keys = null; ReceivePipeline receive = null; ChatService chats = null; RealtimeClient realtime = null;
            try
            {
                keys = await KeyStore.OpenAsync(store, password, _opt.KdfIterations, ct).ConfigureAwait(false);
                var send = new SendPipeline(store, keys, Api, paths, _opt.Messaging);
                receive = new ReceivePipeline(store, keys, paths, _opt.Messaging);
                await send.RecoverAsync(ct).ConfigureAwait(false);
                await receive.StartAsync(ct).ConfigureAwait(false);
                chats = new ChatService(Api, store, keys, Session, receive, _opt.Chats);
                realtime = new RealtimeClient(_opt.ServerAddress, Session, receive, _opt.Realtime);
                var ctx = new UserContext(Session.UserId, Session.Login, paths, store, keys, send, receive, chats, realtime);
                ctx.Start(_opt.PurgeInterval);
                return ctx;
            }
            catch
            {
                if (realtime != null) { try { await realtime.DisposeAsync().ConfigureAwait(false); } catch { } }
                try { chats?.Dispose(); } catch { }
                if (receive != null) { try { await receive.DisposeAsync().ConfigureAwait(false); } catch { } }
                try { keys?.Dispose(); } catch { }
                try { (store as IDisposable)?.Dispose(); } catch { }
                throw;
            }
        }


        public async Task LogoutAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try { await SignOutCoreAsync().ConfigureAwait(false); }
            finally { _gate.Release(); }
        }

        private async Task SignOutCoreAsync()
        {
            UserContext ctx = Current;
            await Api.LogoutAsync(CancellationToken.None).ConfigureAwait(false);
            if (ctx != null) await FinishAsync(ctx, SessionEndReason.LoggedOut).ConfigureAwait(false);
        }

        private void OnSessionEnded(object sender, SessionEndedEventArgs e)
        {
            UserContext ctx = Current;
            if (ctx == null) return;
            _ = Task.Run(() => FinishAsync(ctx, e.Reason));
        }


        private async Task FinishAsync(UserContext ctx, SessionEndReason reason)
        {
            await ctx.ShutdownAsync().ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _current, null, ctx) != ctx) return;
            try { Dispatcher.Post(() => SignedOut?.Invoke(this, new SessionEndedEventArgs(reason))); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                _disposed = true;
                try { await SignOutCoreAsync().ConfigureAwait(false); } catch { }
                Session.Ended -= OnSessionEnded;
                _http.Dispose();
            }
            finally { _gate.Release(); }
        }
    }
}
