using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace MyCryptoProject.Server.Messaging
{
    public sealed class InMemoryFragmentBroker : IFragmentBroker, IDisposable
    {
        private sealed class Item
        {
            public FragmentEnvelope Envelope;
            public DateTime EnqueuedUtc;
        }

        private sealed class Queue
        {
            public readonly LinkedList<Item> Ready = new();
            public long ReadyBytes;
            // Сколько фрагментов готово к выдаче
            public readonly SemaphoreSlim Signal = new(0);
            public readonly CancellationTokenSource Deleted = new();
        }

        private readonly BrokerOptions _opt;
        private readonly TimeProvider _time;
        private readonly object _gate = new();
        private readonly Dictionary<string, Queue> _queues = new();
        private bool _disposed;

        public InMemoryFragmentBroker(IOptions<BrokerOptions> options, TimeProvider time = null)
        {
            _opt = options.Value;
            _time = time ?? TimeProvider.System;
        }

        public static string QueueName(Guid chatId, Guid userId) => $"chat.{chatId:N}.{userId:N}";

        private DateTime Now => _time.GetUtcNow().UtcDateTime;

        public void EnsureChatQueues(Guid chatId, IEnumerable<Guid> participantIds)
        {
            lock (_gate)
                foreach (Guid user in participantIds)
                {
                    string name = QueueName(chatId, user);
                    if (!_queues.ContainsKey(name)) _queues[name] = new Queue();
                }
        }

        public void DeleteChatQueues(Guid chatId, IEnumerable<Guid> participantIds)
        {
            lock (_gate)
                foreach (Guid user in participantIds)
                {
                    string name = QueueName(chatId, user);
                    if (_queues.Remove(name, out Queue q))
                        q.Deleted.Cancel();
                }
        }

        public PublishResult Publish(FragmentEnvelope f, Guid recipientId)
        {
            lock (_gate)
            {
                if (!_queues.TryGetValue(QueueName(f.ChatId, recipientId), out Queue q))
                    return PublishResult.QueueMissing;

                DropExpired(q);
                if (q.ReadyBytes + f.Payload.Length > _opt.MaxQueueBytes)
                    return PublishResult.QueueFull;

                q.Ready.AddLast(new Item { Envelope = f, EnqueuedUtc = Now });
                q.ReadyBytes += f.Payload.Length;
                q.Signal.Release();
                return PublishResult.Accepted;
            }
        }

        // Сколько фрагментов ждёт в очереди (для проверок). -1, если очереди нет
        public int ReadyCount(Guid chatId, Guid userId)
        {
            lock (_gate)
            {
                if (!_queues.TryGetValue(QueueName(chatId, userId), out Queue q)) return -1;
                DropExpired(q);
                return q.Ready.Count;
            }
        }

        public bool QueueExists(Guid chatId, Guid userId)
        {
            lock (_gate) return _queues.ContainsKey(QueueName(chatId, userId));
        }

        public IDisposable Subscribe(Guid chatId, Guid recipientId,
            Func<FragmentEnvelope, CancellationToken, Task<bool>> deliver, CancellationToken ct)
        {
            EnsureChatQueues(chatId, new[] { recipientId });
            Queue q;
            lock (_gate) q = _queues[QueueName(chatId, recipientId)];

            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, q.Deleted.Token);
            _ = Task.Run(() => PumpAsync(q, deliver, cts.Token));
            return new Subscription(cts);
        }

        private async Task PumpAsync(Queue q, Func<FragmentEnvelope, CancellationToken, Task<bool>> deliver, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await q.Signal.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (ct.IsCancellationRequested) { q.Signal.Release(); return; }

                Item item;
                lock (_gate)
                {
                    DropExpired(q);
                    item = q.Ready.First?.Value;
                    if (item == null) continue;
                    q.Ready.RemoveFirst();
                    q.ReadyBytes -= item.Envelope.Payload.Length;
                }

                bool acknowledged = false;
                try { acknowledged = await deliver(item.Envelope, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception) { /* как у RabbitMQ */ }

                if (acknowledged && !ct.IsCancellationRequested) continue;

                if (!ct.IsCancellationRequested && _opt.RedeliveryDelayMs > 0)
                {
                    try { await Task.Delay(_opt.RedeliveryDelayMs, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }

                lock (_gate)
                {
                    if (_disposed || q.Deleted.IsCancellationRequested) return;
                    q.Ready.AddFirst(item);
                    q.ReadyBytes += item.Envelope.Payload.Length;
                    q.Signal.Release();
                }
            }
        }

        private void DropExpired(Queue q)
        {
            DateTime limit = Now.AddMilliseconds(-_opt.MessageTtlMs);
            while (q.Ready.First != null && q.Ready.First.Value.EnqueuedUtc <= limit)
            {
                q.ReadyBytes -= q.Ready.First.Value.Envelope.Payload.Length;
                q.Ready.RemoveFirst();
            }
        }

        public void Dispose()
        {
            List<Queue> all;
            lock (_gate)
            {
                _disposed = true;
                all = _queues.Values.ToList();
                _queues.Clear();
            }
            foreach (Queue q in all) q.Deleted.Cancel();
        }

        private sealed class Subscription : IDisposable
        {
            private readonly CancellationTokenSource _cts;
            public Subscription(CancellationTokenSource cts) => _cts = cts;
            public void Dispose() => _cts.Cancel();
        }
    }
}
