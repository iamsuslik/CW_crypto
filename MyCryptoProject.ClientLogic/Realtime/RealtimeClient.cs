using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.Contracts.Fragments;

namespace MyCryptoProject.ClientLogic.Realtime
{
    public enum RealtimeState { Disconnected, Connecting, Connected, Reconnecting }

    public sealed class RealtimeOptions
    {

        public TimeSpan[] RetryDelays { get; set; } =
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)
        };
        public int IngressCapacity { get; set; } = 256;

        public int MaxBufferBytes { get; set; } = 4 * 1024 * 1024;

        public void Validate()
        {
            if (RetryDelays == null || RetryDelays.Length == 0 || RetryDelays.Any(d => d < TimeSpan.Zero))
                throw new InvalidOperationException("Нужна хотя бы одна неотрицательная пауза повтора.");
            if (IngressCapacity < 1 || MaxBufferBytes < 1024 * 1024) throw new InvalidOperationException("Неверные размеры очередей.");
        }
    }


    public sealed class RealtimeClient : IAsyncDisposable
    {
        private readonly Uri _hubUri;
        private readonly AppSession _session;
        private readonly RealtimeOptions _opt;
        private readonly FragmentIngress _ingress;
        private readonly object _lock = new();

        private HubConnection _connection;
        private CancellationTokenSource _cts;
        private Task _connectTask;
        private RealtimeState _state = RealtimeState.Disconnected;
        private bool _started, _stopping, _disposed;
        private TaskCompletionSource _stopDone;

        public event EventHandler<RealtimeState> StateChanged;

        public RealtimeClient(Uri baseAddress, AppSession session, IFragmentHandler handler, RealtimeOptions options = null)
        {
            if (baseAddress == null) throw new ArgumentNullException(nameof(baseAddress));
            _session = session ?? throw new ArgumentNullException(nameof(session));
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _opt = options ?? new RealtimeOptions();
            _opt.Validate();
            _hubUri = new Uri(baseAddress, FragmentHub.Path);
            _ingress = new FragmentIngress(handler, AcknowledgeAsync, _opt.IngressCapacity);
            _session.Ended += OnSessionEnded;
        }

        public RealtimeState State { get { lock (_lock) return _state; } }
        public FragmentIngress Ingress => _ingress;


        public void Start()
        {
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(RealtimeClient));
                if (_started) return;
                _started = true; _stopping = false;
                _cts = new CancellationTokenSource();
                _ingress.Start();
                CancellationToken token = _cts.Token;
                _connectTask = Task.Run(() => ConnectLoopAsync(token));
            }
        }

        private async Task ConnectLoopAsync(CancellationToken ct)
        {
            int attempt = 0;
            while (!ct.IsCancellationRequested)
            {
                string token = _session.Token;
                if (token == null)
                {
                    SetState(RealtimeState.Disconnected);
                    if (!await DelayAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false)) return;
                    continue;
                }

                SetState(attempt == 0 ? RealtimeState.Connecting : RealtimeState.Reconnecting);
                HubConnection connection = Build(token);
                try
                {
                    await connection.StartAsync(ct).ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (_stopping) { _ = connection.DisposeAsync(); return; }
                        _connection = connection;
                    }
                    SetState(RealtimeState.Connected);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await SafeDisposeAsync(connection).ConfigureAwait(false);
                    return;
                }
                catch (Exception)
                {
                    await SafeDisposeAsync(connection).ConfigureAwait(false);
                    TimeSpan pause = _opt.RetryDelays[Math.Min(attempt, _opt.RetryDelays.Length - 1)];
                    attempt++;
                    if (!await DelayAsync(pause, ct).ConfigureAwait(false)) return;
                }
            }
        }

        private HubConnection Build(string token)
        {
            HubConnection connection = new HubConnectionBuilder()
                .WithUrl(_hubUri, o =>
                {
                    o.Headers["Authorization"] = "Bearer " + token;
                    o.Transports = HttpTransportType.WebSockets;
                    o.SkipNegotiation = true;
                    o.ApplicationMaxBufferSize = _opt.MaxBufferBytes;
                    o.TransportMaxBufferSize = _opt.MaxBufferBytes;
                })
                .WithAutomaticReconnect(new DelayPolicy(_opt.RetryDelays))
                .Build();

            connection.On<FragmentPush>(FragmentHub.ReceiveFragment, push => { _ingress.Enqueue(push); });
            connection.Reconnecting += _ => { SetState(RealtimeState.Reconnecting); return Task.CompletedTask; };
            connection.Reconnected += _ => { SetState(RealtimeState.Connected); return Task.CompletedTask; };
            connection.Closed += _ =>
            {
                SetState(RealtimeState.Disconnected);
                RestartIfNeeded();
                return Task.CompletedTask;
            };
            return connection;
        }


        private void RestartIfNeeded()
        {
            lock (_lock)
            {
                if (_stopping || _disposed || !_started) return;
                if (_connectTask != null && !_connectTask.IsCompleted) return;
                HubConnection old = _connection;
                _connection = null;
                if (old != null) _ = SafeDisposeAsync(old);
                CancellationToken token = _cts.Token;
                _connectTask = Task.Run(() => ConnectLoopAsync(token));
            }
        }

        private async Task AcknowledgeAsync(Guid deliveryId, CancellationToken ct)
        {
            HubConnection connection;
            lock (_lock) connection = _connection;
            if (connection == null || connection.State != HubConnectionState.Connected)
                throw new InvalidOperationException("Нет соединения: подтверждение не отправлено, сервер доставит фрагмент снова.");
            await connection.InvokeAsync(FragmentHub.AckFragment, deliveryId, ct).ConfigureAwait(false);
        }

        public async Task StopAsync()
        {
            Task loop = null; HubConnection connection = null; CancellationTokenSource cts = null;
            TaskCompletionSource done = null; Task alreadyRunning = null;
            lock (_lock)
            {
                if (_started)
                {
                    _stopping = true; _started = false;
                    _stopDone = done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    loop = _connectTask; connection = _connection; cts = _cts;
                    _connectTask = null; _connection = null; _cts = null;
                }
                else alreadyRunning = _stopDone?.Task;
            }

            if (done == null)
            {
                if (alreadyRunning != null) { try { await alreadyRunning.ConfigureAwait(false); } catch { } }
                return;
            }

            try
            {
                try { cts.Cancel(); } catch { }
                if (loop != null) { try { await loop.ConfigureAwait(false); } catch { } }
                if (connection != null)
                {
                    try { await connection.StopAsync().ConfigureAwait(false); } catch { }
                    await SafeDisposeAsync(connection).ConfigureAwait(false);
                }
                cts.Dispose();
                SetState(RealtimeState.Disconnected);
            }
            finally { done.TrySetResult(); }
        }


        public async Task ReconnectAsync()
        {
            HubConnection connection;
            lock (_lock)
            {
                if (!_started || _stopping) return;
                connection = _connection;
            }
            if (connection == null) return;
            try { await connection.StopAsync().ConfigureAwait(false); } catch { }
        }

        private void OnSessionEnded(object sender, SessionEndedEventArgs e) => _ = StopAsync();

        private void SetState(RealtimeState state)
        {
            lock (_lock)
            {
                if (_state == state) return;
                _state = state;
            }
            try { StateChanged?.Invoke(this, state); } catch { }
        }

        private static async Task<bool> DelayAsync(TimeSpan span, CancellationToken ct)
        {
            try { await Task.Delay(span, ct).ConfigureAwait(false); return true; }
            catch (OperationCanceledException) { return false; }
        }

        private static async Task SafeDisposeAsync(HubConnection c)
        {
            try { await c.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            lock (_lock) { if (_disposed) return; }
            _session.Ended -= OnSessionEnded;
            await StopAsync().ConfigureAwait(false);
            lock (_lock) _disposed = true;
            await _ingress.DisposeAsync().ConfigureAwait(false);
        }


        private sealed class DelayPolicy : IRetryPolicy
        {
            private readonly TimeSpan[] _delays;
            public DelayPolicy(TimeSpan[] delays) { _delays = delays; }
            public TimeSpan? NextRetryDelay(RetryContext retryContext)
            {
                int i = (int)Math.Min(retryContext.PreviousRetryCount, _delays.Length - 1);
                return _delays[i];
            }
        }
    }
}
