using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.Contracts.Fragments;
using System.Threading.Channels;

namespace MyCryptoProject.ClientLogic.Realtime
{
    public sealed class FragmentIngress : IAsyncDisposable
    {
        private readonly IFragmentHandler _handler;
        private readonly Func<Guid, CancellationToken, Task> _acknowledge;
        private readonly Channel<FragmentPush> _queue;
        private readonly CancellationTokenSource _stop = new();
        private Task _worker;
        private bool _started, _disposed;
        private readonly object _lock = new();

        private long _enqueued, _dropped, _processed, _acked, _retried, _ackFailures, _errors;

        public Action<Exception> ErrorReported { get; set; }

        public long Enqueued => Interlocked.Read(ref _enqueued);

        public long Dropped => Interlocked.Read(ref _dropped);
        public long Processed => Interlocked.Read(ref _processed);
        public long Acknowledged => Interlocked.Read(ref _acked);
        public long Retried => Interlocked.Read(ref _retried);
        public long AckFailures => Interlocked.Read(ref _ackFailures);
        public long Errors => Interlocked.Read(ref _errors);

        public FragmentIngress(IFragmentHandler handler, Func<Guid, CancellationToken, Task> acknowledge, int capacity = 256)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            _acknowledge = acknowledge ?? throw new ArgumentNullException(nameof(acknowledge));
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _queue = Channel.CreateBounded<FragmentPush>(new BoundedChannelOptions(capacity)
            {
                SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait
            });
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(FragmentIngress));
                if (_started) return;
                _started = true;
                _worker = Task.Run(() => RunAsync(_stop.Token));
            }
        }


        public bool Enqueue(FragmentPush push)
        {
            if (push == null) return false;
            if (!_disposed && _queue.Writer.TryWrite(push)) { Interlocked.Increment(ref _enqueued); return true; }
            Interlocked.Increment(ref _dropped);
            return false;
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await foreach (FragmentPush push in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    FragmentOutcome outcome;
                    try
                    {
                        outcome = await _handler.OnFragmentAsync(ToIncoming(push), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _errors);
                        Report(ex);
                        continue;
                    }
                    Interlocked.Increment(ref _processed);

                    if (outcome != FragmentOutcome.Ack) { Interlocked.Increment(ref _retried); continue; }

                    try
                    {
                        await _acknowledge(push.DeliveryId, ct).ConfigureAwait(false);
                        Interlocked.Increment(ref _acked);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _ackFailures);
                        Report(ex);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private static IncomingFragment ToIncoming(FragmentPush p) =>
            new(p.ChatId, p.MessageId, p.SenderId, p.Index, p.Total, p.Version, p.Iv, p.Delta, p.Payload);

        private void Report(Exception ex)
        {
            try { ErrorReported?.Invoke(ex); } catch { }
        }


        public async ValueTask DisposeAsync()
        {
            Task worker;
            lock (_lock) { if (_disposed) return; _disposed = true; worker = _worker; }
            _queue.Writer.TryComplete();
            _stop.Cancel();
            if (worker != null) { try { await worker.ConfigureAwait(false); } catch { } }
            _stop.Dispose();
        }
    }
}
