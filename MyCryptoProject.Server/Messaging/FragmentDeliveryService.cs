using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Messaging
{
    public sealed class FragmentDeliveryService : IChatLifecycleObserver, IDisposable
    {
        private sealed class Link
        {
            public Guid UserId;
            public Guid SessionId;
            public string ConnectionId;
            public Action Abort;
            public readonly CancellationTokenSource Cts = new();
            public readonly Dictionary<Guid, IDisposable> Subs = new();
        }

        private sealed class Pending
        {
            public string ConnectionId;
            public readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly IFragmentBroker _broker;
        private readonly IFragmentPusher _pusher;
        private readonly IServiceScopeFactory _scopes;
        private readonly FragmentOptions _opt;
        private readonly ILogger<FragmentDeliveryService> _log;

        private readonly object _gate = new();
        private readonly Dictionary<Guid, Link> _links = new();
        private readonly Dictionary<Guid, Pending> _pending = new();

        public FragmentDeliveryService(IFragmentBroker broker, IFragmentPusher pusher, IServiceScopeFactory scopes,
            IOptions<FragmentOptions> options, ILogger<FragmentDeliveryService> log = null)
        {
            _broker = broker;
            _pusher = pusher;
            _scopes = scopes;
            _opt = options.Value;
            _log = log;
        }

        public async Task AttachAsync(Guid userId, Guid sessionId, string connectionId, Action abort, CancellationToken ct)
        {
            var link = new Link { UserId = userId, SessionId = sessionId, ConnectionId = connectionId, Abort = abort };
            Link old;
            lock (_gate)
            {
                _links.TryGetValue(userId, out old);
                _links[userId] = link;
            }
            if (old != null)
            {
                ReleaseLink(old);
                SafeAbort(old);
            }

            IReadOnlyList<ChatInfo> chats;
            using (IServiceScope scope = _scopes.CreateScope())
                chats = await scope.ServiceProvider.GetRequiredService<ChatService>().ListAsync(userId, ct);

            foreach (ChatInfo c in chats)
            {
                bool mine = c.InitiatorId == userId ? c.InitiatorConnected : c.PeerConnected;
                if (c.State == ChatStates.Active && mine) Start(userId, c.ChatId);
            }
        }

        public void Detach(Guid userId, string connectionId)
        {
            Link link;
            lock (_gate)
            {
                if (!_links.TryGetValue(userId, out link) || link.ConnectionId != connectionId) return;
                _links.Remove(userId);
            }
            ReleaseLink(link);
        }

        public void DetachSession(Guid sessionId)
        {
            Link link;
            lock (_gate)
            {
                link = _links.Values.FirstOrDefault(l => l.SessionId == sessionId);
                if (link == null) return;
                _links.Remove(link.UserId);
            }
            ReleaseLink(link);
            SafeAbort(link);
        }

        public bool Acknowledge(string connectionId, Guid deliveryId)
        {
            Pending p;
            lock (_gate)
            {
                if (!_pending.TryGetValue(deliveryId, out p) || p.ConnectionId != connectionId) return false;
            }
            return p.Done.TrySetResult(true);
        }


        public Task OnChatActivatedAsync(ChatInfo chat, CancellationToken ct) => Task.CompletedTask;

        public Task OnChatClosedAsync(ChatInfo chat, CancellationToken ct)
        {
            Stop(chat.InitiatorId, chat.ChatId);
            Stop(chat.PeerId, chat.ChatId);
            return Task.CompletedTask;
        }

        public Task OnParticipantConnectionChangedAsync(ChatInfo chat, Guid userId, bool connected, CancellationToken ct)
        {
            if (connected && chat.State == ChatStates.Active) Start(userId, chat.ChatId);
            else Stop(userId, chat.ChatId);
            return Task.CompletedTask;
        }


        public bool IsSubscribed(Guid userId, Guid chatId)
        {
            lock (_gate) return _links.TryGetValue(userId, out Link l) && l.Subs.ContainsKey(chatId);
        }

        public bool IsConnected(Guid userId)
        {
            lock (_gate) return _links.ContainsKey(userId);
        }

        public int PendingCount { get { lock (_gate) return _pending.Count; } }


        private void Start(Guid userId, Guid chatId)
        {
            lock (_gate)
            {
                if (!_links.TryGetValue(userId, out Link link)) return;
                if (link.Subs.ContainsKey(chatId)) return;

                string connectionId = link.ConnectionId;
                try
                {
                    link.Subs[chatId] = _broker.Subscribe(chatId, userId,
                        (envelope, ct) => DeliverAsync(userId, connectionId, envelope, ct),
                        link.Cts.Token);
                }
                catch (Exception ex)
                {
                    _log?.LogWarning(ex, "Не удалось подписать пользователя {UserId} на очередь чата {ChatId}", userId, chatId);
                }
            }
        }

        private void Stop(Guid userId, Guid chatId)
        {
            IDisposable sub = null;
            lock (_gate)
            {
                if (_links.TryGetValue(userId, out Link link)) link.Subs.Remove(chatId, out sub);
            }
            try { sub?.Dispose(); }
            catch (Exception ex) { _log?.LogWarning(ex, "Ошибка при отключении подписки чата {ChatId}", chatId); }
        }

        private async Task<bool> DeliverAsync(Guid userId, string connectionId, FragmentEnvelope f, CancellationToken ct)
        {
            var deliveryId = Guid.NewGuid();
            var pending = new Pending { ConnectionId = connectionId };

            lock (_gate)
            {
                if (!_links.TryGetValue(userId, out Link link) || link.ConnectionId != connectionId) return false;
                _pending[deliveryId] = pending;
            }

            try
            {
                var push = new FragmentPush(deliveryId, f.ChatId, f.MessageId, f.SenderId,
                    f.Index, f.Total, f.Version, f.Iv, f.Delta, f.Payload);
                await _pusher.PushAsync(connectionId, push, ct).ConfigureAwait(false);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_opt.AckTimeoutMs);
                Task finished = await Task.WhenAny(pending.Done.Task, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);

                return finished == pending.Done.Task && pending.Done.Task.Result;
            }
            finally
            {
                lock (_gate) _pending.Remove(deliveryId);
            }
        }

        private void ReleaseLink(Link link)
        {
            List<IDisposable> subs;
            List<Pending> waiting;
            lock (_gate)
            {
                subs = link.Subs.Values.ToList();
                link.Subs.Clear();
                waiting = _pending.Values.Where(p => p.ConnectionId == link.ConnectionId).ToList();
            }

            link.Cts.Cancel();
            foreach (Pending p in waiting) p.Done.TrySetResult(false);
            foreach (IDisposable s in subs)
            {
                try { s.Dispose(); }
                catch (Exception ex) { _log?.LogWarning(ex, "Ошибка при отключении подписки пользователя {UserId}", link.UserId); }
            }
        }

        private void SafeAbort(Link link)
        {
            try { link.Abort?.Invoke(); }
            catch (Exception ex) { _log?.LogDebug(ex, "Подключение {ConnectionId} уже закрыто", link.ConnectionId); }
        }

        public void Dispose()
        {
            List<Link> all;
            lock (_gate)
            {
                all = _links.Values.ToList();
                _links.Clear();
            }
            foreach (Link l in all) ReleaseLink(l);
        }
    }
}
