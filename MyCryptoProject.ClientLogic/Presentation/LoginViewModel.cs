namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class LoginViewModel : ObservableObject
    {
        private readonly ClientApp _app;
        private string _login = "", _password = "", _status = "";
        private bool _isBusy, _isError;

        public AsyncRelayCommand LoginCommand { get; }
        public AsyncRelayCommand RegisterCommand { get; }
        public RelayCommand CancelCommand { get; }

        public event EventHandler<UserContext> SignedIn;


        public LoginViewModel(ClientApp app, string notice = null)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            if (!string.IsNullOrEmpty(notice)) _status = notice;
            LoginCommand = new AsyncRelayCommand(LoginAsync, () => CanSubmit, app.Dispatcher);
            RegisterCommand = new AsyncRelayCommand(RegisterAsync, () => CanSubmit, app.Dispatcher);
            CancelCommand = new RelayCommand(Cancel, () => IsBusy, app.Dispatcher);
            LoginCommand.Failed += (_, ex) => OnUnexpected(ex);
            RegisterCommand.Failed += (_, ex) => OnUnexpected(ex);
        }

        public string Login
        {
            get => _login;
            set { if (SetProperty(ref _login, value ?? "")) RefreshCommands(); }
        }

        public string Password
        {
            get => _password;
            set { if (SetProperty(ref _password, value ?? "")) RefreshCommands(); }
        }

        public string StatusText { get => _status; private set => SetProperty(ref _status, value ?? ""); }


        public bool IsError { get => _isError; private set => SetProperty(ref _isError, value); }


        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (!SetProperty(ref _isBusy, value)) return;
                OnPropertyChanged(nameof(IsIdle));
                RefreshCommands();
            }
        }


        public bool IsIdle => !IsBusy;

        public bool CanSubmit => !IsBusy && !string.IsNullOrWhiteSpace(Login) && !string.IsNullOrEmpty(Password);


        public string ServerText => _app.ServerAddress.ToString();

        private void RefreshCommands()
        {
            LoginCommand.RaiseCanExecuteChanged();
            RegisterCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanSubmit));
        }

        private void Info(string text) { IsError = false; StatusText = text; }
        private void Fail(string text) { IsError = true; StatusText = text; }

        private async Task LoginAsync(CancellationToken ct)
        {
            IsBusy = true;
            try
            {
                Info("Выполняется вход…");
                SignInResult r = await _app.LoginAsync(Login, Password, ct);
                if (!r.IsOk) { Fail(r.ErrorMessage); return; }
                Password = "";
                Info("");
                SignedIn?.Invoke(this, r.Context);
            }
            catch (OperationCanceledException) { Info("Вход отменён."); }
            finally { IsBusy = false; }
        }

        private async Task RegisterAsync(CancellationToken ct)
        {
            IsBusy = true;
            try
            {
                Info("Выполняется регистрация…");
                var r = await _app.RegisterAsync(Login, Password, ct);
                if (!r.IsOk) { Fail(r.ErrorMessage); return; }
                Info("Аккаунт создан. Теперь нажмите «Войти».");
            }
            catch (OperationCanceledException) { Info("Регистрация отменена."); }
            finally { IsBusy = false; }
        }

        private void Cancel()
        {
            LoginCommand.Cancel();
            RegisterCommand.Cancel();
        }

        private void OnUnexpected(Exception ex)
        {
            IsBusy = false;
            Fail("Непредвиденная ошибка. Подробности записаны в журнал.");
            Failure?.Invoke(this, ex);
        }


        public event EventHandler<Exception> Failure;
    }
}
