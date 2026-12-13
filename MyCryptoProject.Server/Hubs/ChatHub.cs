using Microsoft.AspNetCore.SignalR;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Server.Messaging;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Hubs
{
    public sealed class ChatHub : Hub
    {
        private const string UserKey = "user";
        private readonly FragmentDeliveryService _delivery;

        public ChatHub(FragmentDeliveryService delivery) => _delivery = delivery;

        public override async Task OnConnectedAsync()
        {
            AuthenticatedUser user = Context.GetHttpContext()?.GetUser();
            if (user == null)
            {
                Context.Abort();
                return;
            }

            Context.Items[UserKey] = user;
            await _delivery.AttachAsync(user.UserId, user.SessionId, Context.ConnectionId, Context.Abort, Context.ConnectionAborted);
            await base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception exception)
        {
            if (Context.Items.TryGetValue(UserKey, out object value) && value is AuthenticatedUser user)
                _delivery.Detach(user.UserId, Context.ConnectionId);
            return base.OnDisconnectedAsync(exception);
        }

        public Task AckFragment(Guid deliveryId)
        {
            _delivery.Acknowledge(Context.ConnectionId, deliveryId);
            return Task.CompletedTask;
        }
    }
}
