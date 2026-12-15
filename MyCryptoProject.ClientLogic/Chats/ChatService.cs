using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;

namespace MyCryptoProject.ClientLogic.Chats
{
    public sealed class ChatService : IDisposable
    {
        private readonly ApiClient _api;
        private readonly ILocalStore _store;
        private readonly KeyStore _keys;
        private readonly ChatKeyAgreement _agreement;
        private readonly AppSession _session;
        private readonly ReceivePipeline _receive;
        private readonly ChatServiceOptions _opt;
        private readonly TimeProvider _time;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _lock = new();
        private Dictionary<Guid, ChatInfo> _invitations = new();
        private CancellationTokenSource _pollCts;
        private Task _pollTask;
        private bool _disposed;

        public event EventHandler ChatsChanged;
        public event EventHandler<InvitationEventArgs> InvitationReceived;
        public event EventHandler<ChatIdEventArgs> ChatActivated;
        public event EventHandler<ChatClosedEventArgs> ChatClosed;

        public ChatService(ApiClient api, ILocalStore store, KeyStore keys, AppSession session,
            ReceivePipeline receive = null, ChatServiceOptions options = null, TimeProvider timeProvider = null)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _receive = receive;
            _opt = options ?? new ChatServiceOptions();
            _opt.Validate();
            _time = timeProvider ?? TimeProvider.System;
            _agreement = new ChatKeyAgreement(store, keys);
            _session.Ended += OnSessionEnded;
        }

        public IReadOnlyList<ChatInfo> Invitations
        {
            get { lock (_lock) return _invitations.Values.OrderBy(c => c.CreatedAtUtc).ToList(); }
        }

        public Task<IReadOnlyList<LocalChat>> GetChatsAsync(CancellationToken ct = default) => _store.GetChatsAsync(ct);



