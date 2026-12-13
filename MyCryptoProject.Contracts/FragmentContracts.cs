using System;

namespace MyCryptoProject.Contracts.Fragments
{
    public sealed record SendFragmentRequest(
        Guid MessageId, int Index, int Total, byte Version, byte[] Iv, byte[] Delta, byte[] Payload);

    public sealed record FragmentAccepted(Guid ChatId, Guid MessageId, int Index);

    public sealed record FragmentPush(
        Guid DeliveryId, Guid ChatId, Guid MessageId, Guid SenderId,
        int Index, int Total, byte Version, byte[] Iv, byte[] Delta, byte[] Payload);

    public static class FragmentHub
    {
        public const string Root = "/hubs";

        public const string Path = "/hubs/chat";

        public const string ReceiveFragment = "ReceiveFragment";

        public const string AckFragment = "AckFragment";
    }
}
