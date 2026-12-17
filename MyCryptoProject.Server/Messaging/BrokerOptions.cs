namespace MyCryptoProject.Server.Messaging
{
    /// <summary>Секция "Broker" в appsettings.json (трансформации: appsettings.Production.json и т.д.).</summary>
    public sealed class BrokerOptions
    {
        public const string RabbitMq = "RabbitMq";
        public const string InMemory = "InMemory";

        /// <summary>
        /// Какой брокер использовать: "RabbitMq" (по умолчанию) или "InMemory" (для отладки без Docker;
        /// фрагменты хранятся в памяти процесса и пропадают при его остановке).
        /// </summary>
        public string Provider { get; set; } = RabbitMq;

        public string HostName { get; set; } = "localhost";
        public int Port { get; set; } = 5672;
        public string UserName { get; set; } = "guest";
        public string Password { get; set; } = "guest";
        public string VirtualHost { get; set; } = "/";

        /// <summary>Сколько недоставленный фрагмент может ждать получателя в очереди (мс). По умолчанию 7 суток.</summary>
        public int MessageTtlMs { get; set; } = 7 * 24 * 60 * 60 * 1000;

        /// <summary>Очередь, которой никто не пользуется столько времени, удаляется брокером (мс). По умолчанию 7 суток.</summary>
        public int QueueIdleExpiryMs { get; set; } = 7 * 24 * 60 * 60 * 1000;

        /// <summary>
        /// Предел суммарного размера недоставленных фрагментов в одной очереди, байт (по умолчанию 128 МиБ).
        /// Когда предел достигнут, брокер отказывает в приёме, а отправитель получает «очередь получателя заполнена».
        /// </summary>
        public long MaxQueueBytes { get; set; } = 128L * 1024 * 1024;

        /// <summary>Сколько неподтверждённых фрагментов брокер отдаёт потребителю одновременно.</summary>
        public ushort PrefetchCount { get; set; } = 4;

        // ---- репликация (необязательная часть задания) ----

        /// <summary>
        /// Тип очередей: "classic" (по умолчанию, один узел) или "quorum" (реплицируемые очереди для кластера RabbitMQ).
        /// Включается в appsettings.Cluster.json. Тип очереди нельзя поменять у уже существующей очереди:
        /// при переходе удалите старые очереди (они временные и живут не дольше TTL).
        /// </summary>
        public string QueueType { get; set; } = QueueTopology.Classic;

        /// <summary>Сколько копий очереди держать в кластере (0 = как решит RabbitMQ: обычно 3 или число узлов).</summary>
        public int QuorumReplicas { get; set; } = 0;

        /// <summary>Сколько раз повторно выдавать не подтверждённый фрагмент, пока очередь его не отбросит (только quorum).</summary>
        public int DeliveryLimit { get; set; } = 1000;

        /// <summary>Узлы кластера в виде "host:port". Пусто: используется один узел HostName:Port.</summary>
        public string[] Endpoints { get; set; } = System.Array.Empty<string>();

        /// <summary>Сколько ждать подтверждения публикации от брокера (мс).</summary>
        public int PublishConfirmTimeoutMs { get; set; } = 5000;

        /// <summary>Пауза перед повторной выдачей фрагмента, если клиент не подтвердил приём (мс).</summary>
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
            if (!string.Equals(QueueType, QueueTopology.Classic, System.StringComparison.OrdinalIgnoreCase)
                && !string.Equals(QueueType, QueueTopology.Quorum, System.StringComparison.OrdinalIgnoreCase))
            { error = $"Broker:QueueType должен быть \"{QueueTopology.Classic}\" или \"{QueueTopology.Quorum}\"."; return false; }
            if (QuorumReplicas < 0 || QuorumReplicas > 7) { error = "Broker:QuorumReplicas: от 0 до 7."; return false; }
            if (DeliveryLimit < 1) { error = "Broker:DeliveryLimit: не меньше 1."; return false; }
            if (Endpoints != null)
                foreach (string e in Endpoints)
                    if (!QueueTopology.TryParseEndpoint(e, Port, out _, out _, out string why))
                    { error = $"Broker:Endpoints: \"{e}\": {why}."; return false; }
            error = null;
            return true;
        }
    }
}
