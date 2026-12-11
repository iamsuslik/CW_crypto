using System;

namespace MyCryptoProject.Core.Messaging
{
    public sealed class Fragment
    {
        public Guid MessageId { get; }
        public int Index { get; }
        public int Total { get; }
        public CipherParams Params { get; }
        public byte[] Payload { get; }

        public Fragment(Guid messageId, int index, int total, CipherParams cipherParams, byte[] payload)
        {
            MessageId = messageId;
            Index = index;
            Total = total;
            Params = cipherParams ?? throw new ArgumentNullException(nameof(cipherParams));
            Payload = payload ?? throw new ArgumentNullException(nameof(payload));
        }
    }
}
