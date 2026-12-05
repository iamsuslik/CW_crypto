using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyCryptoProject.Server.Messaging
{
    public interface IFragmentBroker
    {
        void EnsureChatQueues(Guid chatId, IEnumerable<Guid> participantIds);

        void DeleteChatQueues(Guid chatId, IEnumerable<Guid> participantIds);

        void Publish(FragmentEnvelope fragment, Guid recipientId);

        IDisposable Subscribe(Guid chatId, Guid recipientId,
            Func<FragmentEnvelope, CancellationToken, Task<bool>> deliver,
            CancellationToken ct);
    }
}