        public async Task<ChatResult<LocalChat>> CreateChatAsync(string peerLogin, CipherAlgorithm algorithm, CipherMode mode,
            PaddingMode padding, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(peerLogin))
                return ChatResult<LocalChat>.Fail(ChatCodes.InvalidInput, "Укажите логин собеседника.");
            if (!_session.IsAuthenticated)
                return ChatResult<LocalChat>.Fail(ApiCodes.Unauthorized, "Сеанс завершён: войдите снова.");

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            InitiatorHandshake hs = null;
            try
            {
                hs = ChatKeyAgreement.StartInitiator();
                byte[] publicKey = (byte[])hs.PublicKey.Clone();

                var request = new CreateChatRequest(peerLogin.Trim(), CipherFactory.ToName(algorithm), mode.ToString(), padding.ToString(),
                    ChatConstants.DhGroupModp2048, publicKey);
                var created = await _api.CreateChatAsync(request, ct).ConfigureAwait(false);
                if (!created.IsOk) return ChatResult<LocalChat>.Fail(created.Error.Code, Text(created.Error));
                ChatInfo info = created.Value;

                var row = new LocalChat
                {
                    ChatId = info.ChatId, PeerId = info.PeerId, PeerLogin = info.PeerLogin, Role = LocalChatRole.Initiator,
                    Algorithm = algorithm, Mode = mode, Padding = padding, State = LocalChatState.Pending,
                    MyPublicKey = publicKey, CreatedAtUtc = _time.GetUtcNow().UtcDateTime
                };

                bool saved = false;
                try { saved = await _agreement.SaveInitiatorChatAsync(row, hs, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { saved = false; }

                if (!saved)
                {
                    // Чат уже создан на сервере, а у нас его нет
                    await TryCloseOnServerAsync(info.ChatId).ConfigureAwait(false);
                    return ChatResult<LocalChat>.Fail(ChatCodes.LocalError, "Не удалось сохранить чат на этом устройстве. Приглашение отозвано.");
                }

                LocalChat stored = await _store.GetChatAsync(info.ChatId, CancellationToken.None).ConfigureAwait(false) ?? row;
                var result = ChatResult<LocalChat>.Ok(stored);
                RaiseChatsChanged();
                return result;
            }
            finally
            {
                hs?.Wipe();
                _gate.Release();
            }
        }

        // принять и отклонить

        public async Task<ChatResult<LocalChat>> AcceptAsync(Guid chatId, CancellationToken ct = default)
        {
            if (!_session.IsAuthenticated)
                return ChatResult<LocalChat>.Fail(ApiCodes.Unauthorized, "Сеанс завершён: войдите снова.");

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            InviteeHandshake inv = null;
            try
            {
                var got = await _api.GetChatAsync(chatId, ct).ConfigureAwait(false);
                if (!got.IsOk) return ChatResult<LocalChat>.Fail(got.Error.Code, Text(got.Error));
                ChatInfo info = got.Value;

                if (info.PeerId != _session.UserId)
                    return ChatResult<LocalChat>.Fail(ChatCodes.NotInvitee, "Это приглашение адресовано не вам.");
                if (info.State != ChatStates.Pending)
                    return ChatResult<LocalChat>.Fail("conflict", "Приглашение уже не действует.");
                if (await _store.GetChatAsync(chatId, ct).ConfigureAwait(false) != null)
                    return ChatResult<LocalChat>.Fail("conflict", "Этот чат уже есть на этом устройстве.");

                if (!TryParse(info, out CipherAlgorithm alg, out CipherMode mode, out PaddingMode pad))
                    return ChatResult<LocalChat>.Fail(ChatCodes.Unsupported, "Приглашение использует неподдерживаемые параметры шифрования.");

                try { inv = ChatKeyAgreement.AcceptInvitation(chatId, alg, info.GroupId, info.InitiatorPublicKey); }
                catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException || ex is ArgumentException || ex is NotSupportedException)
                {
                    return ChatResult<LocalChat>.Fail(ChatCodes.InvalidInput, "Собеседник прислал недопустимое открытое значение. Приглашение лучше отклонить.");
                }
                byte[] publicKey = (byte[])inv.PublicKey.Clone();

                var row = new LocalChat
                {
                    ChatId = chatId, PeerId = info.InitiatorId, PeerLogin = info.InitiatorLogin, Role = LocalChatRole.Invitee,
                    Algorithm = alg, Mode = mode, Padding = pad, State = LocalChatState.Pending,
                    MyPublicKey = publicKey, CreatedAtUtc = _time.GetUtcNow().UtcDateTime
                };

                // Ключ сохраняем РАНЬШЕ, чем сообщаем серверу B
                bool saved = false;
                try { saved = await _agreement.SaveInviteeChatAsync(row, inv, info.InitiatorPublicKey, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { saved = false; }
                if (!saved)
                    return ChatResult<LocalChat>.Fail(ChatCodes.LocalError, "Не удалось сохранить ключ чата на этом устройстве. Приглашение не принято.");

                var sent = await _api.AcceptChatAsync(chatId, publicKey, ct).ConfigureAwait(false);
                if (!sent.IsOk)
                {
                    if (sent.Error.IsTransient)
                    {
                        RaiseChatsChanged();
                        return ChatResult<LocalChat>.Fail(sent.Error.Code, Text(sent.Error) + " Принятие будет отправлено автоматически.", willRetry: true);
                    }
                    await _store.DeleteChatAsync(chatId, CancellationToken.None).ConfigureAwait(false);
                    RemoveInvitation(chatId);
                    RaiseChatsChanged();
                    return ChatResult<LocalChat>.Fail(sent.Error.Code, Text(sent.Error));
                }

                RemoveInvitation(chatId);
                LocalChat stored = await _store.GetChatAsync(chatId, CancellationToken.None).ConfigureAwait(false) ?? row;
                RaiseChatsChanged();
                return ChatResult<LocalChat>.Ok(stored);
            }
            finally
            {
                inv?.Wipe();
                _gate.Release();
            }
        }

        public async Task<ChatResult> RejectAsync(Guid chatId, CancellationToken ct = default)
        {
            if (!_session.IsAuthenticated) return ChatResult.Fail(ApiCodes.Unauthorized, "Сеанс завершён: войдите снова.");
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var r = await _api.RejectChatAsync(chatId, ct).ConfigureAwait(false);
                if (!r.IsOk && !IsAlreadyGone(r.Error)) return ChatResult.Fail(r.Error.Code, Text(r.Error));
                RemoveInvitation(chatId);
                RaiseChatsChanged();
                return ChatResult.Ok();
            }
            finally { _gate.Release(); }
        }

        // закрыть . ключ стирается сразу
        public async Task<ChatResult> CloseAsync(Guid chatId, CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                LocalChat chat = await _store.GetChatAsync(chatId, ct).ConfigureAwait(false);
                if (chat == null) return ChatResult.Fail(ChatCodes.NotFound, "Чат не найден.");

                bool willRetry = false;
                if (_session.IsAuthenticated)
                {
                    var r = await _api.CloseChatAsync(chatId, ct).ConfigureAwait(false);
                    if (!r.IsOk && !IsAlreadyGone(r.Error)) willRetry = true;
                }
                else willRetry = true;

                if (chat.State != LocalChatState.Closed)
                    await CloseLocalAsync(chat, "Чат закрыт вами.").ConfigureAwait(false);
                RaiseChatsChanged();
                return willRetry ? new ChatResult { WillRetry = true } : ChatResult.Ok();
            }
            finally { _gate.Release(); }
        }

        // подключиться и отключиться

