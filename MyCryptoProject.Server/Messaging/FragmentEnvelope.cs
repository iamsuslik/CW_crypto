using System;

namespace MyCryptoProject.Server.Messaging
{
    public sealed record FragmentEnvelope(
        Guid ChatId,
        Guid MessageId, // одно сообщение (текст/файл) = много фрагментов с одним MessageId
        Guid SenderId,
        int Index, // номер фрагмента, с 0
        int Total, // сколько всего фрагментов в сообщении
        byte[] Payload); // фрагмент шифротекста
}
