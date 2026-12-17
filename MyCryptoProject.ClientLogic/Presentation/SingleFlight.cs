namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class SingleFlight
    {
        private readonly object _lock = new();
        private bool _again;
        private TaskCompletionSource _running;

        public async Task RunAsync(Func<Task> work)
        {
            TaskCompletionSource mine = null;
            Task follow = null;
            lock (_lock)
            {
                if (_running != null) { _again = true; follow = _running.Task; }
                else _running = mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            if (follow != null) { await follow; return; }

            try
            {
                while (true)
                {
                    lock (_lock) _again = false;
                    await work();
                    lock (_lock) { if (!_again) break; }
                }
            }
            finally
            {
                lock (_lock) _running = null;
                mine.TrySetResult();
            }
        }
    }
}
