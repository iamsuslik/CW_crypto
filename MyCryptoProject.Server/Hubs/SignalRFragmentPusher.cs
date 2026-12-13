using Microsoft.AspNetCore.SignalR;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Server.Messaging;

namespace MyCryptoProject.Server.Hubs
{
    public sealed class SignalRFragmentPusher : IFragmentPusher
    {
        private readonly IHubContext<ChatHub> _hub;

        public SignalRFragmentPusher(IHubContext<ChatHub> hub) => _hub = hub;

        public Task PushAsync(string connectionId, FragmentPush push, CancellationToken ct)
            => _hub.Clients.Client(connectionId).SendAsync(FragmentHub.ReceiveFragment, push, ct);
    }
}
