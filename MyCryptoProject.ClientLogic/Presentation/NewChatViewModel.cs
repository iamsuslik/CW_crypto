using MyCryptoProject.ClientLogic.Chats;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Core.Enums;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class NewChatViewModel : ObservableObject
    {
        private readonly ChatService _chats;
        private ContactItem _contact;
        private OptionItem<CipherAlgorithm> _algorithm;
        private OptionItem<CipherMode> _mode;
        private OptionItem<PaddingMode> _padding;
        private string _status = "";
        private bool _isError, _isBusy;

        public IReadOnlyList<ContactItem> Contacts { get; }
        public IReadOnlyList<OptionItem<CipherAlgorithm>> Algorithms { get; }
        public IReadOnlyList<OptionItem<CipherMode>> Modes { get; }
        public IReadOnlyList<OptionItem<PaddingMode>> Paddings { get; }

        public AsyncRelayCommand CreateCommand { get; }
        public RelayCommand CancelCommand { get; }
        
        public LocalChat Created { get; private set; }


        public event EventHandler<bool> CloseRequested;

        public NewChatViewModel(ChatService chats, IEnumerable<ContactItem> contacts, IUiDispatcher ui = null)
        {
            _chats = chats ?? throw new ArgumentNullException(nameof(chats));
            Contacts = (contacts ?? throw new ArgumentNullException(nameof(contacts))).OrderBy(c => c.Login, StringComparer.OrdinalIgnoreCase).ToList();
            Algorithms = Enum.GetValues<CipherAlgorithm>().Select(a => new OptionItem<CipherAlgorithm>(a, ChatNames.Algorithm(a))).ToList();
            Modes = Enum.GetValues<CipherMode>().Select(m => new OptionItem<CipherMode>(m, ChatNames.Mode(m))).ToList();
            Paddings = Enum.GetValues<PaddingMode>().Select(p => new OptionItem<PaddingMode>(p, ChatNames.Padding(p))).ToList();
            _algorithm = Algorithms.First();
            _mode = Modes.FirstOrDefault(m => m.Value == CipherMode.CBC) ?? Modes.First();
            _padding = Paddings.FirstOrDefault(p => p.Value == PaddingMode.PKCS7) ?? Paddings.First();
            if (Contacts.Count > 0) _contact = Contacts[0];

            CreateCommand = new AsyncRelayCommand(CreateAsync, () => CanCreate, ui);
            CancelCommand = new RelayCommand(Cancel, null, ui);
        }

        public ContactItem SelectedContact { get => _contact; set { if (SetProperty(ref _contact, value)) Refresh(); } }
        public OptionItem<CipherAlgorithm> SelectedAlgorithm { get => _algorithm; set { if (SetProperty(ref _algorithm, value)) Refresh(); } }
        public OptionItem<CipherMode> SelectedMode { get => _mode; set { if (SetProperty(ref _mode, value)) Refresh(); } }
        public OptionItem<PaddingMode> SelectedPadding { get => _padding; set { if (SetProperty(ref _padding, value)) Refresh(); } }

        public string StatusText { get => _status; private set => SetProperty(ref _status, value ?? ""); }
        public bool IsError { get => _isError; private set => SetProperty(ref _isError, value); }
        public bool IsBusy
        {
            get => _isBusy;
            private set { if (!SetProperty(ref _isBusy, value)) return; OnPropertyChanged(nameof(IsIdle)); Refresh(); }
        }
        public bool IsIdle => !IsBusy;
        public bool HasContacts => Contacts.Count > 0;
        public bool HasNoContacts => Contacts.Count == 0;

        public bool CanCreate => !IsBusy && SelectedContact != null && SelectedAlgorithm != null && SelectedMode != null && SelectedPadding != null;

        private void Refresh()
        {
            CreateCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanCreate));
        }

        private async Task CreateAsync(CancellationToken ct)
        {
            IsBusy = true;
            IsError = false; StatusText = "Создаём чат и обмениваемся ключами…";
            try
            {
                var r = await _chats.CreateChatAsync(SelectedContact.Login, SelectedAlgorithm.Value, SelectedMode.Value, SelectedPadding.Value, ct);
                if (!r.IsOk) { IsError = true; StatusText = r.ErrorMessage; return; }
                Created = r.Value;
                StatusText = "";
                CloseRequested?.Invoke(this, true);
            }
            catch (OperationCanceledException) { IsError = false; StatusText = "Создание отменено."; }
            finally { IsBusy = false; }
        }

        private void Cancel()
        {
            CreateCommand.Cancel();
            if (Created == null) CloseRequested?.Invoke(this, false);
        }
    }
}
