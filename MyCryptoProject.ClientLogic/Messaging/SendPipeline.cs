using System.Security.Cryptography;
using System.Text;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Messaging;

namespace MyCryptoProject.ClientLogic.Messaging
{
    public sealed class SendPipeline
    {
        private readonly ILocalStore _store;
        private readonly KeyStore _keys;
        private readonly ApiClient _api;
        private readonly UserDataPaths _paths;
        private readonly MessagingOptions _opt;
        private readonly SemaphoreSlim _sendGate;

        public event EventHandler<MessageChangedEventArgs> MessageChanged;

        public SendPipeline(ILocalStore store, KeyStore keys, ApiClient api, UserDataPaths paths, MessagingOptions options = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _opt = options ?? new MessagingOptions();
            _opt.Validate();
            _sendGate = new SemaphoreSlim(_opt.MaxConcurrentSends);
        }

        // подготовка

        public Task<PrepareResult> PrepareTextAsync(Guid chatId, string text, IProgress<MessageProgress> progress = null,
            CancellationToken ct = default, CipherParams parameters = null) =>
            PrepareAsync(chatId, MessageKind.Text, text, null, null, progress, ct, parameters);

        public Task<PrepareResult> PrepareFileAsync(Guid chatId, string filePath, string mimeType = null, IProgress<MessageProgress> progress = null,
            CancellationToken ct = default, CipherParams parameters = null) =>
            PrepareAsync(chatId, MessageKind.File, null, filePath, mimeType, progress, ct, parameters);

        private async Task<PrepareResult> PrepareAsync(Guid chatId, MessageKind kind, string text, string filePath, string mime,
            IProgress<MessageProgress> progress, CancellationToken ct, CipherParams parameters)
        {
            ct.ThrowIfCancellationRequested();
            LocalChat chat = await _store.GetChatAsync(chatId, ct).ConfigureAwait(false);
            if (chat == null) return PrepareResult.Fail(MessagingCodes.ChatNotFound, "Чат не найден.");
            if (chat.State != LocalChatState.Active)
                return PrepareResult.Fail(MessagingCodes.ChatNotActive, chat.State == LocalChatState.Closed ? "Чат закрыт." : "Чат ещё не активен: собеседник не принял приглашение.");

            int block = CipherFactory.GetBlockSize(chat.Algorithm);


            long contentLength;
            string fileName = null;
            if (kind == MessageKind.File)
            {
                try
                {
                    var info = new FileInfo(filePath ?? "");
                    if (!info.Exists) return PrepareResult.Fail(MessagingCodes.FileError, "Файл не найден.");
                    contentLength = info.Length;
                    fileName = info.Name;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
                {
                    return PrepareResult.Fail(MessagingCodes.FileError, "Не удалось получить доступ к файлу: " + ex.Message);
                }
                mime ??= MimeTypes.FromFileName(fileName);
            }
            else
            {
                if (text == null) return PrepareResult.Fail(MessagingCodes.InvalidInput, "Текст не задан.");
                try { contentLength = new UTF8Encoding(false, true).GetByteCount(text); }
                catch (ArgumentException) { return PrepareResult.Fail(MessagingCodes.InvalidInput, "Текст содержит недопустимые символы."); }
            }
            long upperBound = contentLength + MessageHeader.FixedPartSize + MessageLimits.MaxFileNameBytes + MessageLimits.MaxMimeBytes + block;
            if (upperBound > _opt.Fragmentation.MaxMessageBytes)
                return PrepareResult.Fail(MessagingCodes.TooLarge,
                    $"Слишком большое сообщение: допустимо не более {_opt.Fragmentation.MaxMessageBytes / (1024 * 1024)} МиБ.");

            byte[] key;
            try { key = await _keys.LoadChatKeyAsync(chatId, ct).ConfigureAwait(false); }
            catch (LocalStoreException ex) { return PrepareResult.Fail(MessagingCodes.KeyUnreadable, "Ключ чата не удалось прочитать: " + ex.Message); }
            if (key == null) return PrepareResult.Fail(MessagingCodes.NoKey, "Ключ чата отсутствует.");

            Guid messageId = Guid.NewGuid();
            string temp = null;
            try
            {
                CipherParams p = parameters ?? CipherParams.Create(chat.Mode, block);
                try { p.Validate(chat.Mode, block); }
                catch (MessageFormatException ex) { return PrepareResult.Fail(MessagingCodes.InvalidInput, "Параметры шифрования не подходят чату: " + ex.Message); }

                DateTime sentAt = DateTime.UtcNow;
                Stream plain;
                try
                {
                    plain = kind == MessageKind.Text
                        ? MessageWriter.OpenText(text, sentAt)
                        : MessageWriter.OpenFile(filePath, mime, sentAt);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is FormatException)
                {
                    return PrepareResult.Fail(MessagingCodes.FileError, "Не удалось открыть данные для отправки: " + ex.Message);
                }

                Directory.CreateDirectory(_paths.TempRoot);
                temp = Path.Combine(_paths.TempRoot, messageId.ToString("N") + ".enc");
                var ctx = MessageCrypto.CreateContext(chat.Algorithm, key, chat.Mode, chat.Padding, p);
                var relay = new RelayProgress(f => progress?.Report(new MessageProgress(chatId, messageId, MessagePhase.Encrypting, f)));

                long length;
                try
                {
                    using (plain)
                    await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                    {
                        await ctx.EncryptAsync(plain, output, relay, ct).ConfigureAwait(false);
                        await output.FlushAsync(ct).ConfigureAwait(false);
                        length = output.Length;
                    }
                }
                catch (IOException ex) when (ex is not FileNotFoundException)
                {
                    TryDelete(temp);
                    return PrepareResult.Fail(MessagingCodes.FileError, "Ошибка при шифровании (диск): " + ex.Message);
                }

                int fragments = Fragmenter.CountFragments(length, _opt.Fragmentation.FragmentSize);
                if (length > _opt.Fragmentation.MaxMessageBytes || fragments > _opt.Fragmentation.MaxFragments)
                {
                    TryDelete(temp);
                    return PrepareResult.Fail(MessagingCodes.TooLarge, "Слишком большое сообщение.");
                }

                progress?.Report(new MessageProgress(chatId, messageId, MessagePhase.Encrypting, 1.0));
                var prepared = new PreparedMessage(messageId, chatId, kind, sentAt, text, fileName, kind == MessageKind.File ? mime : null,
                    kind == MessageKind.File ? contentLength : null, filePath, p, temp, length, fragments);
                temp = null;      // файл теперь принадлежит PreparedMessage
                return PrepareResult.Ok(prepared);
            }
            catch (OperationCanceledException) { if (temp != null) TryDelete(temp); throw; }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                if (temp != null) TryDelete(temp);
            }
        }

