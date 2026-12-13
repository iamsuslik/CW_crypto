namespace MyCryptoProject.Server.Messaging
{
    public sealed class BrokerOptions
    {
        public const string RabbitMq = "RabbitMq";
        public const string InMemory = "InMemory";

        public string Provider { get; set; } = RabbitMq;

        public string HostName { get; set; } = "localhost";
        public int Port { get; set; } = 5672;
        public string UserName { get; set; } = "guest";
        public string Password { get; set; } = "guest";
        public string VirtualHost { get; set; } = "/";
        public int MessageTtlMs { get; set; } = 7 * 24 * 60 * 60 * 1000;

        public int QueueIdleExpiryMs { get; set; } = 7 * 24 * 60 * 60 * 1000;

        public long MaxQueueBytes { get; set; } = 128L * 1024 * 1024;

        public ushort PrefetchCount { get; set; } = 4;

        public int PublishConfirmTimeoutMs { get; set; } = 5000;

        public int RedeliveryDelayMs { get; set; } = 500;

        public bool IsValid(out string error)
        {
            if (!string.Equals(Provider, RabbitMq, System.StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Provider, InMemory, System.StringComparison.OrdinalIgnoreCase))
            { error = $"Broker:Provider должен быть \"{RabbitMq}\" или \"{InMemory}\"."; return false; }
            if (MessageTtlMs < 1000) { error = "Broker:MessageTtlMs: не меньше 1000."; return false; }
            if (QueueIdleExpiryMs < 1000) { error = "Broker:QueueIdleExpiryMs: не меньше 1000."; return false; }
            if (MaxQueueBytes < 1024) { error = "Broker:MaxQueueBytes: не меньше 1024."; return false; }
            if (PrefetchCount < 1) { error = "Broker:PrefetchCount: не меньше 1."; return false; }
            if (PublishConfirmTimeoutMs < 100) { error = "Broker:PublishConfirmTimeoutMs: не меньше 100."; return false; }
            if (RedeliveryDelayMs < 0) { error = "Broker:RedeliveryDelayMs: не меньше 0."; return false; }
            error = null;
            return true;
        }
    }
}
