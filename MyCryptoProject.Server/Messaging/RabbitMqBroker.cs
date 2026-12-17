using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MyCryptoProject.Server.Messaging
{
    /// <summary>
    /// Реализация для RabbitMQ.Client 6.x.
    ///
    /// Топология: по одной очереди на пару (чат, получатель): "chat.{chatId}.{userId}",
    /// публикация через default exchange с routing key = имя очереди.
    ///
    /// Очереди ДОЛГОВЕЧНЫЕ (durable) с двумя «предохранителями»: x-expires (неиспользуемая очередь удаляется сама)
    /// и x-max-length-bytes с overflow=reject-publish (переполненная очередь отказывает отправителю).
    /// Почему не «временные»: в RabbitMQ 4.3 очередь, которая одновременно не durable и не exclusive, отклоняется.
    ///
    /// СООБЩЕНИЯ непостоянные (DeliveryMode = 1): брокер не обязан записывать их на диск.
    /// Фрагмент удаляется только после ack, а ack отправляется только когда клиент-получатель подтвердил приём.
    /// </summary>
    public sealed class RabbitMqBroker : IFragmentBroker, IDisposable
    {
        private readonly BrokerOptions _opt;
        private readonly ILogger<RabbitMqBroker> _log;
        private readonly IConnection _connection;
        private readonly IModel _publishChannel;
        private readonly object _publishLock = new();   // IModel не потокобезопасен
        private volatile bool _returned;                // брокер вернул сообщение: очереди нет (basic.return)

        public RabbitMqBroker(IOptions<BrokerOptions> options, ILogger<RabbitMqBroker> log)
        {
            _opt = options.Value;
            _log = log;

            var factory = new ConnectionFactory
            {
                // HostName/Port нужны фабрике формально; фактические адреса задаёт список узлов ниже
                HostName = _opt.HostName,
                Port = _opt.Port,
                UserName = _opt.UserName,
                Password = _opt.Password,
                VirtualHost = _opt.VirtualHost,
                DispatchConsumersAsync = true,          // нужен для AsyncEventingBasicConsumer
                AutomaticRecoveryEnabled = true,
                ClientProvidedName = "crypto-chat-server"
            };

            // Один узел или несколько узлов кластера: клиент пробует их по очереди и после обрыва
            // (AutomaticRecoveryEnabled) переподключается к любому живому.
            var endpoints = new List<AmqpTcpEndpoint>();
            foreach (var (host, port) in QueueTopology.ResolveEndpoints(_opt))
                endpoints.Add(new AmqpTcpEndpoint(host, port));
            _connection = factory.CreateConnection(endpoints);
            _publishChannel = _connection.CreateModel();
            _publishChannel.ConfirmSelect();            // publisher confirms
            _publishChannel.BasicReturn += (_, e) =>
            {
                _returned = true;
                _log.LogWarning("Фрагмент не принят очередью {Queue}: {Reason}", e.RoutingKey, e.ReplyText);
            };
        }

        public static string QueueName(Guid chatId, Guid userId) => $"chat.{chatId:N}.{userId:N}";

        public void EnsureChatQueues(Guid chatId, IEnumerable<Guid> participantIds)
        {
            lock (_publishLock)
            {
                foreach (var user in participantIds)
                {
                    // Аргументы создаются заново для каждой очереди (клиентская библиотека может изменять словарь).
                    var args = QueueTopology.BuildArguments(_opt);
                    _publishChannel.QueueDeclare(QueueName(chatId, user),
                        durable: true, exclusive: false, autoDelete: false, arguments: args);
                }
            }
        }

        public void DeleteChatQueues(Guid chatId, IEnumerable<Guid> participantIds)
        {
            lock (_publishLock)
            {
                foreach (var user in participantIds)
                    _publishChannel.QueueDelete(QueueName(chatId, user), ifUnused: false, ifEmpty: false);
            }
        }

        public PublishResult Publish(FragmentEnvelope f, Guid recipientId)
        {
            lock (_publishLock)
            {
                var props = _publishChannel.CreateBasicProperties();
                props.DeliveryMode = 1;                       // непостоянное сообщение: на диск не пишется
                props.MessageId = f.MessageId.ToString();
                props.Headers = new Dictionary<string, object>
                {
                    ["chatId"] = f.ChatId.ToString(),
                    ["senderId"] = f.SenderId.ToString(),
                    ["index"] = f.Index,
                    ["total"] = f.Total,
                    ["version"] = (int)f.Version,
                    ["iv"] = f.Iv ?? Array.Empty<byte>(),          // открытые параметры шифрования
                    ["delta"] = f.Delta ?? Array.Empty<byte>()     // (не секретны; тело сообщения = чистый шифртекст)
                };

                _returned = false;
                _publishChannel.BasicPublish(
                    exchange: "",
                    routingKey: QueueName(f.ChatId, recipientId),
                    mandatory: true,                          // нет очереди -> basic.return, а не тихая потеря
                    basicProperties: props,
                    body: f.Payload);

                // basic.return приходит РАНЬШЕ basic.ack, поэтому к моменту возврата из ожидания _returned уже выставлен
                bool confirmed = _publishChannel.WaitForConfirms(
                    TimeSpan.FromMilliseconds(_opt.PublishConfirmTimeoutMs), out bool timedOut);

                if (_returned) return PublishResult.QueueMissing;
                if (timedOut) return PublishResult.Timeout;
                return confirmed ? PublishResult.Accepted : PublishResult.QueueFull;   // nack = очередь отказала (переполнена)
            }
        }

        public IDisposable Subscribe(Guid chatId, Guid recipientId,
            Func<FragmentEnvelope, CancellationToken, Task<bool>> deliver, CancellationToken ct)
        {
            EnsureChatQueues(chatId, new[] { recipientId });  // объявление идемпотентно: подписка не упадёт из-за отсутствия очереди

            var channel = _connection.CreateModel();          // отдельный канал на подписчика
            channel.BasicQos(0, _opt.PrefetchCount, false);   // не глобально: глобальный QoS в RabbitMQ 4 удалён

            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.Received += async (_, ea) =>
            {
                FragmentEnvelope envelope;
                try
                {
                    envelope = Parse(ea);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Некорректный фрагмент отброшен");
                    Settle(channel, ea.DeliveryTag, ack: false, requeue: false);
                    return;
                }

                bool delivered = false;
                try
                {
                    delivered = await deliver(envelope, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Не удалось передать фрагмент клиенту, возвращаем в очередь");
                }

                if (delivered)
                {
                    Settle(channel, ea.DeliveryTag, ack: true, requeue: false);   // только теперь брокер удаляет фрагмент
                    return;
                }

                // Пауза, чтобы не крутить один и тот же фрагмент без остановки, если клиент его не принимает.
                if (_opt.RedeliveryDelayMs > 0)
                {
                    try { await Task.Delay(_opt.RedeliveryDelayMs, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
                Settle(channel, ea.DeliveryTag, ack: false, requeue: true);
            };

            string tag = channel.BasicConsume(QueueName(chatId, recipientId), autoAck: false, consumer: consumer);
            return new Subscription(channel, tag);
        }

        /// <summary>Ack или nack. Если канал уже закрыт, брокер сам вернёт фрагмент в очередь, ошибки тут не нужны.</summary>
        private void Settle(IModel channel, ulong deliveryTag, bool ack, bool requeue)
        {
            try
            {
                if (!channel.IsOpen) return;
                if (ack) channel.BasicAck(deliveryTag, multiple: false);
                else channel.BasicNack(deliveryTag, multiple: false, requeue: requeue);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Канал закрылся до подтверждения: фрагмент вернётся в очередь");
            }
        }

        private static FragmentEnvelope Parse(BasicDeliverEventArgs ea)
        {
            var h = ea.BasicProperties.Headers
                    ?? throw new FormatException("Нет заголовков сообщения");
            return new FragmentEnvelope(
                Guid.Parse(HeaderString(h["chatId"])),
                Guid.Parse(ea.BasicProperties.MessageId),
                Guid.Parse(HeaderString(h["senderId"])),
                Convert.ToInt32(h["index"]),
                Convert.ToInt32(h["total"]),
                Convert.ToByte(h["version"]),
                HeaderBytes(h, "iv"),
                HeaderBytes(h, "delta"),
                ea.Body.ToArray());
        }

        // строковые заголовки AMQP приходят как byte[] (UTF-8)
        private static string HeaderString(object v) =>
            v is byte[] b ? Encoding.UTF8.GetString(b) : v?.ToString()
            ?? throw new FormatException("Пустой заголовок");

        // двоичные заголовки AMQP приходят как byte[]
        private static byte[] HeaderBytes(IDictionary<string, object> h, string name) =>
            h.TryGetValue(name, out var v) && v is byte[] b ? b : Array.Empty<byte>();

        public void Dispose()
        {
            try { _publishChannel.Close(); } catch { }
            try { _connection.Close(); } catch { }
            _publishChannel.Dispose();
            _connection.Dispose();
        }

        private sealed class Subscription : IDisposable
        {
            private readonly IModel _channel;
            private readonly string _tag;
            public Subscription(IModel channel, string tag) { _channel = channel; _tag = tag; }
            public void Dispose()
            {
                try { if (_channel.IsOpen) _channel.BasicCancel(_tag); } catch { }
                try { _channel.Close(); } catch { }   // неподтверждённые фрагменты вернутся в очередь
                _channel.Dispose();
            }
        }
    }
}
