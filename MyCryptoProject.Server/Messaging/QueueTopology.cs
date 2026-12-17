using System;
using System.Collections.Generic;
using System.Globalization;

namespace MyCryptoProject.Server.Messaging
{
    /// <summary>
    /// Чистая логика «как устроены очереди и куда подключаться»: без типов RabbitMQ, поэтому проверяется обычными тестами.
    /// RabbitMqBroker только берёт отсюда готовые аргументы очереди и список адресов узлов.
    /// </summary>
    public static class QueueTopology
    {
        /// <summary>Тип очереди по умолчанию: одна копия на одном узле.</summary>
        public const string Classic = "classic";

        /// <summary>Реплицируемая очередь (Raft): копии на нескольких узлах кластера, запись подтверждается большинством.</summary>
        public const string Quorum = "quorum";

        public static bool IsQuorum(BrokerOptions o) => string.Equals(o.QueueType, Quorum, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Аргументы объявления очереди. Словарь создаётся заново при каждом вызове:
        /// клиентская библиотека имеет право его менять.
        /// </summary>
        public static Dictionary<string, object> BuildArguments(BrokerOptions o)
        {
            var args = new Dictionary<string, object>
            {
                ["x-message-ttl"] = o.MessageTtlMs,
                ["x-expires"] = o.QueueIdleExpiryMs,
                ["x-max-length-bytes"] = o.MaxQueueBytes,
                ["x-overflow"] = "reject-publish"
            };
            if (IsQuorum(o))
            {
                args["x-queue-type"] = Quorum;
                // Без этого предела RabbitMQ 4 после 20 безответных выдач выбрасывает фрагмент:
                // а нашему серверу при недоступном клиенте повторные выдачи как раз нужны (см. FragmentDeliveryService).
                args["x-delivery-limit"] = o.DeliveryLimit;
                if (o.QuorumReplicas > 0) args["x-quorum-initial-group-size"] = o.QuorumReplicas;
            }
            return args;
        }

        /// <summary>Разбор «host:port» (порт необязателен). Неверная запись даёт false и текст ошибки.</summary>
        public static bool TryParseEndpoint(string text, int defaultPort, out string host, out int port, out string error)
        {
            host = null; port = defaultPort; error = null;
            if (string.IsNullOrWhiteSpace(text)) { error = "пустой адрес"; return false; }
            string t = text.Trim();
            int colon = t.LastIndexOf(':');
            if (colon < 0) { host = t; return true; }
            host = t.Substring(0, colon).Trim();
            string p = t.Substring(colon + 1).Trim();
            if (host.Length == 0) { error = "нет имени узла"; return false; }
            if (!int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
            { error = "порт должен быть числом от 1 до 65535"; return false; }
            return true;
        }

        /// <summary>
        /// Список узлов кластера. Если Broker:Endpoints пуст, берётся единственный узел HostName:Port (прежнее поведение).
        /// </summary>
        public static List<(string Host, int Port)> ResolveEndpoints(BrokerOptions o)
        {
            var list = new List<(string, int)>();
            if (o.Endpoints == null || o.Endpoints.Length == 0)
            {
                list.Add((o.HostName, o.Port));
                return list;
            }
            foreach (string e in o.Endpoints)
            {
                if (!TryParseEndpoint(e, o.Port, out string h, out int p, out string err))
                    throw new InvalidOperationException($"Broker:Endpoints: \"{e}\": {err}.");
                list.Add((h, p));
            }
            return list;
        }
    }
}
