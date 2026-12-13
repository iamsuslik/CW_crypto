using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Services
{
    public sealed class ChatService
    {
        private readonly IChatStore _chats;
        private readonly IContactStore _contacts;
        private readonly IUserStore _users;
        private readonly TimeProvider _time;
        private readonly ChatOptions _opt;
        private readonly IReadOnlyList<IChatLifecycleObserver> _observers;
        private readonly ILogger<ChatService> _log;

        private static readonly DhGroup Group = DhGroup.Modp2048;

        public ChatService(IChatStore chats, IContactStore contacts, IUserStore users,
            TimeProvider time, IOptions<ChatOptions> options,
            IEnumerable<IChatLifecycleObserver> observers = null, ILogger<ChatService> log = null)
        {
            _chats = chats;
            _contacts = contacts;
            _users = users;
            _time = time;
            _opt = options.Value;
            _observers = observers?.ToList() ?? new List<IChatLifecycleObserver>();
            _log = log;
        }

        private DateTime Now => _time.GetUtcNow().UtcDateTime;


        public async Task<OpResult<ChatInfo>> CreateAsync(Guid userId, CreateChatRequest request, CancellationToken ct = default)
        {
            if (request == null)
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, "Пустой запрос.");

            string peerKey = ContactService.NormalizeLogin(request.PeerLogin);
            if (peerKey == null)
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, "Укажите логин собеседника.");

            CipherAlgorithm algorithm;
            try { algorithm = CipherFactory.Parse(request.Algorithm); }
            catch (ArgumentException)
            {
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, "Неизвестный алгоритм. Допустимо: RC6, Twofish.");
            }
            if (!TryParseEnum(request.Mode, out CipherMode mode))
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput,
                    "Неизвестный режим. Допустимо: " + string.Join(", ", Enum.GetNames<CipherMode>()) + ".");
            if (!TryParseEnum(request.Padding, out PaddingMode padding))
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput,
                    "Неизвестная набивка. Допустимо: " + string.Join(", ", Enum.GetNames<PaddingMode>()) + ".");
            if (!string.Equals(request.GroupId?.Trim(), ChatConstants.DhGroupModp2048, StringComparison.OrdinalIgnoreCase))
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, "Неподдерживаемая группа DH. Допустимо: " + ChatConstants.DhGroupModp2048 + ".");
            if (request.PublicKey == null || request.PublicKey.Length != Group.ByteLength)
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, $"Открытое значение должно занимать {Group.ByteLength} байт.");

            await MaintainAsync(ct);

            //  Права и лимиты
            User peer = await _users.FindByLoginKeyAsync(peerKey, ct);
            if (peer == null)
                return OpResult<ChatInfo>.Fail(OpStatus.NotFound, "Пользователь с таким логином не найден.");
            if (peer.Id == userId)
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, "Нельзя создать чат с самим собой.");
            if (!await _contacts.ExistsAsync(userId, peer.Id, ct))
                return OpResult<ChatInfo>.Fail(OpStatus.Forbidden, "Сначала добавьте пользователя в контакты.");
            if (await _chats.CountOpenForUserAsync(userId, ct) >= _opt.MaxOpenChatsPerUser)
                return OpResult<ChatInfo>.Fail(OpStatus.LimitReached, $"Достигнут предел открытых чатов ({_opt.MaxOpenChatsPerUser}).");

            // проверка значения DH (степень по модулю p)
            if (!IsAcceptablePublicKey(request.PublicKey))
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, "Недопустимое открытое значение Диффи-Хеллмана.");

            var chat = new Chat
            {
                Id = Guid.NewGuid(),
                InitiatorId = userId,
                PeerId = peer.Id,
                Algorithm = CipherFactory.ToName(algorithm),
                Mode = mode.ToString(),
                Padding = padding.ToString(),
                GroupId = ChatConstants.DhGroupModp2048,
                InitiatorPublicKey = (byte[])request.PublicKey.Clone(),
                PeerPublicKey = null,
                State = ChatState.Pending,
                CreatedAtUtc = Now
            };
            await _chats.AddAsync(chat, ct);

            return OpResult<ChatInfo>.Success(await ToInfoAsync(chat, null, ct));
        }


        public async Task<IReadOnlyList<ChatInfo>> ListAsync(Guid userId, CancellationToken ct = default)
        {
            await MaintainAsync(ct);
            var logins = new Dictionary<Guid, string>();
            var result = new List<ChatInfo>();
            foreach (Chat c in await _chats.ListForUserAsync(userId, ct))
                result.Add(await ToInfoAsync(c, logins, ct));
            return result;
        }

        public async Task<OpResult<ChatInfo>> GetAsync(Guid userId, Guid chatId, CancellationToken ct = default)
        {
            await MaintainAsync(ct);
            Chat chat = await LoadForParticipantAsync(chatId, userId, ct);
            return chat == null ? NotFound() : OpResult<ChatInfo>.Success(await ToInfoAsync(chat, null, ct));
        }


        public async Task<OpResult<ChatInfo>> AcceptAsync(Guid userId, Guid chatId, byte[] publicKey, CancellationToken ct = default)
        {
            await MaintainAsync(ct);
            Chat chat = await LoadForParticipantAsync(chatId, userId, ct);
            if (chat == null) return NotFound();

            if (chat.PeerId != userId)
                return OpResult<ChatInfo>.Fail(OpStatus.Forbidden, "Принять приглашение может только приглашённый.");
            if (chat.State == ChatState.Active)
                return OpResult<ChatInfo>.Fail(OpStatus.Conflict, "Приглашение уже принято.");
            if (chat.State == ChatState.Closed)
                return OpResult<ChatInfo>.Fail(OpStatus.Conflict, "Чат закрыт или приглашение просрочено.");

            if (publicKey == null || publicKey.Length != Group.ByteLength)
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, $"Открытое значение должно занимать {Group.ByteLength} байт.");
            if (!IsAcceptablePublicKey(publicKey))
                return OpResult<ChatInfo>.Fail(OpStatus.InvalidInput, "Недопустимое открытое значение Диффи-Хеллмана.");

            if (!await _chats.TryAcceptAsync(chatId, userId, (byte[])publicKey.Clone(), ct))
                return OpResult<ChatInfo>.Fail(OpStatus.Conflict, "Приглашение уже принято или чат закрыт.");

            OpResult<ChatInfo> accepted = await ReloadAsync(chatId, ct);
            if (accepted.IsOk) await NotifyAsync(o => o.OnChatActivatedAsync(accepted.Value, ct));
            return accepted;
        }

        public async Task<OpResult<ChatInfo>> RejectAsync(Guid userId, Guid chatId, CancellationToken ct = default)
        {
            await MaintainAsync(ct);
            Chat chat = await LoadForParticipantAsync(chatId, userId, ct);
            if (chat == null) return NotFound();

            if (chat.PeerId != userId)
                return OpResult<ChatInfo>.Fail(OpStatus.Forbidden, "Отклонить приглашение может только приглашённый. Свой чат можно закрыть.");
            if (chat.State != ChatState.Pending)
                return OpResult<ChatInfo>.Fail(OpStatus.Conflict, "Отклонить можно только ожидающее приглашение.");

            if (!await _chats.TryCloseAsync(chatId, Now, pendingOnly: true, ct))
                return OpResult<ChatInfo>.Fail(OpStatus.Conflict, "Приглашение уже принято или чат закрыт.");

            OpResult<ChatInfo> rejected = await ReloadAsync(chatId, ct);
            if (rejected.IsOk) await NotifyAsync(o => o.OnChatClosedAsync(rejected.Value, ct));
            return rejected;
        }

        public async Task<OpResult<ChatInfo>> CloseAsync(Guid userId, Guid chatId, CancellationToken ct = default)
        {
            await MaintainAsync(ct);
            Chat chat = await LoadForParticipantAsync(chatId, userId, ct);
            if (chat == null) return NotFound();

            bool closedNow = false;
            if (chat.State != ChatState.Closed)
                closedNow = await _chats.TryCloseAsync(chatId, Now, pendingOnly: false, ct);

            OpResult<ChatInfo> closed = await ReloadAsync(chatId, ct);
            if (closedNow && closed.IsOk) await NotifyAsync(o => o.OnChatClosedAsync(closed.Value, ct));
            return closed;
        }


        public async Task<OpResult<ChatInfo>> ConnectAsync(Guid userId, Guid chatId, CancellationToken ct = default)
        {
            await MaintainAsync(ct);
            Chat chat = await LoadForParticipantAsync(chatId, userId, ct);
            if (chat == null) return NotFound();

            if (chat.State != ChatState.Active)
                return OpResult<ChatInfo>.Fail(OpStatus.Conflict, "Подключиться можно только к активному чату.");
            if (!await _chats.TrySetConnectedAsync(chatId, userId, true, ct))
                return OpResult<ChatInfo>.Fail(OpStatus.Conflict, "Чат уже не активен.");

            OpResult<ChatInfo> connected = await ReloadAsync(chatId, ct);
            if (connected.IsOk) await NotifyAsync(o => o.OnParticipantConnectionChangedAsync(connected.Value, userId, true, ct));
            return connected;
        }

        public async Task<OpResult<ChatInfo>> DisconnectAsync(Guid userId, Guid chatId, CancellationToken ct = default)
        {
            await MaintainAsync(ct);
            Chat chat = await LoadForParticipantAsync(chatId, userId, ct);
            if (chat == null) return NotFound();

            bool wasActive = chat.State == ChatState.Active;
            if (wasActive)
                await _chats.TrySetConnectedAsync(chatId, userId, false, ct);

            OpResult<ChatInfo> disconnected = await ReloadAsync(chatId, ct);
            if (wasActive && disconnected.IsOk)
                await NotifyAsync(o => o.OnParticipantConnectionChangedAsync(disconnected.Value, userId, false, ct));
            return disconnected;
        }

        private async Task NotifyAsync(Func<IChatLifecycleObserver, Task> action)
        {
            foreach (IChatLifecycleObserver observer in _observers)
            {
                try { await action(observer); }
                catch (Exception ex)
                {
                    _log?.LogWarning(ex, "Подписчик {Observer} не обработал событие чата", observer.GetType().Name);
                }
            }
        }

        private static OpResult<ChatInfo> NotFound()
            => OpResult<ChatInfo>.Fail(OpStatus.NotFound, "Чат не найден.");



        private async Task<Chat> LoadForParticipantAsync(Guid chatId, Guid userId, CancellationToken ct)
        {
            Chat chat = await _chats.FindByIdAsync(chatId, ct);
            if (chat == null || (chat.InitiatorId != userId && chat.PeerId != userId)) return null;
            return chat;
        }

        private async Task<OpResult<ChatInfo>> ReloadAsync(Guid chatId, CancellationToken ct)
        {
            Chat chat = await _chats.FindByIdAsync(chatId, ct);
            return chat == null ? NotFound() : OpResult<ChatInfo>.Success(await ToInfoAsync(chat, null, ct));
        }

        private async Task MaintainAsync(CancellationToken ct)
        {
            DateTime now = Now;
            await _chats.CloseStalePendingAsync(now.AddDays(-_opt.InviteLifetimeDays), now, ct);
            await _chats.DeleteClosedBeforeAsync(now.AddDays(-_opt.ClosedRetentionDays), ct);
        }

        private async Task<ChatInfo> ToInfoAsync(Chat c, Dictionary<Guid, string> cache, CancellationToken ct)
        {
            cache ??= new Dictionary<Guid, string>();
            string initiator = await LoginAsync(c.InitiatorId, cache, ct);
            string peer = await LoginAsync(c.PeerId, cache, ct);

            string state = c.State switch
            {
                ChatState.Pending => ChatStates.Pending,
                ChatState.Active => ChatStates.Active,
                _ => ChatStates.Closed
            };

            return new ChatInfo(
                c.Id, c.InitiatorId, initiator, c.PeerId, peer,
                c.Algorithm, c.Mode, c.Padding, c.GroupId, state,
                c.InitiatorPublicKey, c.PeerPublicKey,
                c.InitiatorConnected, c.PeerConnected,
                DateTime.SpecifyKind(c.CreatedAtUtc, DateTimeKind.Utc),
                c.ClosedAtUtc.HasValue ? DateTime.SpecifyKind(c.ClosedAtUtc.Value, DateTimeKind.Utc) : null);
        }

        private async Task<string> LoginAsync(Guid userId, Dictionary<Guid, string> cache, CancellationToken ct)
        {
            if (cache.TryGetValue(userId, out string login)) return login;
            login = (await _users.FindByIdAsync(userId, ct))?.Login ?? "";
            cache[userId] = login;
            return login;
        }


        private static bool IsAcceptablePublicKey(byte[] key)
        {
            var y = new BigInteger(key, isUnsigned: true, isBigEndian: true);
            return DiffieHellman.IsValidPublicKey(Group, y);
        }

        private static bool TryParseEnum<T>(string text, out T value) where T : struct, Enum
        {
            value = default;
            string s = text?.Trim();
            if (string.IsNullOrEmpty(s)) return false;
            foreach (string name in Enum.GetNames<T>())
                if (string.Equals(name, s, StringComparison.OrdinalIgnoreCase))
                {
                    value = Enum.Parse<T>(name);
                    return true;
                }
            return false;
        }
    }
}
