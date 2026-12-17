namespace MyCryptoProject.ClientLogic.Presentation
{
    public interface IUiDispatcher
    {
        void Post(Action action);
    }

    public sealed class ImmediateDispatcher : IUiDispatcher
    {
        public void Post(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            action();
        }
    }


    public sealed class SynchronizationContextDispatcher : IUiDispatcher
    {
        private readonly SynchronizationContext _context;

        public SynchronizationContextDispatcher(SynchronizationContext context = null)
        {
            _context = context ?? SynchronizationContext.Current
                ?? throw new InvalidOperationException("У текущего потока нет SynchronizationContext: создавайте диспетчер в потоке окна.");
        }

        public void Post(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            _context.Post(_ => action(), null);
        }
    }

    public static class UiDispatcherExtensions
    {
        public static Task InvokeAsync(this IUiDispatcher dispatcher, Action action)
        {
            if (dispatcher == null) throw new ArgumentNullException(nameof(dispatcher));
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.Post(() =>
            {
                try { action(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
            });
            return done.Task;
        }
    }
}