        public Task<ChatResult> ConnectAsync(Guid chatId, CancellationToken ct = default) => SetConnectedAsync(chatId, true, ct);
        public Task<ChatResult> DisconnectAsync(Guid chatId, CancellationToken ct = default) => SetConnectedAsync(chatId, false, ct);

        private async Task<ChatResult> SetConnectedAsync(Guid chatId, bool connect, CancellationToken ct)
        {
            LocalChat chat = await _store.GetChatAsync(chatId, ct).ConfigureAwait(false);
            if (chat == null) return ChatResult.Fail(ChatCodes.NotFound, "Чат не найден.");
            if (chat.State != LocalChatState.Active) return ChatResult.Fail(MessagingCodes.ChatNotActive, "Чат ещё не активен или закрыт.");
            var r = connect ? await _api.ConnectChatAsync(chatId, ct).ConfigureAwait(false) : await _api.DisconnectChatAsync(chatId, ct).ConfigureAwait(false);
            return r.IsOk ? ChatResult.Ok() : ChatResult.Fail(r.Error.Code, Text(r.Error));
        }

        // отпечаток ключа
        public async Task<string> GetFingerprintAsync(Guid chatId, CancellationToken ct = default)
        {
            LocalChat chat = await _store.GetChatAsync(chatId, ct).ConfigureAwait(false);
            if (chat == null || chat.State == LocalChatState.Pending || chat.MyPublicKey == null || chat.PeerPublicKey == null) return null;
            return DiffieHellman.Fingerprint(chat.MyPublicKey, chat.PeerPublicKey);
        }

        // опрос сервера

        public void StartPolling()
        {
            lock (_lock)
            {
                if (_disposed || _pollTask != null) return;
                _pollCts = new CancellationTokenSource();
                CancellationToken token = _pollCts.Token;
                _pollTask = Task.Run(() => PollLoopAsync(token));
            }
        }

        public async Task StopPollingAsync()
        {
            Task task; CancellationTokenSource cts;
            lock (_lock) { task = _pollTask; cts = _pollCts; _pollTask = null; _pollCts = null; }
            if (task == null) return;
            try { cts.Cancel(); await task.ConfigureAwait(false); } catch (OperationCanceledException) { }
            cts.Dispose();
        }

