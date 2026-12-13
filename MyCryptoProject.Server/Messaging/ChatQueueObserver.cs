using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Messaging
{
    public sealed class ChatQueueObserver : IChatLifecycleObserver
    {
        private readonly IFragmentBroker _broker;

        public ChatQueueObserver(IFragmentBroker broker) => _broker = broker;

        public Task OnChatActivatedAsync(ChatInfo chat, CancellationToken ct)
        {
            _broker.EnsureChatQueues(chat.ChatId, new[] { chat.InitiatorId, chat.PeerId });
            return Task.CompletedTask;
        }

        public Task OnChatClosedAsync(ChatInfo chat, CancellationToken ct)
        {
            _broker.DeleteChatQueues(chat.ChatId, new[] { chat.InitiatorId, chat.PeerId });
            return Task.CompletedTask;
        }

        public Task OnParticipantConnectionChangedAsync(ChatInfo chat, Guid userId, bool connected, CancellationToken ct)
            => Task.CompletedTask;
    }
}
