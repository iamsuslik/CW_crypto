using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Messaging;

namespace MyCryptoProject.ClientLogic.Messaging
{
    public enum FragmentOutcome
    {
        Ack,
        Retry
    }


    public sealed class ReceivePipeline : IAsyncDisposable
    {
        private readonly ILocalStore _store;
        private readonly KeyStore _keys;
        private readonly UserDataPaths _paths;
        private readonly MessagingOptions _opt;
        private readonly TimeProvider _time;

        private readonly object _gate = new();
        private readonly Dictionary<Guid, FragmentAssembler> _assemblers = new();
        private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
        private readonly ConcurrentDictionary<Guid, Guid> _chatOf = new();
        private readonly Channel<(Guid ChatId, AssembledMessage Message)> _queue =
            Channel.CreateUnbounded<(Guid, AssembledMessage)>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _workers = new();
        private bool _started;
        private bool _disposed;

        public event EventHandler<MessageChangedEventArgs> MessageChanged;
        public event EventHandler<MessageProgress> ProgressChanged;

        public ReceivePipeline(ILocalStore store, KeyStore keys, UserDataPaths paths, MessagingOptions options = null, TimeProvider timeProvider = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _opt = options ?? new MessagingOptions();
            _opt.Validate();
            _time = timeProvider ?? TimeProvider.System;
        }