        private async Task PollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await PollOnceAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception) { /* опрос не должен умирать из-за одной неудачи */ }

                try { await Task.Delay(_opt.PollInterval, _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }


        public async Task<PollResult> PollOnceAsync(CancellationToken ct = default)
        {
            if (_disposed) return PollResult.Fail(ChatCodes.Disposed);
            if (!_session.IsAuthenticated) return PollResult.Fail(ApiCodes.Unauthorized);

            var after = new List<Action>();
            PollResult result;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try { result = await PollCoreAsync(after, ct).ConfigureAwait(false); }
            finally { _gate.Release(); }

            foreach (Action a in after)
            {
                try { a(); } catch { /* ошибка обработчика окна не должна ломать опрос */ }
            }
            return result;
        }

        private async Task<PollResult> PollCoreAsync(List<Action> after, CancellationToken ct)
        {
            var listed = await _api.GetChatsAsync(ct).ConfigureAwait(false);
            if (!listed.IsOk) return PollResult.Fail(listed.Error.Code);

            Guid me = _session.UserId;
            var server = new Dictionary<Guid, ChatInfo>();
            foreach (ChatInfo c in listed.Value) server[c.ChatId] = c;
            IReadOnlyList<LocalChat> local = await _store.GetChatsAsync(ct).ConfigureAwait(false);
            var localIds = new HashSet<Guid>(local.Select(l => l.ChatId));
            int changes = 0;

            var invited = listed.Value.Where(c => c.State == ChatStates.Pending && c.PeerId == me && !localIds.Contains(c.ChatId)).ToList();
            bool invitationsChanged;
            List<ChatInfo> fresh;
            lock (_lock)
            {
                fresh = invited.Where(c => !_invitations.ContainsKey(c.ChatId)).ToList();
                invitationsChanged = fresh.Count > 0 || _invitations.Count != invited.Count || invited.Any(c => !_invitations.ContainsKey(c.ChatId));
                _invitations = invited.ToDictionary(c => c.ChatId);
            }
            foreach (ChatInfo c in fresh) { ChatInfo copy = c; after.Add(() => InvitationReceived?.Invoke(this, new InvitationEventArgs(copy))); }


            foreach (ChatInfo c in listed.Value.Where(c => c.State == ChatStates.Pending && c.InitiatorId == me && !localIds.Contains(c.ChatId)))
                await _api.CloseChatAsync(c.ChatId, ct).ConfigureAwait(false);


            foreach (LocalChat l in local)
            {
                server.TryGetValue(l.ChatId, out ChatInfo s);
                bool serverClosed = s == null || s.State == ChatStates.Closed;

                if (l.State == LocalChatState.Pending)
                {
                    if (serverClosed)
                    {
                        await CloseLocalAsync(l, "Собеседник не принял приглашение или чат закрыт.").ConfigureAwait(false);
                        Guid id = l.ChatId; after.Add(() => ChatClosed?.Invoke(this, new ChatClosedEventArgs(id, "Собеседник не принял приглашение или чат закрыт.")));
                        changes++;
                    }
                    else if (s.State == ChatStates.Active)
                    {
                        bool done = false;
                        try { done = await _agreement.CompleteInitiatorAsync(l.ChatId, s.PeerPublicKey, ct).ConfigureAwait(false); }
                        catch (System.Security.Cryptography.CryptographicException)
                        {
                            await _api.CloseChatAsync(l.ChatId, ct).ConfigureAwait(false);
                            const string why = "Собеседник прислал недопустимое открытое значение: обмен ключами отменён.";
                            await CloseLocalAsync(l, why).ConfigureAwait(false);
                            Guid id = l.ChatId; after.Add(() => ChatClosed?.Invoke(this, new ChatClosedEventArgs(id, why)));
                            changes++;
                        }
                        if (done)
                        {
                            Guid id = l.ChatId; after.Add(() => ChatActivated?.Invoke(this, new ChatIdEventArgs(id)));
                            changes++;
                        }
                    }
                }
                else if (l.State == LocalChatState.Active)
                {
                    if (serverClosed)
                    {
                        await CloseLocalAsync(l, "Чат закрыт собеседником.").ConfigureAwait(false);
                        Guid id = l.ChatId; after.Add(() => ChatClosed?.Invoke(this, new ChatClosedEventArgs(id, "Чат закрыт собеседником.")));
                        changes++;
                    }
                    else if (l.Role == LocalChatRole.Invitee && s.State == ChatStates.Pending)
                    {
                        var r = await _api.AcceptChatAsync(l.ChatId, l.MyPublicKey, ct).ConfigureAwait(false);
                        if (r.IsOk) changes++;
                    }
                }
                else if (!serverClosed)
                {
                    await _api.CloseChatAsync(l.ChatId, ct).ConfigureAwait(false);
                }
            }

            if (changes > 0 || invitationsChanged) after.Add(() => ChatsChanged?.Invoke(this, EventArgs.Empty));
            return PollResult.Ok(changes);
        }



        private async Task CloseLocalAsync(LocalChat chat, string reason)
        {
            await _keys.CloseChatAsync(chat.ChatId, _time.GetUtcNow().UtcDateTime, reason, CancellationToken.None).ConfigureAwait(false);
            if (_receive != null) await _receive.OnChatClosedAsync(chat.ChatId).ConfigureAwait(false);
        }

        private async Task TryCloseOnServerAsync(Guid chatId)
        {
            try { await _api.CloseChatAsync(chatId, CancellationToken.None).ConfigureAwait(false); } catch { }
        }

        private void RemoveInvitation(Guid chatId) { lock (_lock) _invitations.Remove(chatId); }

        private void RaiseChatsChanged()
        {
            try { ChatsChanged?.Invoke(this, EventArgs.Empty); } catch { }
        }


        private static bool IsAlreadyGone(ApiFailure f) => f.Code == "not_found" || f.Code == "conflict" || f.Code == "forbidden";

        private static bool TryParse(ChatInfo info, out CipherAlgorithm alg, out CipherMode mode, out PaddingMode pad)
        {
            alg = default; mode = default; pad = default;
            try { alg = CipherFactory.Parse(info.Algorithm); } catch (ArgumentException) { return false; }
            return Enum.TryParse(info.Mode, true, out mode) && Enum.IsDefined(mode) && Enum.TryParse(info.Padding, true, out pad) && Enum.IsDefined(pad);
        }


        public static string Text(ApiFailure f) => f.Code switch
        {
            ApiCodes.Network => "Нет связи с сервером.",
            ApiCodes.Timeout => "Сервер не ответил вовремя.",
            "unavailable" => "Сервер временно недоступен.",
            ApiCodes.Unauthorized => "Сеанс завершён: войдите снова.",
            _ => string.IsNullOrWhiteSpace(f.Message) ? "Ошибка (" + f.Code + ")." : f.Message
        };

        private void OnSessionEnded(object sender, SessionEndedEventArgs e) => _ = StopPollingAsync();

        public void Dispose()
        {
            lock (_lock) { if (_disposed) return; _disposed = true; }
            _session.Ended -= OnSessionEnded;
            try { StopPollingAsync().GetAwaiter().GetResult(); } catch { }
        }
    }
}
