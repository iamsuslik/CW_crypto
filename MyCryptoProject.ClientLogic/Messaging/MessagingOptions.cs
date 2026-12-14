using MyCryptoProject.Core.Messaging;

namespace MyCryptoProject.ClientLogic.Messaging
{
    public sealed class MessagingOptions
    {
        public FragmentationOptions Fragmentation { get; set; } = new FragmentationOptions { MaxIncompleteMessages = 32 };

        public int UploadParallelism { get; set; } = 4;
        public int MaxConcurrentSends { get; set; } = 2;
        public int MaxConcurrentDecryptions { get; set; } = 2;
        public int MaxAttempts { get; set; } = 6;
        public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(500);
        public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(8);
        public TimeSpan QueueFullWait { get; set; } = TimeSpan.FromMinutes(3);
        public TimeSpan QueueFullPollInterval { get; set; } = TimeSpan.FromSeconds(5);

        public void Validate()
        {
            if (Fragmentation == null) throw new InvalidOperationException("Не заданы настройки фрагментации.");
            Fragmentation.Validate();
            if (UploadParallelism < 1 || MaxConcurrentSends < 1 || MaxConcurrentDecryptions < 1) throw new InvalidOperationException("Параллелизм должен быть не меньше 1.");
            if (MaxAttempts < 1) throw new InvalidOperationException("Число попыток должно быть не меньше 1.");
            if (RetryBaseDelay < TimeSpan.Zero || RetryMaxDelay < RetryBaseDelay) throw new InvalidOperationException("Неверные задержки повторов.");
            if (QueueFullWait < TimeSpan.Zero || QueueFullPollInterval <= TimeSpan.Zero) throw new InvalidOperationException("Неверные задержки ожидания очереди.");
        }
    }
}
