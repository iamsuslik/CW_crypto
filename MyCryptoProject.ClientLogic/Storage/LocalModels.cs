using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

namespace MyCryptoProject.ClientLogic.Storage
{
    public enum LocalChatRole { Initiator = 1, Invitee = 2 }

    public enum LocalChatState { Pending = 1, Active = 2, Closed = 3 }

    public enum MessageDirection { Sent = 1, Received = 2 }


    public enum MessageStatus
    {
        Sending = 1, Sent = 2, Failed = 3,
        Receiving = 4, Decrypting = 5, Received = 6, Undecryptable = 7
    }

    public sealed class LocalChat
    {
        public Guid ChatId { get; set; }
        public Guid PeerId { get; set; }
        public string PeerLogin { get; set; }
        public LocalChatRole Role { get; set; }
        public CipherAlgorithm Algorithm { get; set; }
        public CipherMode Mode { get; set; }
        public PaddingMode Padding { get; set; }
        public LocalChatState State { get; set; }


        public byte[] MyPublicKey { get; set; }
        public byte[] PeerPublicKey { get; set; }

        // Защищённый закрытый показатель x. Есть только у инициатора, пока чат ждёт ответа.  через KeyStore
        public byte[] SecretBlob { get; set; }
        // Защищённый ключ чата K. Есть, пока чат активен.  через KeyStore
        public byte[] KeyBlob { get; set; }

        public DateTime CreatedAtUtc { get; set; }
        public DateTime? ClosedAtUtc { get; set; }

        public LocalChat Clone()
        {
            var c = (LocalChat)MemberwiseClone();
            c.MyPublicKey = (byte[])MyPublicKey?.Clone();
            c.PeerPublicKey = (byte[])PeerPublicKey?.Clone();
            c.SecretBlob = (byte[])SecretBlob?.Clone();
            c.KeyBlob = (byte[])KeyBlob?.Clone();
            return c;
        }
    }


    public sealed class LocalMessage
    {
        public Guid MessageId { get; set; }
        public Guid ChatId { get; set; }
        public MessageDirection Direction { get; set; }
        public MessageKind Kind { get; set; }
        public DateTime SentAtUtc { get; set; }
        public string Text { get; set; }
        public string FileName { get; set; }
        public string MimeType { get; set; }
        public long? FileSize { get; set; }
        // Путь к файлу относительно папки пользователя (см. UserDataPaths): база переносима и не хранит чужих путей
        public string RelativePath { get; set; }
        public MessageStatus Status { get; set; }
        public string Error { get; set; }

        public LocalMessage Clone() => (LocalMessage)MemberwiseClone();
    }

    // всегда UTC
    public static class LocalTime
    {
        public const string Format = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

        public static DateTime Normalize(DateTime t) => t.Kind switch
        {
            DateTimeKind.Utc => t,
            DateTimeKind.Local => t.ToUniversalTime(),
            _ => DateTime.SpecifyKind(t, DateTimeKind.Utc)
        };

        public static string ToDb(DateTime t) => Normalize(t).ToString(Format, System.Globalization.CultureInfo.InvariantCulture);

        public static DateTime FromDb(string s) =>
            DateTime.ParseExact(s, Format, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
    }
}
