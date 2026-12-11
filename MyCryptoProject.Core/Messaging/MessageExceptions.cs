using System;
using System.IO;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class MessageFormatException : FormatException
    {
        public MessageFormatException(string message) : base(message) { }
    }

    public sealed class MessageTooLargeException : InvalidOperationException
    {
        public MessageTooLargeException(string message) : base(message) { }
    }
}
