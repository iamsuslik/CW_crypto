namespace MyCryptoProject.Server.Data.Entities
{
    public enum ChatState
    {
        Pending = 0,
        Active = 1,
        Closed = 2
    }

    public sealed class Chat
    {
        public Guid Id { get; set; }

        public Guid InitiatorId { get; set; }
        public Guid PeerId { get; set; }

        public string Algorithm { get; set; }
        public string Mode { get; set; }
        public string Padding { get; set; }

        public string GroupId { get; set; }

        public byte[] InitiatorPublicKey { get; set; }

        public byte[] PeerPublicKey { get; set; }

        public ChatState State { get; set; }

        public bool InitiatorConnected { get; set; }
        public bool PeerConnected { get; set; }

        public DateTime CreatedAtUtc { get; set; }
        public DateTime? ClosedAtUtc { get; set; }

        public Chat Clone()
        {
            var c = (Chat)MemberwiseClone();
            c.InitiatorPublicKey = (byte[])InitiatorPublicKey?.Clone();
            c.PeerPublicKey = (byte[])PeerPublicKey?.Clone();
            return c;
        }
    }
}
