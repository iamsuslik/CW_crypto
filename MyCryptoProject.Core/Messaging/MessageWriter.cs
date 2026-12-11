using System;
using System.IO;
using System.Text;

namespace MyCryptoProject.Core.Messaging
{
    public static class MessageWriter
    {
        public const string DefaultFileMime = "application/octet-stream";

        public static Stream OpenText(string text, DateTimeOffset sentAt)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            byte[] body = new UTF8Encoding(false, true).GetBytes(text);
            var header = new MessageHeader(MessageKind.Text, sentAt, "", "", body.Length);   // текст всегда UTF-8
            return ConcatStream.Of(new MemoryStream(header.ToBytes(), writable: false),
                                   new MemoryStream(body, writable: false));
        }

        public static Stream OpenFile(string path, string mimeType, DateTimeOffset sentAt)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            try
            {
                var header = new MessageHeader(MessageKind.File, sentAt, Path.GetFileName(path),
                    string.IsNullOrEmpty(mimeType) ? DefaultFileMime : mimeType, file.Length);
                return ConcatStream.Of(new MemoryStream(header.ToBytes(), writable: false), file);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        public static Stream OpenContent(MessageKind kind, string fileName, string mimeType,
            DateTimeOffset sentAt, Stream content)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            var header = new MessageHeader(kind, sentAt, fileName, mimeType, content.Length);
            return ConcatStream.Of(new MemoryStream(header.ToBytes(), writable: false), content);
        }
    }
}
