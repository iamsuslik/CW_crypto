namespace MyCryptoProject.Contracts.Chats
{
    public static class ChatStates
    {
        public const string Pending = "pending";

        public const string Active = "active";

        public const string Closed = "closed";
    }

    public static class ChatConstants
    {
        public const string DhGroupModp2048 = "modp2048";
    }

    public sealed record CreateChatRequest(
        string PeerLogin, string Algorithm, string Mode, string Padding, string GroupId, byte[] PublicKey);

    public sealed record AcceptChatRequest(byte[] PublicKey);

    public sealed record ChatInfo(
        Guid ChatId,
        Guid InitiatorId, string InitiatorLogin,
        Guid PeerId, string PeerLogin,
        string Algorithm, string Mode, string Padding, string GroupId,
        string State,
        byte[] InitiatorPublicKey, byte[] PeerPublicKey,
        bool InitiatorConnected, bool PeerConnected,
        DateTime CreatedAtUtc, DateTime? ClosedAtUtc);
}
