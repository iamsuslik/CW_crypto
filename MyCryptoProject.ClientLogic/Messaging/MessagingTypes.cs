using MyCryptoProject.Core.Messaging;

namespace MyCryptoProject.ClientLogic.Messaging
{
    public static class MessagingCodes
    {
        public const string ChatNotFound = "chat_not_found";
        public const string ChatNotActive = "chat_not_active";
        public const string NoKey = "no_key";
        public const string KeyUnreadable = "key_unreadable";
        public const string TooLarge = "too_large";
        public const string FileError = "file_error";
        public const string InvalidInput = "invalid_input";
        public const string AlreadySent = "already_sent";
        public const string Disposed = "disposed";
    }


    public class MessagingResult
    {
        public string ErrorCode { get; init; }
        public string ErrorMessage { get; init; }
        public bool IsOk => ErrorCode == null;
        public override string ToString() => IsOk ? "ok" : $"{ErrorCode}: {ErrorMessage}";
    }

    public sealed class PrepareResult : MessagingResult
    {
        public PreparedMessage Message { get; init; }
        public static PrepareResult Ok(PreparedMessage m) => new() { Message = m };
        public static PrepareResult Fail(string code, string message) => new() { ErrorCode = code, ErrorMessage = message };
    }

    public sealed class SendResult : MessagingResult
    {
        public Guid MessageId { get; init; }
        public static SendResult Ok(Guid id) => new() { MessageId = id };
        public static SendResult Fail(Guid id, string code, string message) => new() { MessageId = id, ErrorCode = code, ErrorMessage = message };
    }

    public enum MessagePhase { Encrypting, Uploading, Receiving, Decrypting }

    public readonly record struct MessageProgress(Guid ChatId, Guid MessageId, MessagePhase Phase, double Fraction);


    public sealed class MessageChangedEventArgs : EventArgs
    {
        public Guid ChatId { get; }
        public Guid MessageId { get; }
        public MessageChangedEventArgs(Guid chatId, Guid messageId) { ChatId = chatId; MessageId = messageId; }
    }

    public interface IFragmentHandler
    {
        Task<FragmentOutcome> OnFragmentAsync(IncomingFragment fragment, CancellationToken ct = default);
    }

    public sealed record IncomingFragment(
        Guid ChatId, Guid MessageId, Guid SenderId, int Index, int Total, byte Version, byte[] Iv, byte[] Delta, byte[] Payload);


    public sealed class PreparedMessage : IDisposable
    {
        public Guid MessageId { get; }
        public Guid ChatId { get; }
        public MessageKind Kind { get; }
        public DateTime SentAtUtc { get; }
        public string Text { get; }
        public string FileName { get; }
        public string MimeType { get; }
        public long? FileSize { get; }
        public string SourcePath { get; }
        public CipherParams Params { get; }
        public string CiphertextPath { get; }
        public long CiphertextLength { get; }
        public int FragmentCount { get; }
        public bool IsDisposed { get; private set; }

        internal PreparedMessage(Guid messageId, Guid chatId, MessageKind kind, DateTime sentAtUtc, string text, string fileName,
            string mimeType, long? fileSize, string sourcePath, CipherParams p, string ciphertextPath, long ciphertextLength, int fragmentCount)
        {
            MessageId = messageId; ChatId = chatId; Kind = kind; SentAtUtc = sentAtUtc; Text = text; FileName = fileName;
            MimeType = mimeType; FileSize = fileSize; SourcePath = sourcePath; Params = p;
            CiphertextPath = ciphertextPath; CiphertextLength = ciphertextLength; FragmentCount = fragmentCount;
        }

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            try { File.Delete(CiphertextPath); } catch { /* временный файл: уберёт очистка при запуске */ }
        }
    }


    public static class MimeTypes
    {
        private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
            [".bmp"] = "image/bmp", [".webp"] = "image/webp",
            [".txt"] = "text/plain", [".pdf"] = "application/pdf", [".zip"] = "application/zip",
            [".doc"] = "application/msword", [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xls"] = "application/vnd.ms-excel", [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".mp3"] = "audio/mpeg", [".mp4"] = "video/mp4"
        };

        public static string FromFileName(string fileName)
        {
            string ext = Path.GetExtension(fileName ?? "");
            return !string.IsNullOrEmpty(ext) && Map.TryGetValue(ext, out string mime) ? mime : MessageWriter.DefaultFileMime;
        }

        public static bool IsImage(string mime) => mime != null && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class RelayProgress : IProgress<double>
    {
        private readonly Action<double> _report;
        public RelayProgress(Action<double> report) { _report = report; }
        public void Report(double value) => _report(value < 0 ? 0 : value > 1 ? 1 : value);
    }
}
