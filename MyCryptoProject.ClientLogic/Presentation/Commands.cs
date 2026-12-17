using System.Windows.Input;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class RelayCommand : ICommand
    {
        private readonly Action<object> _execute;
        private readonly Func<object, bool> _canExecute;
        private readonly IUiDispatcher _ui;

        public RelayCommand(Action execute, Func<bool> canExecute = null, IUiDispatcher ui = null)
            : this(execute == null ? null : _ => execute(), canExecute == null ? null : _ => canExecute(), ui) { }

        public RelayCommand(Action<object> execute, Func<object, bool> canExecute = null, IUiDispatcher ui = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
            _ui = ui;
        }

        public event EventHandler CanExecuteChanged;

        public bool CanExecute(object parameter)
        {
            if (_canExecute == null) return true;
            try { return _canExecute(parameter); }
            catch { return false; }
        }

        public void Execute(object parameter)
        {
            if (CanExecute(parameter)) _execute(parameter);
        }


        public void RaiseCanExecuteChanged() => CommandHelper.Raise(this, CanExecuteChanged, _ui);
    }


    public sealed class AsyncRelayCommand : ICommand
    {
        private readonly Func<object, CancellationToken, Task> _execute;
        private readonly Func<object, bool> _canExecute;
        private readonly IUiDispatcher _ui;
        private readonly object _lock = new();
        private CancellationTokenSource _cts;
        private bool _running;

        public AsyncRelayCommand(Func<CancellationToken, Task> execute, Func<bool> canExecute = null, IUiDispatcher ui = null)
            : this(execute == null ? null : (_, ct) => execute(ct), canExecute == null ? null : _ => canExecute(), ui) { }

        public AsyncRelayCommand(Func<object, CancellationToken, Task> execute, Func<object, bool> canExecute = null, IUiDispatcher ui = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
            _ui = ui;
        }

        public event EventHandler CanExecuteChanged;


        public event EventHandler<Exception> Failed;

        public bool IsRunning { get { lock (_lock) return _running; } }

        public bool CanExecute(object parameter)
        {
            if (IsRunning) return false;
            if (_canExecute == null) return true;
            try { return _canExecute(parameter); }
            catch { return false; }
        }


        public async void Execute(object parameter) => await ExecuteAsync(parameter).ConfigureAwait(true);


        public async Task ExecuteAsync(object parameter = null)
        {
            CancellationTokenSource cts;
            lock (_lock)
            {
                if (_running) return;
                bool allowed;
                try { allowed = _canExecute == null || _canExecute(parameter); } catch { allowed = false; }
                if (!allowed) return;
                _running = true;
                cts = _cts = new CancellationTokenSource();
            }
            RaiseCanExecuteChanged();
            try
            {
                await _execute(parameter, cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) { /* отмена пользователем: не ошибка */ }
            catch (Exception ex)
            {
                try { Failed?.Invoke(this, ex); } catch { /* обработчик ошибки сам не должен ронять программу */ }
            }
            finally
            {
                lock (_lock) { _running = false; _cts = null; cts.Dispose(); }
                RaiseCanExecuteChanged();
            }
        }


        public void Cancel()
        {
            lock (_lock) { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } }
        }

        public void RaiseCanExecuteChanged() => CommandHelper.Raise(this, CanExecuteChanged, _ui);
    }

    internal static class CommandHelper
    {
        public static void Raise(object sender, EventHandler handler, IUiDispatcher ui)
        {
            if (handler == null) return;
            void Do() { try { handler(sender, EventArgs.Empty); } catch { } }
            if (ui == null) Do(); else ui.Post(Do);
        }
    }
}
