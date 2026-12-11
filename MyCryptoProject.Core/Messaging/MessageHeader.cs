using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class MessageHeader
    {
        // Размер постоянной части заголовка без имени и MIME: 1 + 8 + 2 + 2 + 8
        public const int FixedPartSize = 21;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public MessageKind Kind { get; }
        public DateTimeOffset SentAt { get; }
        public string FileName { get; }
        public string MimeType { get; }
        public long ContentLength { get; }

        public MessageHeader(MessageKind kind, DateTimeOffset sentAt, string fileName, string mimeType, long contentLength)
        {
            if (kind != MessageKind.Text && kind != MessageKind.File)
                throw new MessageFormatException($"Неизвестный тип сообщения: {(byte)kind}.");
            fileName ??= "";
            mimeType ??= "";
            if (kind == MessageKind.Text && fileName.Length != 0)
                throw new ArgumentException("У текстового сообщения не бывает имени файла.", nameof(fileName));
            if (StrictUtf8.GetByteCount(fileName) > MessageLimits.MaxFileNameBytes)
                throw new ArgumentException($"Имя файла длиннее {MessageLimits.MaxFileNameBytes} байт.", nameof(fileName));
            if (StrictUtf8.GetByteCount(mimeType) > MessageLimits.MaxMimeBytes)
                throw new ArgumentException($"Тип MIME длиннее {MessageLimits.MaxMimeBytes} байт.", nameof(mimeType));
            if (contentLength < 0) throw new ArgumentOutOfRangeException(nameof(contentLength));

            Kind = kind;
            SentAt = DateTimeOffset.FromUnixTimeMilliseconds(sentAt.ToUnixTimeMilliseconds());   // с точностью до мс
            FileName = fileName;
            MimeType = mimeType;
            ContentLength = contentLength;
        }

        public int SerializedLength =>
            FixedPartSize + StrictUtf8.GetByteCount(FileName) + StrictUtf8.GetByteCount(MimeType);

        public byte[] ToBytes()
        {
            byte[] name = StrictUtf8.GetBytes(FileName);
            byte[] mime = StrictUtf8.GetBytes(MimeType);
            byte[] r = new byte[FixedPartSize + name.Length + mime.Length];
            int p = 0;
            r[p++] = (byte)Kind;
            BinaryPrimitives.WriteInt64BigEndian(r.AsSpan(p, 8), SentAt.ToUnixTimeMilliseconds()); p += 8;
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(p, 2), (ushort)name.Length); p += 2;
            name.CopyTo(r, p); p += name.Length;
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(p, 2), (ushort)mime.Length); p += 2;
            mime.CopyTo(r, p); p += mime.Length;
            BinaryPrimitives.WriteInt64BigEndian(r.AsSpan(p, 8), ContentLength);
            return r;
        }

        public static MessageHeader Read(Stream s, long maxContentLength)
        {
            if (s == null) throw new ArgumentNullException(nameof(s));
            byte[] head = new byte[9];
            ReadExactly(s, head, "заголовок");
            byte kind = head[0];
            if (kind != (byte)MessageKind.Text && kind != (byte)MessageKind.File)
                throw new MessageFormatException($"Неизвестный тип сообщения: {kind}.");

            long ms = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(1, 8));
            DateTimeOffset sentAt;
            try { sentAt = DateTimeOffset.FromUnixTimeMilliseconds(ms); }
            catch (ArgumentOutOfRangeException) { throw new MessageFormatException("Некорректное время отправки."); }

            string name = ReadString(s, MessageLimits.MaxFileNameBytes, "имя файла");
            string mime = ReadString(s, MessageLimits.MaxMimeBytes, "тип MIME");

            byte[] lenBytes = new byte[8];
            ReadExactly(s, lenBytes, "длина содержимого");
            long len = BinaryPrimitives.ReadInt64BigEndian(lenBytes);
            if (len < 0 || len > maxContentLength)
                throw new MessageFormatException("Недопустимая длина содержимого.");
            if (kind == (byte)MessageKind.Text && name.Length != 0)
                throw new MessageFormatException("У текстового сообщения указано имя файла.");

            return new MessageHeader((MessageKind)kind, sentAt, name, mime, len);
        }

        private static string ReadString(Stream s, int maxBytes, string what)
        {
            byte[] lenBytes = new byte[2];
            ReadExactly(s, lenBytes, what);
            int n = BinaryPrimitives.ReadUInt16BigEndian(lenBytes);
            if (n > maxBytes) throw new MessageFormatException($"Слишком длинное поле: {what}.");
            byte[] data = new byte[n];
            ReadExactly(s, data, what);
            try { return StrictUtf8.GetString(data); }
            catch (ArgumentException) { throw new MessageFormatException($"Некорректный UTF-8 в поле: {what}."); }
        }

        internal static void ReadExactly(Stream s, byte[] buf, string what)
        {
            int got = 0;
            while (got < buf.Length)
            {
                int r = s.Read(buf, got, buf.Length - got);
                if (r <= 0) throw new MessageFormatException($"Данные усечены (поле: {what}).");
                got += r;
            }
        }
    }
}