        // передача

        public async Task<SendResult> SendAsync(PreparedMessage message, IProgress<MessageProgress> progress = null, CancellationToken ct = default)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (message.IsDisposed) return SendResult.Fail(message.MessageId, MessagingCodes.Disposed, "Подготовленное сообщение уже освобождено.");

            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await SendCoreAsync(message, progress, ct).ConfigureAwait(false); }
            finally { _sendGate.Release(); }
        }

        private async Task<SendResult> SendCoreAsync(PreparedMessage m, IProgress<MessageProgress> progress, CancellationToken ct)
        {
            LocalChat chat = await _store.GetChatAsync(m.ChatId, ct).ConfigureAwait(false);
            if (chat == null || chat.State != LocalChatState.Active)
                return SendResult.Fail(m.MessageId, MessagingCodes.ChatNotActive, "Чат закрыт или не найден: сообщение не отправлено.");

            // Запись в историю. Повторная отправка переиспользует строку
            LocalMessage row = await _store.GetMessageAsync(m.MessageId, ct).ConfigureAwait(false);
            if (row != null)
            {
                if (row.Status != MessageStatus.Failed)
                    return SendResult.Fail(m.MessageId, MessagingCodes.AlreadySent, "Это сообщение уже отправлено или отправляется.");
                row.Status = MessageStatus.Sending;
                row.Error = null;
                await _store.UpdateMessageAsync(row, ct).ConfigureAwait(false);
            }
            else
            {
                row = new LocalMessage
                {
                    MessageId = m.MessageId, ChatId = m.ChatId, Direction = MessageDirection.Sent, Kind = m.Kind, SentAtUtc = m.SentAtUtc,
                    Text = m.Text, FileName = m.FileName, MimeType = m.MimeType, FileSize = m.FileSize, Status = MessageStatus.Sending
                };
                if (m.Kind == MessageKind.File)
                {
                    string dest = _paths.FilePath(m.ChatId, m.MessageId, m.FileName);
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        await using var src = new FileStream(m.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                        await src.CopyToAsync(dst, 1 << 16, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { TryDelete(dest); throw; }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        TryDelete(dest);
                        return SendResult.Fail(m.MessageId, MessagingCodes.FileError, "Не удалось сохранить копию файла в истории: " + ex.Message);
                    }
                    row.RelativePath = _paths.ToRelative(dest);
                }
                await _store.AddMessageAsync(row, ct).ConfigureAwait(false);
            }
            Raise(m.ChatId, m.MessageId);

            // Нарезка и загрузка
            ApiFailure failure = null;
            string localError = null;
            int done = 0;
            var failLock = new object();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var gate = new SemaphoreSlim(_opt.UploadParallelism);
            var tasks = new List<Task>(m.FragmentCount);

            async Task UploadOneAsync(Fragment f)
            {
                try
                {
                    ApiFailure e = await UploadFragmentAsync(m.ChatId, f, linked.Token).ConfigureAwait(false);
                    if (e != null)
                    {
                        lock (failLock) failure ??= e;
                        linked.Cancel();
                    }
                    else
                    {
                        int n = Interlocked.Increment(ref done);
                        progress?.Report(new MessageProgress(m.ChatId, m.MessageId, MessagePhase.Uploading, (double)n / m.FragmentCount));
                    }
                }
                catch (OperationCanceledException) { /* отмена пользователем или остановка после сбоя другого фрагмента */ }
                finally { gate.Release(); }
            }

            try
            {
                await using var cipher = new FileStream(m.CiphertextPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                try
                {
                    foreach (Fragment f in Fragmenter.Split(cipher, m.CiphertextLength, m.MessageId, m.Params, _opt.Fragmentation))
                    {
                        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
                        
                        if (linked.IsCancellationRequested)
                        {
                            gate.Release();
                            break;
                        }
                        Fragment fragment = f;
                        tasks.Add(Task.Run(() => UploadOneAsync(fragment)));
                    }
                }
                catch (OperationCanceledException) { /* перестаём читать; уже запущенные закончатся ниже */ }
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                linked.Cancel();
                await Task.WhenAll(tasks).ConfigureAwait(false);
                localError = "Не удалось прочитать подготовленный шифртекст: " + ex.Message;
            }

            // итог
            if (ct.IsCancellationRequested)
            {
                await SetStatusAsync(m, MessageStatus.Failed, "Отправка отменена пользователем.").ConfigureAwait(false);
                throw new OperationCanceledException(ct);
            }
            if (localError != null)
            {
                await SetStatusAsync(m, MessageStatus.Failed, localError).ConfigureAwait(false);
                return SendResult.Fail(m.MessageId, MessagingCodes.FileError, localError);
            }
            if (failure != null)
            {
                string text = Describe(failure);
                await SetStatusAsync(m, MessageStatus.Failed, text).ConfigureAwait(false);
                return SendResult.Fail(m.MessageId, failure.Code, text);
            }

            await SetStatusAsync(m, MessageStatus.Sent, null).ConfigureAwait(false);
            progress?.Report(new MessageProgress(m.ChatId, m.MessageId, MessagePhase.Uploading, 1.0));
            return SendResult.Ok(m.MessageId);
        }


        private async Task<ApiFailure> UploadFragmentAsync(Guid chatId, Fragment f, CancellationToken ct)
        {
            var request = new SendFragmentRequest(f.MessageId, f.Index, f.Total, f.Params.Version, f.Params.Iv, f.Params.Delta, f.Payload);
            int attempt = 0;
            DateTime? queueDeadline = null;
            while (true)
            {
                var r = await _api.SendFragmentAsync(chatId, request, ct).ConfigureAwait(false);
                if (r.IsOk) return null;

                ApiFailure e = r.Error;
                if (e.Code == "limit_reached") // очередь получателя полна. он давно не в сети. ждём, когда освободится
                {
                    queueDeadline ??= DateTime.UtcNow + _opt.QueueFullWait;
                    if (DateTime.UtcNow >= queueDeadline) return e;
                    await Task.Delay(_opt.QueueFullPollInterval, ct).ConfigureAwait(false);
                    continue;
                }
                if (e.IsTransient) // сеть, таймаут, 503: пробуем снова с нарастающей паузой
                {
                    attempt++;
                    if (attempt >= _opt.MaxAttempts) return e;
                    await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                    continue;
                }
                return e;
            }
        }

        private TimeSpan Backoff(int attempt)
        {
            double ms = _opt.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
            return TimeSpan.FromMilliseconds(Math.Min(ms, _opt.RetryMaxDelay.TotalMilliseconds));
        }


        public static string Describe(ApiFailure f) => f.Code switch
        {
            ApiCodes.Network => "Нет связи с сервером.",
            ApiCodes.Timeout => "Сервер не ответил вовремя.",
            "unavailable" => "Сервер временно недоступен.",
            "limit_reached" => "Очередь получателя переполнена: он слишком давно не в сети.",
            "conflict" => "Чат закрыт или ещё не активен.",
            ApiCodes.Unauthorized => "Сеанс завершён: войдите снова.",
            "not_found" => "Чат не найден на сервере.",
            "forbidden" => "Нет доступа к этому чату.",
            _ => string.IsNullOrWhiteSpace(f.Message) ? "Ошибка отправки (" + f.Code + ")." : f.Message
        };

        private async Task SetStatusAsync(PreparedMessage m, MessageStatus status, string error)
        {
            LocalMessage row = await _store.GetMessageAsync(m.MessageId).ConfigureAwait(false);
            if (row == null) return;
            row.Status = status;
            row.Error = error;
            await _store.UpdateMessageAsync(row).ConfigureAwait(false);
            Raise(m.ChatId, m.MessageId);
        }

        public async Task RecoverAsync(CancellationToken ct = default)
        {
            int n = await _store.MarkMessagesAsync(new[] { MessageStatus.Sending }, MessageStatus.Failed, "Отправка прервана перезапуском программы.", ct).ConfigureAwait(false);
            if (Directory.Exists(_paths.TempRoot))
                foreach (string f in Directory.GetFiles(_paths.TempRoot, "*.enc")) TryDelete(f);
        }

        private void Raise(Guid chatId, Guid messageId)
        {
            try { MessageChanged?.Invoke(this, new MessageChangedEventArgs(chatId, messageId)); }
            catch { /* ошибка обработчика окна не должна ломать отправку */ }
        }

        private static void TryDelete(string path)
        {
            try { if (path != null) File.Delete(path); } catch { }
        }
    }
}
