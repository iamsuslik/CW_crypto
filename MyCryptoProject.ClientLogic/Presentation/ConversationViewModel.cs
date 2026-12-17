using System.Collections.ObjectModel;
using System.ComponentModel;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class ConversationViewModel : ObservableObject, IDisposable
    {
        private readonly UserContext _ctx;
        private readonly IDialogService _dialogs;
        private readonly IUiDispatcher _ui;
        private readonly ChatItem _chat;
        private readonly SingleFlight _reload = new();
        private readonly Dictionary<Guid, MessageProgress> _lastProgress = new();
        private volatile bool _disposed;

        private string _text = "";
        private string _attachmentPath, _attachmentName = "", _attachmentSize = "";
        private string _ivText = "", _deltaText = "";
        private CipherParams _params;
        private PreparedMessage _prepared;
        private bool _isEncrypting, _isSending;
        private double _encryptProgress, _sendProgress;
        private string _status = "";
        private bool _isError;

        public Guid ChatId => _chat.ChatId;
        public string PeerLogin => _chat.PeerLogin;
        public ObservableCollection<MessageItem> Items { get; } = new();

        public event EventHandler<Exception> Failure;

        public AsyncRelayCommand EncryptCommand { get; }
        public AsyncRelayCommand SendCommand { get; }
        public AsyncRelayCommand SaveFileCommand { get; }
        public AsyncRelayCommand CancelReceiveCommand { get; }
        public RelayCommand PickFileCommand { get; }
        public RelayCommand ClearAttachmentCommand { get; }
        public RelayCommand GenerateIvCommand { get; }
        public RelayCommand CancelEncryptCommand { get; }
        public RelayCommand CancelSendCommand { get; }

        public ConversationViewModel(ClientApp app, UserContext context, IDialogService dialogs, ChatItem chat)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            _ctx = context ?? throw new ArgumentNullException(nameof(context));
            _dialogs = dialogs ?? new NullDialogService();
            _chat = chat ?? throw new ArgumentNullException(nameof(chat));
            _ui = app.Dispatcher;

            EncryptCommand = new AsyncRelayCommand(EncryptAsync, () => CanEncrypt, _ui);
            SendCommand = new AsyncRelayCommand(SendAsync, () => CanSend, _ui);
            SaveFileCommand = new AsyncRelayCommand((o, ct) => SaveFileAsync(o as MessageItem, ct), o => o is MessageItem m && m.CanSave, _ui);
            CancelReceiveCommand = new AsyncRelayCommand((o, ct) => CancelReceiveAsync(o as MessageItem), o => o is MessageItem m && m.CanCancel, _ui);
            PickFileCommand = new RelayCommand(PickFile, () => CanEdit, _ui);
            ClearAttachmentCommand = new RelayCommand(ClearAttachment, () => HasAttachment && !IsBusy, _ui);
            GenerateIvCommand = new RelayCommand(GenerateIv, () => NeedsIv && CanEdit, _ui);
            CancelEncryptCommand = new RelayCommand(() => EncryptCommand.Cancel(), () => IsEncrypting, _ui);
            CancelSendCommand = new RelayCommand(() => SendCommand.Cancel(), () => IsSending, _ui);
            foreach (var c in new[] { EncryptCommand, SendCommand, SaveFileCommand, CancelReceiveCommand }) c.Failed += (_, ex) => OnUnexpected(ex);

            _chat.PropertyChanged += OnChatChanged;
            _ctx.Send.MessageChanged += OnMessageChanged;
            _ctx.Receive.MessageChanged += OnMessageChanged;
            _ctx.Receive.ProgressChanged += OnReceiveProgress;
        }

        // свойства

        public bool CanWrite => _chat.IsActive;
        public bool IsReadOnly => !_chat.IsActive;
        public string ReadOnlyText => _chat.IsClosed ? "Чат закрыт. Писать нельзя, история сохранена."
            : _chat.IsPending ? "Чат ещё не активен: переписка начнётся, когда собеседник примет приглашение." : "";

        public bool IsBusy => IsEncrypting || IsSending;
        private bool CanEdit => CanWrite && !IsBusy && !_disposed;

        public string Text
        {
            get => _text;
            set
            {
                value ??= "";
                if (!SetProperty(ref _text, value)) return;
                InvalidatePrepared();
                RefreshCommands();
            }
        }

        public bool HasAttachment => !string.IsNullOrEmpty(_attachmentPath);
        public string AttachmentName { get => _attachmentName; private set => SetProperty(ref _attachmentName, value); }
        public string AttachmentSize { get => _attachmentSize; private set => SetProperty(ref _attachmentSize, value); }


        public bool IsTextEnabled => CanEdit && !HasAttachment;

        // IV
        public bool NeedsIv => _chat.Mode != CipherMode.ECB;
        public bool NeedsDelta => _chat.Mode == CipherMode.RandomDelta;
        public string IvText { get => _ivText; private set { if (SetProperty(ref _ivText, value)) OnPropertyChanged(nameof(HasIv)); } }
        public string DeltaText { get => _deltaText; private set => SetProperty(ref _deltaText, value); }
        public bool HasIv => !string.IsNullOrEmpty(IvText);

        // ход работы
        public bool IsEncrypting { get => _isEncrypting; private set { if (SetProperty(ref _isEncrypting, value)) BusyChanged(); } }
        public bool IsSending { get => _isSending; private set { if (SetProperty(ref _isSending, value)) BusyChanged(); } }
        public double EncryptProgress { get => _encryptProgress; private set { if (SetProperty(ref _encryptProgress, value)) OnPropertyChanged(nameof(EncryptProgressText)); } }
        public double SendProgress { get => _sendProgress; private set { if (SetProperty(ref _sendProgress, value)) OnPropertyChanged(nameof(SendProgressText)); } }
        public string EncryptProgressText => "Шифрование " + (int)(EncryptProgress * 100) + " %";
        public string SendProgressText => "Отправка " + (int)(SendProgress * 100) + " %";

        public bool IsPrepared => _prepared != null;
        public string PreparedText => _prepared == null ? "" :
            $"Зашифровано: {FileSizes.Format(_prepared.CiphertextLength)}, фрагментов: {_prepared.FragmentCount}. Нажмите «Отправить».";

        public string StatusText { get => _status; private set => SetProperty(ref _status, value ?? ""); }
        public bool IsError { get => _isError; private set => SetProperty(ref _isError, value); }


        public bool HasActiveWork => !_disposed && (IsEncrypting || IsSending || Items.Any(IsReceiving));

        private static bool IsReceiving(MessageItem i) => i.Status == MessageStatus.Receiving || i.Status == MessageStatus.Decrypting;


        public string ActiveWorkText
        {
            get
            {
                var parts = new List<string>();
                if (IsEncrypting) parts.Add("шифрование");
                if (IsSending) parts.Add("отправка");
                if (Items.Any(IsReceiving)) parts.Add("приём");
                return string.Join(", ", parts);
            }
        }

        private bool HasContent => HasAttachment || !string.IsNullOrWhiteSpace(_text);
        private bool CanEncrypt => CanEdit && HasContent;
        private bool CanSend => CanWrite && !IsBusy && _prepared != null && !_disposed;

        private void Info(string text) { IsError = false; StatusText = text; }
        private void Fail(string text) { IsError = true; StatusText = text; }

        private void OnUnexpected(Exception ex)
        {
            Fail("Непредвиденная ошибка. Подробности записаны в журнал.");
            try { Failure?.Invoke(this, ex); } catch { }
        }

        private void BusyChanged()
        {
            OnPropertyChanged(nameof(IsBusy)); OnPropertyChanged(nameof(IsTextEnabled));
            RefreshCommands();
        }

        private void RefreshCommands()
        {
            EncryptCommand.RaiseCanExecuteChanged(); SendCommand.RaiseCanExecuteChanged();
            PickFileCommand.RaiseCanExecuteChanged(); ClearAttachmentCommand.RaiseCanExecuteChanged();
            GenerateIvCommand.RaiseCanExecuteChanged(); CancelEncryptCommand.RaiseCanExecuteChanged(); CancelSendCommand.RaiseCanExecuteChanged();
        }

        // события

        private void OnChatChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ChatItem.State)) return;
            _ui.Post(() =>
            {
                if (_disposed) return;
                OnPropertyChanged(nameof(CanWrite)); OnPropertyChanged(nameof(IsReadOnly)); OnPropertyChanged(nameof(ReadOnlyText));
                OnPropertyChanged(nameof(IsTextEnabled));
                if (!CanWrite) InvalidatePrepared();
                RefreshCommands();
            });
        }

        private void OnMessageChanged(object sender, MessageChangedEventArgs e)
        {
            if (e.ChatId != ChatId) return;
            _ui.Post(() => { if (!_disposed) _ = SafeReloadAsync(); });
        }

        private void OnReceiveProgress(object sender, MessageProgress p)
        {
            if (p.ChatId != ChatId) return;
            _ui.Post(() =>
            {
                if (_disposed) return;
                _lastProgress[p.MessageId] = p;
                MessageItem item = Items.FirstOrDefault(i => i.MessageId == p.MessageId);
                item?.ApplyProgress(p.Phase, p.Fraction);
            });
        }

        // лента


        public Task LoadAsync() => SafeReloadAsync();

        private async Task SafeReloadAsync()
        {
            try { await ReloadAsync(); }
            catch (Exception ex) { OnUnexpected(ex); }
        }


        public Task ReloadAsync() => _reload.RunAsync(ReloadOnceAsync);

        private async Task ReloadOnceAsync()
        {
            if (_disposed) return;
            IReadOnlyList<LocalMessage> rows;
            try { rows = await _ctx.Store.GetMessagesAsync(ChatId); }
            catch (Exception) { Fail("Не удалось прочитать историю сообщений."); return; }


            var shown = await Task.Run(() => rows.Select(m =>
            {
                string abs = null; bool exists = false;
                if (m.Kind == Core.Messaging.MessageKind.File && !string.IsNullOrEmpty(m.RelativePath))
                {
                    try { abs = _ctx.Paths.ToAbsolute(m.RelativePath); exists = File.Exists(abs); }
                    catch (ArgumentException) { abs = null; }
                }
                return (Row: m, Path: abs, Exists: exists);
            }).ToList());
            if (_disposed) return;

            await _ui.InvokeAsync(() => Apply(shown));
        }

        private void Apply(List<(LocalMessage Row, string Path, bool Exists)> shown)
        {
            if (_disposed) return;
            var keep = new HashSet<Guid>(shown.Select(s => s.Row.MessageId));
            for (int i = Items.Count - 1; i >= 0; i--)
                if (!keep.Contains(Items[i].MessageId)) Items.RemoveAt(i);

            for (int pos = 0; pos < shown.Count; pos++)
            {
                var s = shown[pos];
                int at = -1;
                for (int k = 0; k < Items.Count; k++) if (Items[k].MessageId == s.Row.MessageId) { at = k; break; }
                MessageItem item;
                if (at < 0) { item = new MessageItem(s.Row.MessageId); Items.Insert(Math.Min(pos, Items.Count), item); }
                else
                {
                    item = Items[at];
                    if (at != pos && pos < Items.Count) Items.Move(at, pos);
                }
                item.Update(s.Row, s.Path, s.Exists);
                item.SourcePath = s.Exists ? s.Path : null;
                if (item.ShowProgress && _lastProgress.TryGetValue(item.MessageId, out MessageProgress known)) item.ApplyProgress(known.Phase, known.Fraction);
                else if (!item.ShowProgress) _lastProgress.Remove(item.MessageId);
            }
            SaveFileCommand.RaiseCanExecuteChanged();
            CancelReceiveCommand.RaiseCanExecuteChanged();
        }

        // ввод: файл и IV

        private void PickFile()
        {
            try
            {
                string path = _dialogs.PickFileToOpen("Выберите файл для отправки");
                if (string.IsNullOrEmpty(path)) return;
                var info = new FileInfo(path);
                if (!info.Exists) { Fail("Файл не найден."); return; }
                _attachmentPath = info.FullName;
                AttachmentName = info.Name;
                AttachmentSize = FileSizes.Format(info.Length);
                InvalidatePrepared();
                OnPropertyChanged(nameof(HasAttachment)); OnPropertyChanged(nameof(IsTextEnabled));
                RefreshCommands();
                Info("Файл выбран. Нажмите «Зашифровать».");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                Fail("Не удалось открыть файл: " + ex.Message);
            }
        }

        private void ClearAttachment()
        {
            _attachmentPath = null; AttachmentName = ""; AttachmentSize = "";
            InvalidatePrepared();
            OnPropertyChanged(nameof(HasAttachment)); OnPropertyChanged(nameof(IsTextEnabled));
            RefreshCommands();
            Info("");
        }

        private int BlockSize => CipherFactory.GetBlockSize(_chat.Algorithm);

        private void GenerateIv()
        {
            _params = CipherParams.Create(_chat.Mode, BlockSize);
            ShowParams();
            InvalidatePrepared();
            RefreshCommands();
            Info("Создан новый IV. Он будет использован для следующего сообщения.");
        }

        private void ShowParams()
        {
            IvText = _params == null || !NeedsIv ? "" : Hex(_params.Iv);
            DeltaText = _params == null || !NeedsDelta ? "" : Hex(_params.Delta);
        }

        private static string Hex(byte[] data)
        {
            string h = Convert.ToHexString(data);
            var parts = new List<string>();
            for (int i = 0; i < h.Length; i += 4) parts.Add(h.Substring(i, Math.Min(4, h.Length - i)));
            return string.Join(" ", parts);
        }

        // зашифровать

        private async Task EncryptAsync(CancellationToken ct)
        {
            if (!CanEncrypt) return;
            InvalidatePrepared();
            _params ??= CipherParams.Create(_chat.Mode, BlockSize);
            ShowParams();

            IsEncrypting = true; EncryptProgress = 0;
            Info("Шифрование…");
            var progress = new UiProgress(_ui, p => { if (_isEncrypting) EncryptProgress = p.Fraction; });
            try
            {
                PrepareResult r = HasAttachment
                    ? await _ctx.Send.PrepareFileAsync(ChatId, _attachmentPath, null, progress, ct, _params)
                    : await _ctx.Send.PrepareTextAsync(ChatId, _text, progress, ct, _params);
                if (_disposed) { r.Message?.Dispose(); return; }
                if (!r.IsOk) { Fail(r.ErrorMessage); return; }

                _prepared = r.Message;
                OnPropertyChanged(nameof(IsPrepared)); OnPropertyChanged(nameof(PreparedText));
                Info(PreparedText);
            }
            catch (OperationCanceledException) { Info("Шифрование отменено."); }
            finally
            {
                IsEncrypting = false;
                RefreshCommands();
            }
        }

        // отправить

        private async Task SendAsync(CancellationToken ct)
        {
            PreparedMessage message = _prepared;
            if (message == null || !CanSend) return;

            IsSending = true; SendProgress = 0;
            Info("Отправка…");
            
            _params = null; ShowParams();
            var progress = new UiProgress(_ui, p => { if (_isSending && p.Phase == MessagePhase.Uploading) SendProgress = p.Fraction; });
            try
            {
                SendResult r = await _ctx.Send.SendAsync(message, progress, ct);
                if (_disposed) return;
                if (r.IsOk)
                {
                    DisposePrepared();
                    ResetInput();
                    Info("Сообщение отправлено.");
                }
                else
                {
                    if (r.ErrorCode == MessagingCodes.ChatNotActive || r.ErrorCode == MessagingCodes.Disposed || r.ErrorCode == MessagingCodes.AlreadySent)
                        DisposePrepared();
                    Fail(r.ErrorMessage + (IsPrepared ? " Можно нажать «Отправить» ещё раз." : ""));
                }
            }
            catch (OperationCanceledException)
            {
                Info("Отправка отменена. Можно нажать «Отправить» ещё раз.");
            }
            finally
            {
                IsSending = false;
                RefreshCommands();
            }
        }

        private void ResetInput()
        {
            _text = ""; OnPropertyChanged(nameof(Text));
            _attachmentPath = null; AttachmentName = ""; AttachmentSize = "";
            OnPropertyChanged(nameof(HasAttachment)); OnPropertyChanged(nameof(IsTextEnabled));
        }

        // готовое сообщение


        private void InvalidatePrepared()
        {
            if (IsSending || _prepared == null) return;
            DisposePrepared();
        }

        private void DisposePrepared()
        {
            PreparedMessage p = _prepared;
            _prepared = null;
            p?.Dispose();
            OnPropertyChanged(nameof(IsPrepared)); OnPropertyChanged(nameof(PreparedText));
            SendCommand.RaiseCanExecuteChanged();
        }

        // получено: сохранить и отменить

        private async Task SaveFileAsync(MessageItem item, CancellationToken ct)
        {
            if (item == null || !item.CanSave) return;
            string source = item.SourcePath;
            if (string.IsNullOrEmpty(source) || !File.Exists(source)) { Fail("Файл не найден на диске: возможно, он был удалён."); return; }


            string dest = _dialogs.PickFileToSave(UserDataPaths.SafeFileName(item.FileName), "Сохранить файл");
            if (string.IsNullOrEmpty(dest)) return;
            try
            {
                if (string.Equals(Path.GetFullPath(dest), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                { Fail("Выберите другое место: это файл самой истории."); return; }

                await using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                await src.CopyToAsync(dst, 1 << 16, ct);
                Info("Файл сохранён: " + dest);
            }
            catch (OperationCanceledException) { TryDelete(dest); Info("Сохранение отменено."); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                TryDelete(dest);
                Fail("Не удалось сохранить файл: " + ex.Message);
            }
        }

        private async Task CancelReceiveAsync(MessageItem item)
        {
            if (item == null || !item.CanCancel) return;
            await _ctx.Receive.CancelReceiveAsync(item.MessageId);
            Info("Приём отменён.");
        }

        private static void TryDelete(string path) { try { if (path != null) File.Delete(path); } catch { } }

        // завершение

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _chat.PropertyChanged -= OnChatChanged;
            _ctx.Send.MessageChanged -= OnMessageChanged;
            _ctx.Receive.MessageChanged -= OnMessageChanged;
            _ctx.Receive.ProgressChanged -= OnReceiveProgress;
            try { EncryptCommand.Cancel(); SendCommand.Cancel(); } catch { }
            DisposePrepared();
        }


        private sealed class UiProgress : IProgress<MessageProgress>
        {
            private readonly IUiDispatcher _ui;
            private readonly Action<MessageProgress> _apply;
            private double _last = -1;
            public UiProgress(IUiDispatcher ui, Action<MessageProgress> apply) { _ui = ui; _apply = apply; }
            public void Report(MessageProgress value)
            {
                if (value.Fraction < 1 && value.Fraction - _last < 0.01) return;
                _last = value.Fraction;
                _ui.Post(() => _apply(value));
            }
        }
    }
}
