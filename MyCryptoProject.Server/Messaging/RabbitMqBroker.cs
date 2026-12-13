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
    public sealed class RabbitMqBroker : IFragmentBroker, IDisposable
    {
        private readonly BrokerOptions _opt;
        private readonly ILogger<RabbitMqBroker> _log;
        private readonly IConnection _connection;
        private readonly IModel _publishChannel;
        private readonly object _publishLock = new();
        private volatile bool _returned;
        public RabbitMqBroker(IOptions<BrokerOptions> options, ILogger<RabbitMqBroker> log)
        {
            _opt = options.Value;
            _log = log;

            var factory = new ConnectionFactory
            {
                HostName = _opt.HostName,
                Port = _opt.Port,
                UserName = _opt.UserName,
                Password = _opt.Password,
                VirtualHost = _opt.VirtualHost,
                DispatchConsumersAsync = true,
                AutomaticRecoveryEnabled = true,
                ClientProvidedName = "crypto-chat-server"
            };

            _connection = factory.CreateConnection();
            _publishChannel = _connection.CreateModel();
            _publishChannel.ConfirmSelect();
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
                    var args = new Dictionary<string, object>
                    {
                        ["x-message-ttl"] = _opt.MessageTtlMs,
                        ["x-expires"] = _opt.QueueIdleExpiryMs,
                        ["x-max-length-bytes"] = _opt.MaxQueueBytes,
                        ["x-overflow"] = "reject-publish"
                    };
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
                props.DeliveryMode = 1;
                props.MessageId = f.MessageId.ToString();
                props.Headers = new Dictionary<string, object>
                {
                    ["chatId"] = f.ChatId.ToString(),
                    ["senderId"] = f.SenderId.ToString(),
                    ["index"] = f.Index,
                    ["total"] = f.Total,
                    ["version"] = (int)f.Version,
                    ["iv"] = f.Iv ?? Array.Empty<byte>(),
                    ["delta"] = f.Delta ?? Array.Empty<byte>()
                };

                _returned = false;
                _publishChannel.BasicPublish(
                    exchange: "",
                    routingKey: QueueName(f.ChatId, recipientId),
                    mandatory: true,
                    basicProperties: props,
                    body: f.Payload);

                bool confirmed = _publishChannel.WaitForConfirms(
                    TimeSpan.FromMilliseconds(_opt.PublishConfirmTimeoutMs), out bool timedOut);

                if (_returned) return PublishResult.QueueMissing;
                if (timedOut) return PublishResult.Timeout;
                return confirmed ? PublishResult.Accepted : PublishResult.QueueFull;
            }
        }

        public IDisposable Subscribe(Guid chatId, Guid recipientId,
            Func<FragmentEnvelope, CancellationToken, Task<bool>> deliver, CancellationToken ct)
        {
            EnsureChatQueues(chatId, new[] { recipientId });

            var channel = _connection.CreateModel();
            channel.BasicQos(0, _opt.PrefetchCount, false);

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
                    Settle(channel, ea.DeliveryTag, ack: true, requeue: false);
                    return;
                }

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
                try { _channel.Close(); } catch { } // неподтверждённые фрагменты вернутся в очередь
                _channel.Dispose();
            }
        }
    }
}
