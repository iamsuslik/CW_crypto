using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Messaging;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;
using MyCryptoProject.Server.Messaging;

namespace MyCryptoProject.Server.Services
{
    public sealed class FragmentService
    {
        private const int MaxParamBytes = 64;

        private readonly IChatStore _chats;
        private readonly IFragmentBroker _broker;
        private readonly FragmentOptions _opt;
        private readonly ILogger<FragmentService> _log;

        public FragmentService(IChatStore chats, IFragmentBroker broker,
            IOptions<FragmentOptions> options, ILogger<FragmentService> log = null)
        {
            _chats = chats;
            _broker = broker;
            _opt = options.Value;
            _log = log;
        }

        public async Task<OpResult<FragmentAccepted>> SendAsync(Guid senderId, Guid chatId, SendFragmentRequest r, CancellationToken ct = default)
        {
            // форма запроса
            if (r == null) return Fail(OpStatus.InvalidInput, "Пустой запрос.");
            if (r.MessageId == Guid.Empty) return Fail(OpStatus.InvalidInput, "Не указан идентификатор сообщения.");
            if (r.Total < 1 || r.Total > _opt.MaxFragmentsPerMessage)
                return Fail(OpStatus.InvalidInput, $"Число фрагментов в сообщении: от 1 до {_opt.MaxFragmentsPerMessage}.");
            if (r.Index < 0 || r.Index >= r.Total)
                return Fail(OpStatus.InvalidInput, "Номер фрагмента вне диапазона 0..Total-1.");
            if (r.Payload == null || r.Payload.Length == 0)
                return Fail(OpStatus.InvalidInput, "Пустой фрагмент.");
            if (r.Payload.Length > _opt.MaxPayloadBytes)
                return Fail(OpStatus.InvalidInput, $"Фрагмент больше допустимых {_opt.MaxPayloadBytes} байт.");
            if ((r.Iv?.Length ?? 0) > MaxParamBytes || (r.Delta?.Length ?? 0) > MaxParamBytes)
                return Fail(OpStatus.InvalidInput, "Слишком длинные параметры шифрования.");

            // чат: существует, отправитель в нём участвует, чат активен
            Chat chat = await _chats.FindByIdAsync(chatId, ct);
            if (chat == null || (chat.InitiatorId != senderId && chat.PeerId != senderId))
                return Fail(OpStatus.NotFound, "Чат не найден.");
            if (chat.State != ChatState.Active)
                return Fail(OpStatus.Conflict, "Отправлять сообщения можно только в активный чат.");

            // Параметры шифрования должны подходить режиму ЭТОГО чата (ECB без IV, остальные с IV, RandomDelta ещё и с Δ)
            if (!Enum.TryParse(chat.Mode, ignoreCase: false, out CipherMode mode))
                return Fail(OpStatus.Conflict, "Параметры чата повреждены.");
            int blockSize = CipherFactory.GetBlockSize(CipherFactory.Parse(chat.Algorithm));
            var cipherParams = new CipherParams(r.Version, r.Iv, r.Delta);
            try { cipherParams.Validate(mode, blockSize); }
            catch (MessageFormatException ex) { return Fail(OpStatus.InvalidInput, ex.Message); }

            // получатель - второй участник чата
            Guid recipient = chat.InitiatorId == senderId ? chat.PeerId : chat.InitiatorId;

            var envelope = new FragmentEnvelope(chatId, r.MessageId, senderId, r.Index, r.Total,
                cipherParams.Version, cipherParams.Iv, cipherParams.Delta, r.Payload);

            // брокер         Вызов блокирующий
            try
            {
                PublishResult result = _broker.Publish(envelope, recipient);
                if (result == PublishResult.QueueMissing)
                {
                    _broker.EnsureChatQueues(chatId, new[] { chat.InitiatorId, chat.PeerId });
                    result = _broker.Publish(envelope, recipient);
                }

                switch (result)
                {
                    case PublishResult.Accepted:
                        return OpResult<FragmentAccepted>.Success(new FragmentAccepted(chatId, r.MessageId, r.Index));
                    case PublishResult.QueueFull:
                        return Fail(OpStatus.LimitReached, "Очередь получателя заполнена: он давно не забирал сообщения. Повторите позже.");
                    default:
                        return Fail(OpStatus.Unavailable, "Брокер сообщений не подтвердил приём. Повторите позже.");
                }
            }
            catch (Exception ex)
            {
                _log?.LogError(ex, "Брокер недоступен: чат {ChatId}, сообщение {MessageId}, фрагмент {Index}", chatId, r.MessageId, r.Index);
                return Fail(OpStatus.Unavailable, "Брокер сообщений недоступен. Повторите позже.");
            }
        }

        private static OpResult<FragmentAccepted> Fail(OpStatus status, string message)
            => OpResult<FragmentAccepted>.Fail(status, message);
    }
}
