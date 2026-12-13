using MyCryptoProject.Contracts.Fragments;

namespace MyCryptoProject.Server.Messaging
{
    public interface IFragmentPusher
    {
        Task PushAsync(string connectionId, FragmentPush push, CancellationToken ct);
    }
}
