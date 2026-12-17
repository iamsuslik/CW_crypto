using MyCryptoProject.ClientLogic.Realtime;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class MainViewModel : ObservableObject, IDisposable
    {
        private readonly ClientApp _app;
        private readonly UserContext _ctx;
        private string _connectionText;
        private bool _isOnline;
        private string _statusText = "";
        private readonly IDialogService _dialogs;
        private volatile bool _disposed;

        public AsyncRelayCommand LogoutCommand { get; }


        public ChatsViewModel Chats { get; }

        public MainViewModel(ClientApp app, UserContext context, IDialogService dialogs = null)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            _ctx = context ?? throw new ArgumentNullException(nameof(context));
            _dialogs = dialogs ?? new NullDialogService();
            
            _ctx.Realtime.StateChanged += OnStateChanged;
            Apply(_ctx.Realtime.State);
            LogoutCommand = new AsyncRelayCommand(ct => LogoutAsync(), null, app.Dispatcher);
            LogoutCommand.Failed += (_, _) => StatusText = "Не удалось выйти. Закройте окно, чтобы завершить работу.";
            Chats = new ChatsViewModel(app, context, dialogs, TimeSpan.FromSeconds(4));
            _ = Chats.LoadAsync();
        }


        public bool HasActiveWork => Chats.HasActiveWork;


        public bool ConfirmLeave(string action)
        {
            if (!HasActiveWork) return true;
            return _dialogs.Confirm($"Сейчас идёт работа ({Chats.ActiveWorkText}). Если вы решите {action}, она будет прервана. Продолжить?", "Прервать работу?");
        }

        private async Task LogoutAsync()
        {
            if (!ConfirmLeave("выйти")) return;
            await _app.LogoutAsync();
        }

        public string UserLogin => _ctx.Login;
        public string Title => "Секретный чат — " + _ctx.Login;


        public string ConnectionText { get => _connectionText; private set => SetProperty(ref _connectionText, value); }

        public bool IsOnline { get => _isOnline; private set => SetProperty(ref _isOnline, value); }

        public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value ?? ""); }

        public static string Describe(RealtimeState state) => state switch
        {
            RealtimeState.Connected => "Онлайн",
            RealtimeState.Connecting => "Подключение…",
            RealtimeState.Reconnecting => "Переподключение…",
            _ => "Не в сети"
        };

        private void Apply(RealtimeState state)
        {
            ConnectionText = Describe(state);
            IsOnline = state == RealtimeState.Connected;
        }

        private void OnStateChanged(object sender, RealtimeState state)
        {
            _app.Dispatcher.Post(() => { if (!_disposed) Apply(_ctx.Realtime.State); });
        }

        public void Dispose()
        {
            _disposed = true;
            _ctx.Realtime.StateChanged -= OnStateChanged;
            Chats.Dispose();
        }
    }
}
