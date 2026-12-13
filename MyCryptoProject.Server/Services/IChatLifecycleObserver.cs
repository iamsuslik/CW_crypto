using MyCryptoProject.Contracts.Chats;

namespace MyCryptoProject.Server.Services
{
    public interface IChatLifecycleObserver
    {
        Task OnChatActivatedAsync(ChatInfo chat, CancellationToken ct);

        Task OnChatClosedAsync(ChatInfo chat, CancellationToken ct);

        Task OnParticipantConnectionChangedAsync(ChatInfo chat, Guid userId, bool connected, CancellationToken ct);
    }
}
