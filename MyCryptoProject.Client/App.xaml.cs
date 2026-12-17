using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Presentation;
using MyCryptoProject.ClientLogic.Storage;

namespace MyCryptoProject.Client
{
    /// <summary>
    /// Каркас приложения: создаёт ClientApp, показывает окно входа, после входа главное окно, после выхода снова окно входа.
    /// Здесь же глобальные «сетки безопасности»: любая необработанная ошибка пишется в журнал и не завершает программу.
    /// Всё содержательное находится в ClientLogic (ViewModel, службы), здесь только окна.
    /// </summary>
    public partial class App : Application
    {
        private FileLog _log;
        private ClientApp _client;
        private LoginWindow _loginWindow;
        private LoginViewModel _loginViewModel;
        private MainWindow _mainWindow;
        private MainViewModel _mainViewModel;
        private bool _switching;   // идёт смена окон: закрытие старого окна не должно завершать программу
        private bool _exiting;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            _log = new FileLog(Path.Combine(UserDataPaths.DefaultRoot, "logs", "client.log"));
            InstallErrorHandlers();

            try
            {
                var options = new ClientAppOptions { ServerAddress = ClientSettings.LoadServerUri(_log) };
                // Контекст потока интерфейса задаём явно: так события служб гарантированно возвращаются в этот поток.
                var ui = new SynchronizationContextDispatcher(new DispatcherSynchronizationContext(Dispatcher));
                _client = new ClientApp(options, ui);
                _client.SignedOut += OnSignedOut;
            }
            catch (Exception ex)
            {
                _log.Error("Запуск приложения", ex);
                MessageBox.Show("Не удалось запустить приложение:\n" + ex.Message, "Секретный чат", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }

            _log.Info("Приложение запущено, сервер " + _client.ServerAddress);
            ShowLogin(null);
        }

        // ------------------------------------------------------------------ смена окон

        private void ShowLogin(string notice)
        {
            var vm = new LoginViewModel(_client, notice);
            vm.Failure += (_, ex) => _log.Error("Экран входа", ex);
            vm.SignedIn += (_, context) => OnSignedIn(context);
            var window = new LoginWindow(vm);
            window.Closed += (_, _) =>
            {
                if (_switching || _exiting || _client.Current != null) return;
                vm.CancelCommand.Execute(null);          // закрыли окно во время входа: прерываем запрос
                _ = ExitAsync();
            };
            _loginViewModel = vm;
            _loginWindow = window;
            window.Show();
        }

        private void OnSignedIn(UserContext context)
        {
            _switching = true;
            try
            {
                _mainViewModel = new MainViewModel(_client, context, new WpfDialogService(() => _mainWindow));
                _mainViewModel.Chats.Failure += (_, ex) => _log.Error("Список чатов", ex);
                _mainViewModel.LogoutCommand.Failed += (_, ex) => _log.Error("Выход", ex);
                var window = new MainWindow(_mainViewModel);
                // Закрытие крестиком / Alt+F4: если идёт шифрование, отправка или приём, спрашиваем подтверждение.
                // При смене окон (выход из учётной записи) вопрос уже был задан в LogoutCommand, второй раз не спрашиваем.
                window.Closing += (_, e) =>
                {
                    if (_switching || _exiting) return;
                    if (_mainViewModel != null && !_mainViewModel.ConfirmLeave("закрыть программу")) e.Cancel = true;
                };
                window.Closed += (_, _) => { if (!_switching && !_exiting) _ = ExitAsync(); };
                _mainWindow = window;
                window.Show();
                _loginWindow?.Close();
                _loginWindow = null;
                _loginViewModel = null;
            }
            catch (Exception ex)
            {
                _log.Error("Открытие главного окна", ex);
                throw;
            }
            finally { _switching = false; }
        }

        /// <summary>Сеанс закончился (кнопка «Выйти» или сервер перестал принимать токен): возвращаемся к окну входа.</summary>
        private void OnSignedOut(object sender, SessionEndedEventArgs e)
        {
            if (_exiting) return;
            _switching = true;
            try
            {
                string notice = e.Reason == SessionEndReason.Expired ? "Сеанс завершён. Войдите снова." : null;
                _mainViewModel?.Dispose();
                _mainViewModel = null;
                MainWindow old = _mainWindow;
                _mainWindow = null;
                ShowLogin(notice);          // сначала новое окно, потом закрываем старое: приложение ни на миг не остаётся без окон
                old?.Close();
            }
            finally { _switching = false; }
        }

        private async Task ExitAsync()
        {
            if (_exiting) return;
            _exiting = true;
            try { await _client.DisposeAsync(); }
            catch (Exception ex) { _log.Error("Завершение", ex); }
            _log.Info("Приложение закрыто");
            Shutdown();
        }

        // ------------------------------------------------------------------ глобальные обработчики ошибок

        private void InstallErrorHandlers()
        {
            DispatcherUnhandledException += (_, e) =>
            {
                _log.Error("Необработанная ошибка интерфейса", e.Exception);
                e.Handled = true;      // программа продолжает работать
                MessageBox.Show("Произошла непредвиденная ошибка. Программа продолжает работу.\nПодробности записаны в журнал:\n" + _log.Path,
                    "Секретный чат", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) => _log.Error("Необработанная ошибка", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                _log.Error("Необработанная ошибка фоновой задачи", e.Exception);
                e.SetObserved();
            };
        }
    }
}
