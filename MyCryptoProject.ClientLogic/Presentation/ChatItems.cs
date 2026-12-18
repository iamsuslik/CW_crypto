using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Core.Enums;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public static class ChatNames
    {
        public static string Algorithm(CipherAlgorithm a) => a.ToString();
        public static string Mode(CipherMode m) => m.ToString();
        public static string Padding(PaddingMode p) => p switch
        {
            PaddingMode.AnsiX923 => "ANSI X.923",
            PaddingMode.Iso10126 => "ISO 10126",
            _ => p.ToString()
        };

        public static string Details(CipherAlgorithm a, CipherMode m, PaddingMode p) => $"{Algorithm(a)} · {Mode(m)} · {Padding(p)}";
    }

    public sealed class OptionItem<T>
    {
        public T Value { get; }
        public string Name { get; }
        public OptionItem(T value, string name) { Value = value; Name = name; }
        public override string ToString() => Name;
    }

    public sealed class ContactItem
    {
        public Guid UserId { get; }
        public string Login { get; }
        public ContactItem(Guid userId, string login) { UserId = userId; Login = login; }
        public override string ToString() => Login;
    }

    // Заявка в контакты: входящая или исходящая
    public sealed class ContactRequestItem
    {
        public Guid UserId { get; }
        public string Login { get; }
        public bool Incoming { get; }
        public bool Outgoing => !Incoming;
        public string Details => Incoming ? "хочет добавить вас в контакты" : "заявка отправлена, ждём ответа";
        public ContactRequestItem(Guid userId, string login, bool incoming) { UserId = userId; Login = login; Incoming = incoming; }
        public override string ToString() => Login;
    }

    public sealed class InvitationItem
    {
        public Guid ChatId { get; }
        public string FromLogin { get; }
        public string Details { get; }
        public InvitationItem(Guid chatId, string fromLogin, string details) { ChatId = chatId; FromLogin = fromLogin; Details = details; }
    }

    public sealed class ChatItem : ObservableObject
    {
        private string _peerLogin = "", _details = "";
        private LocalChatState _state;
        private LocalChatRole _role;
        private bool _connected, _peerConnected;
        private DateTime _createdAtUtc;

        public Guid ChatId { get; }
        public ChatItem(Guid chatId) { ChatId = chatId; }

        public string PeerLogin { get => _peerLogin; private set => SetProperty(ref _peerLogin, value); }
        
        
        public CipherAlgorithm Algorithm { get; private set; }
        public CipherMode Mode { get; private set; }
        public string Details { get => _details; private set => SetProperty(ref _details, value); }
        public DateTime CreatedAtUtc { get => _createdAtUtc; private set => SetProperty(ref _createdAtUtc, value); }
        public LocalChatState State
        {
            get => _state;
            private set
            {
                if (!SetProperty(ref _state, value)) return;
                OnPropertyChanged(nameof(StateText)); OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(IsPending)); OnPropertyChanged(nameof(IsClosed)); OnPropertyChanged(nameof(ConnectionText));
            }
        }

        public bool IsActive => State == LocalChatState.Active;
        public bool IsPending => State == LocalChatState.Pending;
        public bool IsClosed => State == LocalChatState.Closed;

        public bool IsConnected
        {
            get => _connected;
            private set { if (SetProperty(ref _connected, value)) OnPropertyChanged(nameof(ConnectionText)); }
        }

        public bool PeerConnected
        {
            get => _peerConnected;
            private set { if (SetProperty(ref _peerConnected, value)) OnPropertyChanged(nameof(ConnectionText)); }
        }

        public string StateText => State switch
        {
            LocalChatState.Active => "Активен",
            LocalChatState.Closed => "Закрыт",
            _ => _role == LocalChatRole.Invitee ? "Принято, ждём подтверждения" : "Ожидает ответа"
        };

        public string ConnectionText => !IsActive ? "" :
            (IsConnected ? "Вы подключены" : "Вы не подключены") + (PeerConnected ? ", собеседник подключён" : ", собеседник не подключён");

        public void Update(LocalChat chat, bool connected, bool peerConnected)
        {
            _role = chat.Role;
            PeerLogin = chat.PeerLogin ?? "";
            Algorithm = chat.Algorithm;
            Mode = chat.Mode;
            Details = ChatNames.Details(chat.Algorithm, chat.Mode, chat.Padding);
            CreatedAtUtc = chat.CreatedAtUtc;
            State = chat.State;
            OnPropertyChanged(nameof(StateText));
            IsConnected = connected && chat.State == LocalChatState.Active;
            PeerConnected = peerConnected && chat.State == LocalChatState.Active;
        }
    }
}
