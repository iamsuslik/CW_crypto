using System;

namespace MyCryptoProject.Server.Messaging
{
    /// <summary>
    /// Один фрагмент шифротекста. Сервер не знает ключ и не может его прочитать.
    /// Служебные поля передаются в заголовках AMQP-сообщения, тело сообщения = Payload.
    /// Payload - чистый шифртекст. Открытые параметры шифрования
    /// (версия формата, IV, Δ) лежат в метаданных рядом с MessageId, Index и Total и повторяются
    /// в каждом фрагменте. Они не секретны, но без них шифртекст не расшифровать.
    /// Имя файла, тип, размер и время лежат ВНУТРИ зашифрованных данных, иначе сервер их увидит
    /// </summary>
    public sealed record FragmentEnvelope(
        Guid ChatId,
        Guid MessageId,   // одно сообщение (текст/файл) = много фрагментов с одним MessageId
        Guid SenderId,
        int Index,        // номер фрагмента, с 0
        int Total,        // сколько всего фрагментов в сообщении
        byte Version,     // версия формата (CipherParams.Version)
        byte[] Iv,        // вектор инициализации; пустой для ECB
        byte[] Delta,     // для RandomDelta, иначе пустой
        byte[] Payload);  // фрагмент шифротекста
}