        public async Task StartAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(ReceivePipeline));
                if (_started) return;
                _started = true;
            }
            for (int i = 0; i < _opt.MaxConcurrentDecryptions; i++)
                _workers.Add(Task.Run(() => WorkerAsync(_stop.Token)));

            if (Directory.Exists(_paths.TempRoot))
                foreach (string f in Directory.GetFiles(_paths.TempRoot, "*.dec")) TryDelete(f);

            foreach (LocalChat chat in await _store.GetChatsAsync(ct).ConfigureAwait(false))
            {
                if (chat.State != LocalChatState.Active) continue;
                FragmentAssembler asm = GetAssembler(chat.ChatId);
                foreach (AssembledMessage m in asm.Recover())
                {
                    _chatOf[m.MessageId] = chat.ChatId;
                    await SetStatusAsync(m.MessageId, MessageStatus.Decrypting, null, ct).ConfigureAwait(false);
                    await _queue.Writer.WriteAsync((chat.ChatId, m), ct).ConfigureAwait(false);
                }
            }

            var stale = await _store.GetMessagesByStatusAsync(new[] { MessageStatus.Receiving, MessageStatus.Decrypting }, ct).ConfigureAwait(false);
            foreach (LocalMessage row in stale)
            {
                if (_chatOf.ContainsKey(row.MessageId)) continue;
                if (Directory.Exists(Path.Combine(_paths.IncomingDir(row.ChatId), row.MessageId.ToString("N")))) continue;
                row.Status = MessageStatus.Failed;
                row.Error = "Приём прерван перезапуском программы: данные потеряны.";
                await _store.UpdateMessageAsync(row, ct).ConfigureAwait(false);
                Raise(row.ChatId, row.MessageId);
            }
        }


        public async Task<int> PurgeExpiredAsync(CancellationToken ct = default)
        {
            FragmentAssembler[] all;
            lock (_gate) all = _assemblers.Values.ToArray();
            int n = 0;
            foreach (var a in all) n += a.PurgeExpired();
            if (n == 0) return 0;

            foreach (LocalMessage row in await _store.GetMessagesByStatusAsync(new[] { MessageStatus.Receiving }, ct).ConfigureAwait(false))
            {
                if (_chatOf.ContainsKey(row.MessageId)) continue;
                if (Directory.Exists(Path.Combine(_paths.IncomingDir(row.ChatId), row.MessageId.ToString("N")))) continue;
                row.Status = MessageStatus.Failed;
                row.Error = "Сообщение не дошло полностью: время ожидания истекло.";
                await _store.UpdateMessageAsync(row, ct).ConfigureAwait(false);
                Raise(row.ChatId, row.MessageId);
            }
            return n;
        }


        public async Task<FragmentOutcome> OnFragmentAsync(IncomingFragment f, CancellationToken ct = default)
        {
            if (f == null) throw new ArgumentNullException(nameof(f));
            if (_disposed) return FragmentOutcome.Retry;

            try
            {
                LocalChat chat = await _store.GetChatAsync(f.ChatId, ct).ConfigureAwait(false);
                // Чата нет, закрыт, нет ключа, чужой отправитель - повторять бесполезно, подтверждаем и выбрасываем
                if (chat == null || chat.State != LocalChatState.Active || chat.KeyBlob == null || chat.PeerId != f.SenderId)
                    return FragmentOutcome.Ack;

                Fragment fragment;
                try { fragment = new Fragment(f.MessageId, f.Index, f.Total, new CipherParams(f.Version, f.Iv, f.Delta), f.Payload); }
                catch (Exception ex) when (ex is ArgumentException || ex is MessageFormatException) { return FragmentOutcome.Ack; }

                LocalMessage row = await _store.GetMessageAsync(f.MessageId, ct).ConfigureAwait(false);
                if (row != null)
                {
                    // Уже получено, отменено или отклонено - повторную доставку не делаем
                    if (row.ChatId != f.ChatId || row.Direction != MessageDirection.Received ||
                        (row.Status != MessageStatus.Receiving && row.Status != MessageStatus.Decrypting))
                        return FragmentOutcome.Ack;
                }

                FragmentAssembler asm = GetAssembler(f.ChatId);
                AddResult r;
                try { r = asm.Add(fragment); }
                catch (MessageFormatException) { return FragmentOutcome.Ack; }
                catch (IOException) { return FragmentOutcome.Retry; }
                catch (UnauthorizedAccessException) { return FragmentOutcome.Retry; }

                if (row == null)
                {
                    var created = new LocalMessage
                    {
                        MessageId = f.MessageId, ChatId = f.ChatId, Direction = MessageDirection.Received, Kind = MessageKind.Text,
                        SentAtUtc = _time.GetUtcNow().UtcDateTime, Status = MessageStatus.Receiving
                    };
                    await _store.AddMessageAsync(created, ct).ConfigureAwait(false);
                    Raise(f.ChatId, f.MessageId);
                }

                if (r.Status == AddStatus.Accepted || r.Status == AddStatus.Complete)
                    ProgressChanged?.Invoke(this, new MessageProgress(f.ChatId, f.MessageId, MessagePhase.Receiving, (double)r.Received / r.Total));

                if (r.Status == AddStatus.Complete)
                {
                    _chatOf[f.MessageId] = f.ChatId;
                    await SetStatusAsync(f.MessageId, MessageStatus.Decrypting, null, ct).ConfigureAwait(false);
                    await _queue.Writer.WriteAsync((f.ChatId, r.Message), ct).ConfigureAwait(false);
                }
                return FragmentOutcome.Ack;
            }
            catch (OperationCanceledException) { return FragmentOutcome.Retry; }
            catch (LocalStoreException) { return FragmentOutcome.Retry; }
            catch (IOException) { return FragmentOutcome.Retry; }
        }

        private FragmentAssembler GetAssembler(Guid chatId)
        {
            lock (_gate)
            {
                if (!_assemblers.TryGetValue(chatId, out FragmentAssembler a))
                {
                    a = new FragmentAssembler(_paths.IncomingDir(chatId), _opt.Fragmentation, _time);
                    _assemblers[chatId] = a;
                }
                return a;
            }
        }


        public async Task CancelReceiveAsync(Guid messageId, CancellationToken ct = default)
        {
            LocalMessage row = await _store.GetMessageAsync(messageId, ct).ConfigureAwait(false);
            if (row == null || row.Direction != MessageDirection.Received) return;
            if (row.Status != MessageStatus.Receiving && row.Status != MessageStatus.Decrypting) return;

            row.Status = MessageStatus.Failed;
            row.Error = "Приём отменён пользователем.";
            await _store.UpdateMessageAsync(row, ct).ConfigureAwait(false);

            if (_running.TryGetValue(messageId, out var cts)) { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
            GetAssembler(row.ChatId).Discard(messageId);
            Raise(row.ChatId, messageId);
        }


        public Task OnChatClosedAsync(Guid chatId)
        {
            foreach (var kv in _chatOf)
                if (kv.Value == chatId && _running.TryGetValue(kv.Key, out var cts))
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }

            FragmentAssembler a = null;
            lock (_gate) { _assemblers.Remove(chatId, out a); }
            try { string dir = _paths.IncomingDir(chatId); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return Task.CompletedTask;
        }

        // расшифровка в фоне

        private async Task WorkerAsync(CancellationToken stop)
        {
            try
            {
                while (await _queue.Reader.WaitToReadAsync(stop).ConfigureAwait(false))
                {
                    while (_queue.Reader.TryRead(out var item))
                    {
                        try { await DecryptOneAsync(item.ChatId, item.Message, stop).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                        catch (Exception ex)
                        {
                            try { await FailAsync(item.Message.MessageId, MessageStatus.Failed, "Внутренняя ошибка приёма: " + ex.Message).ConfigureAwait(false); } catch { }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task DecryptOneAsync(Guid chatId, AssembledMessage assembled, CancellationToken stop)
        {
            Guid id = assembled.MessageId;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _running[id] = cts;
            string tempPlain = null;
            string finalFile = null;
            byte[] key = null;
            try
            {
                LocalMessage row = await _store.GetMessageAsync(id).ConfigureAwait(false);
                LocalChat chat = await _store.GetChatAsync(chatId).ConfigureAwait(false);
                if (row == null || row.Status != MessageStatus.Decrypting) return;
                if (chat == null || chat.State != LocalChatState.Active)
                { await FailAsync(id, MessageStatus.Failed, "Чат закрыт: расшифровать нечем.").ConfigureAwait(false); return; }

                try { key = await _keys.LoadChatKeyAsync(chatId).ConfigureAwait(false); }
                catch (LocalStoreException ex) { await FailAsync(id, MessageStatus.Failed, "Ключ чата не удалось прочитать: " + ex.Message).ConfigureAwait(false); return; }
                if (key == null) { await FailAsync(id, MessageStatus.Failed, "Ключ чата отсутствует.").ConfigureAwait(false); return; }

                int block = CipherFactory.GetBlockSize(chat.Algorithm);
                Directory.CreateDirectory(_paths.TempRoot);
                tempPlain = Path.Combine(_paths.TempRoot, id.ToString("N") + ".dec");

                try
                {
                    var ctx = MessageCrypto.CreateContext(chat.Algorithm, key, chat.Mode, chat.Padding, assembled.Params);
                    var relay = new RelayProgress(x => ProgressChanged?.Invoke(this, new MessageProgress(chatId, id, MessagePhase.Decrypting, x)));
                    await using (var input = assembled.OpenRead())
                    await using (var output = new FileStream(tempPlain, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                    {
                        await ctx.DecryptAsync(input, output, relay, cts.Token).ConfigureAwait(false);
                        await output.FlushAsync(cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is MessageFormatException || ex is CryptographicException || ex is ArgumentException)
                {
                    await FailAsync(id, MessageStatus.Undecryptable, "Не удалось расшифровать: неверный ключ или повреждённые данные.").ConfigureAwait(false);
                    return;
                }

                OpenedMessage opened;
                await using (var plain = new FileStream(tempPlain, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    try
                    {
                        opened = MessageReader.Open(plain, block, chat.Padding);
                        MessageHeader h = opened.Header;
                        row.Kind = h.Kind;
                        row.SentAtUtc = h.SentAt.UtcDateTime;
                        if (h.Kind == MessageKind.Text)
                        {
                            row.Text = opened.ReadText();
                        }
                        else
                        {
                            string name = UserDataPaths.SafeFileName(h.FileName); // имя пришло от собеседника, ему доверять нельзя
                            finalFile = _paths.FilePath(chatId, id, name);
                            Directory.CreateDirectory(Path.GetDirectoryName(finalFile)!);
                            await using (var dst = new FileStream(finalFile, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                            {
                                await opened.Content.CopyToAsync(dst, 1 << 16, cts.Token).ConfigureAwait(false);
                                await dst.FlushAsync(cts.Token).ConfigureAwait(false);
                            }
                            await opened.Content.CopyToAsync(Stream.Null, cts.Token).ConfigureAwait(false);
                            row.FileName = name;
                            row.MimeType = h.MimeType;
                            row.FileSize = h.ContentLength;
                            row.RelativePath = _paths.ToRelative(finalFile);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (ex is MessageFormatException || ex is DecoderFallbackException || ex is InvalidDataException || ex is ArgumentException)
                    {
                        if (finalFile != null) { TryDelete(finalFile); finalFile = null; }
                        await FailAsync(id, MessageStatus.Undecryptable, "Сообщение расшифровано, но имеет неверный формат: " + ex.Message).ConfigureAwait(false);
                        return;
                    }
                }

                // Чат могли закрыть, пока шла расшифровка. тогда результат уже не нужен
                row.Status = MessageStatus.Received;
                row.Error = null;
                if (!await ActiveAndDecryptingAsync(chatId, id).ConfigureAwait(false))
                { if (finalFile != null) TryDelete(finalFile); finalFile = null; return; }
                await _store.UpdateMessageAsync(row).ConfigureAwait(false);
                ProgressChanged?.Invoke(this, new MessageProgress(chatId, id, MessagePhase.Decrypting, 1.0));
                Raise(chatId, id);
                finalFile = null;
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                // отмена пользователем или закрытие чата. запись уже переведена в не получено
                if (finalFile != null) TryDelete(finalFile);
                finalFile = null;
            }
            catch (IOException ex)
            {
                if (finalFile != null) TryDelete(finalFile);
                await FailAsync(id, MessageStatus.Failed, "Ошибка диска при приёме: " + ex.Message).ConfigureAwait(false);
            }
            finally
            {
                if (key != null) CryptographicOperations.ZeroMemory(key);
                if (finalFile != null) TryDelete(finalFile);
                TryDelete(tempPlain);
                _running.TryRemove(id, out _);
                _chatOf.TryRemove(id, out _);
                assembled.Dispose();
            }
        }

        private async Task<bool> ActiveAndDecryptingAsync(Guid chatId, Guid id)
        {
            LocalChat chat = await _store.GetChatAsync(chatId).ConfigureAwait(false);
            LocalMessage cur = await _store.GetMessageAsync(id).ConfigureAwait(false);
            return chat != null && chat.State == LocalChatState.Active && cur != null && cur.Status == MessageStatus.Decrypting;
        }

        private async Task SetStatusAsync(Guid id, MessageStatus status, string error, CancellationToken ct = default)
        {
            LocalMessage row = await _store.GetMessageAsync(id, ct).ConfigureAwait(false);
            if (row == null) return;
            row.Status = status;
            row.Error = error;
            await _store.UpdateMessageAsync(row, ct).ConfigureAwait(false);
            Raise(row.ChatId, id);
        }

        private async Task FailAsync(Guid id, MessageStatus status, string error)
        {
            LocalMessage row = await _store.GetMessageAsync(id).ConfigureAwait(false);
            if (row == null || row.Status == MessageStatus.Failed && status == MessageStatus.Failed) return;
            row.Status = status;
            row.Error = error;
            await _store.UpdateMessageAsync(row).ConfigureAwait(false);
            Raise(row.ChatId, id);
        }

        private void Raise(Guid chatId, Guid messageId)
        {
            try { MessageChanged?.Invoke(this, new MessageChangedEventArgs(chatId, messageId)); }
            catch { /* ошибка обработчика окна не должна ломать приём */ }
        }

        private static void TryDelete(string path)
        {
            try { if (path != null) File.Delete(path); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            lock (_gate) { if (_disposed) return; _disposed = true; }
            _queue.Writer.TryComplete();
            _stop.Cancel();
            try { await Task.WhenAll(_workers).ConfigureAwait(false); } catch { }
            // Недообработанные собранные сообщения остаются на диске. при следующем запуске их подберёт Recover
            while (_queue.Reader.TryRead(out var item)) { /* файлы не удаляем */ }
            _stop.Dispose();
        }
    }
}
