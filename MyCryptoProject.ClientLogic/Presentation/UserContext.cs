using MyCryptoProject.ClientLogic.Chats;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Realtime;
using MyCryptoProject.ClientLogic.Storage;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class UserContext
    {
        public Guid UserId { get; }
        public string Login { get; }
        public UserDataPaths Paths { get; }
        public ILocalStore Store { get; }
        public KeyStore Keys { get; }
        public SendPipeline Send { get; }
        public ReceivePipeline Receive { get; }
        public ChatService Chats { get; }
        public RealtimeClient Realtime { get; }

        private readonly CancellationTokenSource _purgeCts = new();
        private readonly object _lock = new();
        private Task _purgeTask = Task.CompletedTask;
        private Task _shutdown;

        internal UserContext(Guid userId, string login, UserDataPaths paths, ILocalStore store, KeyStore keys,
            SendPipeline send, ReceivePipeline receive, ChatService chats, RealtimeClient realtime)
        {
            UserId = userId; Login = login; Paths = paths; Store = store; Keys = keys;
            Send = send; Receive = receive; Chats = chats; Realtime = realtime;
        }


        internal void Start(TimeSpan purgeInterval)
        {
            Chats.StartPolling();
            Realtime.Start();
            CancellationToken token = _purgeCts.Token;
            _purgeTask = Task.Run(() => PurgeLoopAsync(purgeInterval, token));
        }

        private async Task PurgeLoopAsync(TimeSpan interval, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                try { await Receive.PurgeExpiredAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception) { /* уборка не должна останавливаться из-за неудачи */ }
            }
        }


        public Task ShutdownAsync()
        {
            lock (_lock) return _shutdown ??= ShutdownCoreAsync();
        }

        private async Task ShutdownCoreAsync()
        {
            try { _purgeCts.Cancel(); } catch { }
            try { await _purgeTask.ConfigureAwait(false); } catch { }
            try { await Chats.StopPollingAsync().ConfigureAwait(false); } catch { }
            try { Chats.Dispose(); } catch { }
            try { await Realtime.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await Receive.DisposeAsync().ConfigureAwait(false); } catch { }
            try { Keys.Dispose(); } catch { }
            try { (Store as IDisposable)?.Dispose(); } catch { }
            try { _purgeCts.Dispose(); } catch { }
        }
    }
}
