namespace MyCryptoProject.ClientLogic.Storage
{
    public sealed class InMemoryLocalStore : ILocalStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, byte[]> _meta = new();
        private readonly Dictionary<Guid, LocalChat> _chats = new();
        private readonly List<LocalChat> _chatOrder = new();
        private readonly List<LocalMessage> _messages = new();

        public Task InitializeAsync(CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }

        public Task<byte[]> GetMetaAsync(string name, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate) return Task.FromResult(_meta.TryGetValue(name, out var v) ? (byte[])v.Clone() : null);
        }

        public Task SetMetaAsync(string name, byte[] value, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (value == null) throw new ArgumentNullException(nameof(value));
            lock (_gate) _meta[name] = (byte[])value.Clone();
            return Task.CompletedTask;
        }

        private static LocalChat Normalized(LocalChat chat)
        {
            var c = chat.Clone();
            c.CreatedAtUtc = LocalTime.Normalize(c.CreatedAtUtc);
            c.ClosedAtUtc = c.ClosedAtUtc.HasValue ? LocalTime.Normalize(c.ClosedAtUtc.Value) : null;
            return c;
        }

        public Task<bool> AddChatAsync(LocalChat chat, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (chat == null) throw new ArgumentNullException(nameof(chat));
            lock (_gate)
            {
                if (_chats.ContainsKey(chat.ChatId)) return Task.FromResult(false);
                var c = Normalized(chat);
                _chats[c.ChatId] = c;
                _chatOrder.Add(c);
                return Task.FromResult(true);
            }
        }

        public Task<LocalChat> GetChatAsync(Guid chatId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate) return Task.FromResult(_chats.TryGetValue(chatId, out var c) ? c.Clone() : null);
        }

        public Task<IReadOnlyList<LocalChat>> GetChatsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
                return Task.FromResult<IReadOnlyList<LocalChat>>(_chatOrder.OrderBy(c => c.CreatedAtUtc).Select(c => c.Clone()).ToList());
        }

        public Task<bool> ActivateChatAsync(Guid chatId, byte[] keyBlob, byte[] peerPublicKey, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (keyBlob == null) throw new ArgumentNullException(nameof(keyBlob));
            lock (_gate)
            {
                if (!_chats.TryGetValue(chatId, out var c) || c.State != LocalChatState.Pending) return Task.FromResult(false);
                c.KeyBlob = (byte[])keyBlob.Clone();
                c.SecretBlob = null;
                c.PeerPublicKey = (byte[])peerPublicKey?.Clone();
                c.State = LocalChatState.Active;
                return Task.FromResult(true);
            }
        }

        public Task<int> CloseChatAsync(Guid chatId, DateTime closedAtUtc, string reason, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!_chats.TryGetValue(chatId, out var c)) return Task.FromResult(0);
                c.State = LocalChatState.Closed;
                c.ClosedAtUtc ??= LocalTime.Normalize(closedAtUtc);
                c.SecretBlob = null;
                c.KeyBlob = null;
                int n = 0;
                foreach (var m in _messages)
                    if (m.ChatId == chatId && IsUnfinished(m.Status)) { m.Status = MessageStatus.Failed; m.Error = reason; n++; }
                return Task.FromResult(n);
            }
        }

        private static bool IsUnfinished(MessageStatus s) =>
            s == MessageStatus.Sending || s == MessageStatus.Receiving || s == MessageStatus.Decrypting;

        public Task<bool> DeleteChatAsync(Guid chatId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                bool had = _chats.Remove(chatId, out var c);
                if (had) _chatOrder.Remove(c);
                _messages.RemoveAll(m => m.ChatId == chatId);
                return Task.FromResult(had);
            }
        }

        public Task<bool> AddMessageAsync(LocalMessage message, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (message == null) throw new ArgumentNullException(nameof(message));
            lock (_gate)
            {
                if (_messages.Any(m => m.MessageId == message.MessageId)) return Task.FromResult(false);
                var m2 = message.Clone();
                m2.SentAtUtc = LocalTime.Normalize(m2.SentAtUtc);
                _messages.Add(m2);
                return Task.FromResult(true);
            }
        }

        public Task<LocalMessage> GetMessageAsync(Guid messageId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate) return Task.FromResult(_messages.FirstOrDefault(m => m.MessageId == messageId)?.Clone());
        }

        public Task<IReadOnlyList<LocalMessage>> GetMessagesAsync(Guid chatId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
                return Task.FromResult<IReadOnlyList<LocalMessage>>(
                    _messages.Where(m => m.ChatId == chatId).OrderBy(m => m.SentAtUtc).Select(m => m.Clone()).ToList());   // OrderBy устойчив
        }

        public Task<IReadOnlyList<LocalMessage>> GetMessagesByStatusAsync(IReadOnlyCollection<MessageStatus> statuses, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
                return Task.FromResult<IReadOnlyList<LocalMessage>>(
                    _messages.Where(m => statuses.Contains(m.Status)).Select(m => m.Clone()).ToList());
        }

        public Task<bool> UpdateMessageAsync(LocalMessage message, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (message == null) throw new ArgumentNullException(nameof(message));
            lock (_gate)
            {
                var m = _messages.FirstOrDefault(x => x.MessageId == message.MessageId);
                if (m == null) return Task.FromResult(false);
                m.Kind = message.Kind;
                m.SentAtUtc = LocalTime.Normalize(message.SentAtUtc);
                m.Text = message.Text;
                m.FileName = message.FileName;
                m.MimeType = message.MimeType;
                m.FileSize = message.FileSize;
                m.RelativePath = message.RelativePath;
                m.Status = message.Status;
                m.Error = message.Error;
                return Task.FromResult(true);
            }
        }

        public Task<int> MarkMessagesAsync(IReadOnlyCollection<MessageStatus> from, MessageStatus to, string error, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                int n = 0;
                foreach (var m in _messages)
                    if (from.Contains(m.Status)) { m.Status = to; m.Error = error; n++; }
                return Task.FromResult(n);
            }
        }
    }
}
