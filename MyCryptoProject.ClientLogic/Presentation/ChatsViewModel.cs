using System.Collections.ObjectModel;
using System.Collections.Specialized;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Chats;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Contacts;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class ChatsViewModel : ObservableObject, IDisposable
    {
        private readonly ClientApp _app;
        private readonly UserContext _ctx;
        private readonly IDialogService _dialogs;
        private readonly object _lock = new();
        private bool _again;
        private TaskCompletionSource _running;
        private volatile bool _disposed;
        private readonly System.Threading.CancellationTokenSource _autoCts = new();
        private readonly Dictionary<Guid, ConversationViewModel> _conversations = new();
        private ConversationViewModel _conversation;

        private ChatItem _selected;
        private string _fingerprint = "";
        private string _status = "";
        private bool _isError;
        private string _newContactLogin = "";

        public ObservableCollection<ChatItem> Chats { get; } = new();
        public ObservableCollection<InvitationItem> Invitations { get; } = new();
        public ObservableCollection<ContactItem> Contacts { get; } = new();
        public ObservableCollection<ContactRequestItem> ContactRequests { get; } = new();

        public AsyncRelayCommand RefreshCommand { get; }
        public AsyncRelayCommand AddContactCommand { get; }
        public AsyncRelayCommand RemoveContactCommand { get; }
        public AsyncRelayCommand AcceptContactCommand { get; }
        public AsyncRelayCommand RejectContactCommand { get; }
        public AsyncRelayCommand CancelContactRequestCommand { get; }
        public AsyncRelayCommand NewChatCommand { get; }
        public AsyncRelayCommand AcceptCommand { get; }
        public AsyncRelayCommand RejectCommand { get; }
        public AsyncRelayCommand CloseChatCommand { get; }
        public AsyncRelayCommand ConnectCommand { get; }
        public AsyncRelayCommand DisconnectCommand { get; }

        /// <summary>Непредвиденная ошибка (для журнала).</summary>
        public event EventHandler<Exception> Failure;

        public ChatsViewModel(ClientApp app, UserContext context, IDialogService dialogs, TimeSpan? autoRefresh = null)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            _ctx = context ?? throw new ArgumentNullException(nameof(context));
            _dialogs = dialogs ?? new NullDialogService();
            var ui = app.Dispatcher;

            RefreshCommand = new AsyncRelayCommand(ct => RefreshAllAsync(), null, ui);
            AddContactCommand = new AsyncRelayCommand(AddContactAsync, () => !string.IsNullOrWhiteSpace(NewContactLogin), ui);
            RemoveContactCommand = new AsyncRelayCommand((o, ct) => RemoveContactAsync(o as ContactItem, ct), o => o is ContactItem, ui);
            AcceptContactCommand = new AsyncRelayCommand((o, ct) => AcceptContactAsync(o as ContactRequestItem, ct), o => o is ContactRequestItem { Incoming: true }, ui);
            RejectContactCommand = new AsyncRelayCommand((o, ct) => RejectContactAsync(o as ContactRequestItem, ct), o => o is ContactRequestItem { Incoming: true }, ui);
            CancelContactRequestCommand = new AsyncRelayCommand((o, ct) => CancelContactRequestAsync(o as ContactRequestItem, ct), o => o is ContactRequestItem { Incoming: false }, ui);
            NewChatCommand = new AsyncRelayCommand(ct => NewChatAsync(), null, ui);
            AcceptCommand = new AsyncRelayCommand((o, ct) => AcceptAsync(o as InvitationItem, ct), o => o is InvitationItem, ui);
            RejectCommand = new AsyncRelayCommand((o, ct) => RejectAsync(o as InvitationItem, ct), o => o is InvitationItem, ui);
            CloseChatCommand = new AsyncRelayCommand(CloseSelectedAsync, () => SelectedChat != null && !SelectedChat.IsClosed, ui);
            ConnectCommand = new AsyncRelayCommand(ct => SetConnectedAsync(true, ct), () => SelectedChat != null && SelectedChat.IsActive && !SelectedChat.IsConnected, ui);
            DisconnectCommand = new AsyncRelayCommand(ct => SetConnectedAsync(false, ct), () => SelectedChat != null && SelectedChat.IsActive && SelectedChat.IsConnected, ui);
            foreach (var c in AllCommands()) c.Failed += (_, ex) => OnUnexpected(ex);

            Invitations.CollectionChanged += OnListChanged;
            Chats.CollectionChanged += OnListChanged;
            Contacts.CollectionChanged += OnListChanged;
            ContactRequests.CollectionChanged += OnListChanged;

            _ctx.Chats.ChatsChanged += OnChatsChanged;
            _ctx.Chats.InvitationReceived += OnInvitationReceived;
            _ctx.Chats.ChatActivated += OnChatActivated;
            _ctx.Chats.ChatClosed += OnChatClosed;
            if (autoRefresh is TimeSpan every && every > TimeSpan.Zero) _ = AutoRefreshLoopAsync(every, _autoCts.Token);
        }


        private async Task AutoRefreshLoopAsync(TimeSpan every, System.Threading.CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(every, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                _app.Dispatcher.Post(() => { if (!_disposed) _ = SafeRefreshAsync(withContacts: true); });
            }
        }

        private IEnumerable<AsyncRelayCommand> AllCommands()
        {
            yield return RefreshCommand; yield return AddContactCommand; yield return RemoveContactCommand; yield return NewChatCommand;
            yield return AcceptContactCommand; yield return RejectContactCommand; yield return CancelContactRequestCommand;
            yield return AcceptCommand; yield return RejectCommand; yield return CloseChatCommand; yield return ConnectCommand; yield return DisconnectCommand;
        }

        // свойства экрана

        public ChatItem SelectedChat
        {
            get => _selected;
            set
            {
                if (!SetProperty(ref _selected, value)) return;
                _fingerprint = "";
                SwitchConversation(value);
                OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(NoSelection)); OnPropertyChanged(nameof(FingerprintText));
                RefreshCommands();
                _ = UpdateFingerprintAsync();
            }
        }


        public ConversationViewModel Conversation { get => _conversation; private set => SetProperty(ref _conversation, value); }

        private void SwitchConversation(ChatItem chat)
        {
            if (chat == null) { Conversation = null; return; }
            if (!_conversations.TryGetValue(chat.ChatId, out var conv))
            {
                conv = new ConversationViewModel(_app, _ctx, _dialogs, chat);
                conv.Failure += (_, ex) => { try { Failure?.Invoke(this, ex); } catch { } };
                _conversations[chat.ChatId] = conv;
            }
            Conversation = conv;
            _ = conv.LoadAsync();
        }


        public bool HasActiveWork => _conversations.Values.Any(c => c.HasActiveWork);
        
        public string ActiveWorkText => string.Join("; ", _conversations.Values
            .Where(c => c.HasActiveWork).Select(c => c.PeerLogin + ": " + c.ActiveWorkText));

        public bool HasSelection => SelectedChat != null;
        public bool NoSelection => SelectedChat == null;
        public bool HasInvitations => Invitations.Count > 0;
        public bool HasNoChats => Chats.Count == 0;
        public bool HasNoContacts => Contacts.Count == 0;
        public bool HasContactRequests => ContactRequests.Count > 0;


        public string FingerprintText => SelectedChat != null && SelectedChat.IsClosed ? "" : string.IsNullOrEmpty(_fingerprint)
            ? (SelectedChat != null && SelectedChat.IsPending ? "появится, когда обмен ключами завершится" : "")
            : _fingerprint;

        public string NewContactLogin
        {
            get => _newContactLogin;
            set { if (SetProperty(ref _newContactLogin, value ?? "")) AddContactCommand.RaiseCanExecuteChanged(); }
        }

        public string StatusText { get => _status; private set => SetProperty(ref _status, value ?? ""); }
        public bool IsError { get => _isError; private set => SetProperty(ref _isError, value); }

        private void Info(string text) { IsError = false; StatusText = text; }
        private void Fail(string text) { IsError = true; StatusText = text; }

        private void OnListChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            OnPropertyChanged(nameof(HasInvitations)); OnPropertyChanged(nameof(HasNoChats)); OnPropertyChanged(nameof(HasNoContacts));
            OnPropertyChanged(nameof(HasContactRequests));
        }

        private void RefreshCommands()
        {
            foreach (var c in AllCommands()) c.RaiseCanExecuteChanged();
        }

        private void OnUnexpected(Exception ex)
        {
            Fail("Непредвиденная ошибка. Подробности записаны в журнал.");
            try { Failure?.Invoke(this, ex); } catch { }
        }

        // события службы чатов (из фоновых потоков)

        private void OnChatsChanged(object sender, EventArgs e) => _app.Dispatcher.Post(() => { if (!_disposed) _ = SafeRefreshAsync(); });

        private void OnInvitationReceived(object sender, InvitationEventArgs e)
        {
            string from = e.Invitation.InitiatorLogin;
            _app.Dispatcher.Post(() => { if (!_disposed) Info("Новое приглашение от " + from + "."); });
        }

        private void OnChatActivated(object sender, ChatIdEventArgs e)
        {
            _app.Dispatcher.Post(() =>
            {
                if (_disposed) return;
                string who = Chats.FirstOrDefault(c => c.ChatId == e.ChatId)?.PeerLogin;
                Info(string.IsNullOrEmpty(who) ? "Чат стал активным." : "Чат с " + who + " стал активным.");
            });
        }

        private void OnChatClosed(object sender, ChatClosedEventArgs e)
        {
            _app.Dispatcher.Post(() =>
            {
                if (_disposed) return;
                string who = Chats.FirstOrDefault(c => c.ChatId == e.ChatId)?.PeerLogin;
                Info((string.IsNullOrEmpty(who) ? "Чат закрыт. " : "Чат с " + who + " закрыт. ") + e.Reason);
            });
        }

        private async Task SafeRefreshAsync(bool withContacts = false)
        {
            try
            {
                await RefreshAsync();
                // заявки в контакты приходят без push-уведомления, поэтому при автообновлении перечитываем и их
                if (withContacts && !_disposed) await LoadContactsAsync();
            }
            catch (Exception ex) { OnUnexpected(ex); }
        }

        // загрузка


        public async Task LoadAsync()
        {
            try { await RefreshAllAsync(); }
            catch (Exception ex) { OnUnexpected(ex); }
        }


        public async Task RefreshAllAsync()
        {
            await RefreshAsync();
            await LoadContactsAsync();
        }


        public async Task RefreshAsync()
        {
            TaskCompletionSource mine = null;
            Task follow = null;
            lock (_lock)
            {
                if (_running != null)
                {
                    _again = true;
                    follow = _running.Task;
                }
                else _running = mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            if (follow != null) { await follow; return; }

            try
            {
                while (true)
                {
                    lock (_lock) _again = false;
                    await ReloadChatsOnceAsync();
                    lock (_lock) { if (!_again) break; }
                }
            }
            finally
            {
                lock (_lock) _running = null;
                mine.TrySetResult();
            }
        }

        private async Task ReloadChatsOnceAsync()
        {
            if (_disposed) return;
            IReadOnlyList<Storage.LocalChat> local;
            try { local = await _ctx.Chats.GetChatsAsync(); }
            catch (Exception) { Fail("Не удалось прочитать список чатов."); return; }


            Dictionary<Guid, ChatInfo> server = null;
            try
            {
                var listed = await _app.Api.GetChatsAsync();
                if (listed.IsOk) server = listed.Value.ToDictionary(c => c.ChatId);
            }
            catch (OperationCanceledException) { }
            if (_disposed) return;

            Guid me = _app.Session.UserId;
            var desired = new List<ChatItem>();
            foreach (var chat in local.OrderByDescending(c => c.CreatedAtUtc))
            {
                ChatItem item = Chats.FirstOrDefault(c => c.ChatId == chat.ChatId) ?? new ChatItem(chat.ChatId);
                bool mine = false, theirs = false;
                if (server != null && server.TryGetValue(chat.ChatId, out ChatInfo info))
                {
                    bool iAmInitiator = info.InitiatorId == me;
                    mine = iAmInitiator ? info.InitiatorConnected : info.PeerConnected;
                    theirs = iAmInitiator ? info.PeerConnected : info.InitiatorConnected;
                }
                else if (server == null)
                {
                    mine = item.IsConnected; theirs = item.PeerConnected;
                }
                item.Update(chat, mine, theirs);
                desired.Add(item);
            }
            SyncList(Chats, desired);
            if (SelectedChat != null && !Chats.Contains(SelectedChat)) SelectedChat = null;

            var invites = _ctx.Chats.Invitations.Select(i => new InvitationItem(i.ChatId, i.InitiatorLogin,
                $"{i.Algorithm} · {i.Mode} · {i.Padding}")).ToList();
            var desiredInvites = new List<InvitationItem>();
            foreach (var inv in invites) desiredInvites.Add(Invitations.FirstOrDefault(x => x.ChatId == inv.ChatId) ?? inv);
            SyncList(Invitations, desiredInvites);

            RefreshCommands();
            await UpdateFingerprintAsync();
        }


        private static void SyncList<T>(ObservableCollection<T> list, List<T> desired) where T : class
        {
            for (int i = list.Count - 1; i >= 0; i--)
                if (!desired.Contains(list[i])) list.RemoveAt(i);
            for (int i = 0; i < desired.Count; i++)
            {
                if (i < list.Count && ReferenceEquals(list[i], desired[i])) continue;
                int at = list.IndexOf(desired[i]);
                if (at < 0) list.Insert(i, desired[i]); else list.Move(at, i);
            }
        }

        public async Task LoadContactsAsync()
        {
            var r = await _app.Api.GetContactsAsync();
            if (_disposed) return;
            if (!r.IsOk) { Fail(ChatService.Text(r.Error)); return; }
            var desired = new List<ContactItem>();
            foreach (var c in r.Value.OrderBy(c => c.Login, StringComparer.OrdinalIgnoreCase))
                desired.Add(Contacts.FirstOrDefault(x => x.UserId == c.UserId) ?? new ContactItem(c.UserId, c.Login));
            SyncList(Contacts, desired);

            var req = await _app.Api.GetContactRequestsAsync();
            if (_disposed) return;
            if (!req.IsOk) { Fail(ChatService.Text(req.Error)); return; }
            var desiredReq = new List<ContactRequestItem>();
            foreach (var q in req.Value.OrderByDescending(q => q.Incoming).ThenBy(q => q.Login, StringComparer.OrdinalIgnoreCase))
                desiredReq.Add(ContactRequests.FirstOrDefault(x => x.UserId == q.UserId && x.Incoming == q.Incoming)
                               ?? new ContactRequestItem(q.UserId, q.Login, q.Incoming));
            SyncList(ContactRequests, desiredReq);
        }

        private async Task UpdateFingerprintAsync()
        {
            ChatItem chat = SelectedChat;
            string text = "";
            if (chat != null)
            {
                try { text = await _ctx.Chats.GetFingerprintAsync(chat.ChatId) ?? ""; }
                catch (Exception) { text = ""; }
            }
            if (!ReferenceEquals(chat, SelectedChat) || _disposed) return;
            if (_fingerprint != text)
            {
                _fingerprint = text;
                OnPropertyChanged(nameof(FingerprintText));
            }
        }

        // контакты

        private async Task AddContactAsync(CancellationToken ct)
        {
            string login = NewContactLogin.Trim();
            var r = await _app.Api.AddContactAsync(login, ct);
            if (!r.IsOk) { Fail(ChatService.Text(r.Error)); return; }
            NewContactLogin = "";
            Info(r.Value.Status == ContactStates.Pending
                ? "Заявка пользователю " + r.Value.Login + " отправлена. Контакт появится, когда он её примет."
                : "Контакт " + r.Value.Login + " добавлен.");
            await LoadContactsAsync();
        }

        private async Task AcceptContactAsync(ContactRequestItem request, CancellationToken ct)
        {
            if (request == null || !request.Incoming) return;
            var r = await _app.Api.AcceptContactRequestAsync(request.UserId, ct);
            if (!r.IsOk) Fail(ChatService.Text(r.Error));
            else Info("Заявка от " + request.Login + " принята: контакт добавлен.");
            await LoadContactsAsync();
        }

        private async Task RejectContactAsync(ContactRequestItem request, CancellationToken ct)
        {
            if (request == null || !request.Incoming) return;
            var r = await _app.Api.RejectContactRequestAsync(request.UserId, ct);
            if (!r.IsOk) Fail(ChatService.Text(r.Error));
            else Info("Заявка от " + request.Login + " отклонена.");
            await LoadContactsAsync();
        }

        private async Task CancelContactRequestAsync(ContactRequestItem request, CancellationToken ct)
        {
            if (request == null || request.Incoming) return;
            var r = await _app.Api.RemoveContactAsync(request.UserId, ct);
            if (!r.IsOk) Fail(ChatService.Text(r.Error));
            else Info("Заявка пользователю " + request.Login + " отозвана.");
            await LoadContactsAsync();
        }

        private async Task RemoveContactAsync(ContactItem contact, CancellationToken ct)
        {
            if (contact == null) return;
            if (!_dialogs.Confirm("Удалить контакт " + contact.Login + "?", "Контакты")) return;
            var r = await _app.Api.RemoveContactAsync(contact.UserId, ct);
            if (!r.IsOk) { Fail(ChatService.Text(r.Error)); return; }
            Info("Контакт " + contact.Login + " удалён.");
            await LoadContactsAsync();
        }

        // чаты

        private async Task NewChatAsync()
        {
            await LoadContactsAsync();
            if (Contacts.Count == 0) { Fail("Сначала добавьте контакт на вкладке «Контакты»."); return; }
            var vm = new NewChatViewModel(_ctx.Chats, Contacts.ToList(), _app.Dispatcher);
            bool created = _dialogs.ShowDialog(vm);
            if (created && vm.Created != null)
                Info("Приглашение отправлено пользователю " + vm.Created.PeerLogin + ". Чат станет активным, когда он его примет.");
            await RefreshAsync();
        }

        private async Task AcceptAsync(InvitationItem invitation, CancellationToken ct)
        {
            if (invitation == null) return;
            var r = await _ctx.Chats.AcceptAsync(invitation.ChatId, ct);
            if (r.IsOk) Info("Приглашение от " + invitation.FromLogin + " принято: чат активен.");
            else if (r.WillRetry) Info(r.ErrorMessage);
            else Fail(r.ErrorMessage);
            await RefreshAsync();
        }

        private async Task RejectAsync(InvitationItem invitation, CancellationToken ct)
        {
            if (invitation == null) return;
            var r = await _ctx.Chats.RejectAsync(invitation.ChatId, ct);
            if (r.IsOk) Info("Приглашение от " + invitation.FromLogin + " отклонено.");
            else Fail(r.ErrorMessage);
            await RefreshAsync();
        }

        private async Task CloseSelectedAsync(CancellationToken ct)
        {
            ChatItem chat = SelectedChat;
            if (chat == null || chat.IsClosed) return;
            if (!_dialogs.Confirm("Закрыть чат с " + chat.PeerLogin + "? Ключ чата будет удалён с этого устройства, продолжить переписку будет нельзя.", "Закрыть чат")) return;
            var r = await _ctx.Chats.CloseAsync(chat.ChatId, ct);
            if (!r.IsOk) Fail(r.ErrorMessage);
            else if (r.WillRetry) Info("Чат закрыт у вас. Сервер узнает об этом, когда связь восстановится.");
            else Info("Чат с " + chat.PeerLogin + " закрыт.");
            await RefreshAsync();
        }

        private async Task SetConnectedAsync(bool connect, CancellationToken ct)
        {
            ChatItem chat = SelectedChat;
            if (chat == null) return;
            var r = connect ? await _ctx.Chats.ConnectAsync(chat.ChatId, ct) : await _ctx.Chats.DisconnectAsync(chat.ChatId, ct);
            if (!r.IsOk) { Fail(r.ErrorMessage); return; }
            Info(connect ? "Вы подключены к чату с " + chat.PeerLogin + "." : "Вы отключены от чата с " + chat.PeerLogin + ".");
            await RefreshAsync();
        }

        public void Dispose()
        {
            _disposed = true;
            try { _autoCts.Cancel(); } catch { }
            foreach (var conv in _conversations.Values) conv.Dispose();
            _conversations.Clear();
            _ctx.Chats.ChatsChanged -= OnChatsChanged;
            _ctx.Chats.InvitationReceived -= OnInvitationReceived;
            _ctx.Chats.ChatActivated -= OnChatActivated;
            _ctx.Chats.ChatClosed -= OnChatClosed;
        }
    }
}
