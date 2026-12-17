using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Core.Messaging;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public static class FileSizes
    {
        public static string Format(long? bytes)
        {
            if (bytes == null) return "";
            double b = bytes.Value;
            if (b < 1024) return bytes.Value + " Б";
            if (b < 1024 * 1024) return (b / 1024).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " КБ";
            if (b < 1024L * 1024 * 1024) return (b / (1024 * 1024)).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " МБ";
            return (b / (1024.0 * 1024 * 1024)).ToString("0.##", System.Globalization.CultureInfo.CurrentCulture) + " ГБ";
        }
    }


    public sealed class MessageItem : ObservableObject
    {
        public const long MaxPreviewBytes = 20L * 1024 * 1024;

        private string _text = "", _fileName = "", _sizeText = "", _statusText = "", _errorText = "", _timeText = "", _imagePath;
        private bool _isFile, _isImage, _canSave, _showProgress, _canCancel, _isFailed;
        private double _progress;
        private string _progressText = "";
        private MessageStatus _status;

        public Guid MessageId { get; }
        public bool IsMine { get; private set; }
        public DateTime SentAtUtc { get; private set; }

        public MessageItem(Guid messageId) { MessageId = messageId; }

        public string TimeText { get => _timeText; private set => SetProperty(ref _timeText, value); }
        public string Text { get => _text; private set => SetProperty(ref _text, value); }
        public bool IsFile { get => _isFile; private set { if (SetProperty(ref _isFile, value)) OnPropertyChanged(nameof(IsText)); } }
        public bool IsText => !IsFile;
        public string FileName { get => _fileName; private set => SetProperty(ref _fileName, value); }
        public string SizeText { get => _sizeText; private set => SetProperty(ref _sizeText, value); }
        public bool IsImage { get => _isImage; private set => SetProperty(ref _isImage, value); }


        public string ImagePath
        {
            get => _imagePath;
            private set { if (SetProperty(ref _imagePath, value)) OnPropertyChanged(nameof(HasImage)); }
        }
        
        internal string SourcePath { get; set; }

        public bool HasImage => !string.IsNullOrEmpty(ImagePath);
        
        public bool ShowFileCard => IsFile && !HasImage;

        public bool CanSave { get => _canSave; private set => SetProperty(ref _canSave, value); }
        public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
        public string ErrorText { get => _errorText; private set { if (SetProperty(ref _errorText, value)) OnPropertyChanged(nameof(HasError)); } }
        public bool HasError => !string.IsNullOrEmpty(ErrorText);
        public bool IsFailed { get => _isFailed; private set => SetProperty(ref _isFailed, value); }
        public MessageStatus Status { get => _status; private set => SetProperty(ref _status, value); }

        public bool ShowProgress { get => _showProgress; private set => SetProperty(ref _showProgress, value); }
        public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }
        public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
        
        public bool CanCancel { get => _canCancel; private set => SetProperty(ref _canCancel, value); }


        public void Update(LocalMessage m, string absolutePath, bool fileExists)
        {
            IsMine = m.Direction == MessageDirection.Sent;
            OnPropertyChanged(nameof(IsMine));
            SentAtUtc = m.SentAtUtc;
            TimeText = FormatTime(m.SentAtUtc);
            IsFile = m.Kind == MessageKind.File;
            Text = m.Text ?? "";
            FileName = m.FileName ?? "";
            SizeText = SizeText_(m);
            Status = m.Status;

            bool good = m.Status == MessageStatus.Sent || m.Status == MessageStatus.Received;
            bool haveFile = IsFile && good && fileExists && !string.IsNullOrEmpty(absolutePath);
            IsImage = IsFile && MimeTypes.IsImage(m.MimeType);
            ImagePath = haveFile && IsImage && (m.FileSize ?? long.MaxValue) <= MaxPreviewBytes ? absolutePath : null;
            OnPropertyChanged(nameof(ShowFileCard));
            CanSave = haveFile;

            StatusText = StatusOf(m);
            IsFailed = m.Status == MessageStatus.Failed || m.Status == MessageStatus.Undecryptable;
            ErrorText = IsFailed ? (m.Error ?? "") : "";

            bool busy = m.Status == MessageStatus.Receiving || m.Status == MessageStatus.Decrypting;
            CanCancel = busy && m.Direction == MessageDirection.Received;
            if (busy)
            {
                if (!ShowProgress) { ShowProgress = true; Progress = 0; ProgressText = m.Status == MessageStatus.Decrypting ? "Расшифровка" : "Приём"; }
            }
            else { ShowProgress = false; Progress = 0; ProgressText = ""; }
        }


        public void ApplyProgress(MessagePhase phase, double fraction)
        {
            if (phase != MessagePhase.Receiving && phase != MessagePhase.Decrypting) return;
            ShowProgress = true;
            Progress = fraction < 0 ? 0 : fraction > 1 ? 1 : fraction;
            ProgressText = (phase == MessagePhase.Decrypting ? "Расшифровка " : "Приём ") + (int)(Progress * 100) + " %";
        }

        private static string SizeText_(LocalMessage m) => m.Kind == MessageKind.File ? FileSizes.Format(m.FileSize) : "";

        private static string FormatTime(DateTime utc)
        {
            DateTime local = LocalTime.Normalize(utc).ToLocalTime();
            return local.Date == DateTime.Now.Date ? local.ToString("HH:mm") : local.ToString("dd.MM HH:mm");
        }

        private static string StatusOf(LocalMessage m) => m.Status switch
        {
            MessageStatus.Sending => "Отправляется…",
            MessageStatus.Sent => "Отправлено",
            MessageStatus.Failed => m.Direction == MessageDirection.Sent ? "Не отправлено" : "Не получено",
            MessageStatus.Receiving => "Приём…",
            MessageStatus.Decrypting => "Расшифровка…",
            MessageStatus.Undecryptable => "Не удалось расшифровать",
            _ => ""
        };
    }
}
