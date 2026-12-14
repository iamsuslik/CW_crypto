namespace MyCryptoProject.ClientLogic.Storage
{
    public class LocalStoreException : Exception
    {
        public LocalStoreException(string message) : base(message) { }
        public LocalStoreException(string message, Exception inner) : base(message, inner) { }
    }

    public sealed class WrongLocalPasswordException : LocalStoreException
    {
        public WrongLocalPasswordException()
            : base("Пароль не подходит к локальным данным: ключи чатов прочитать нельзя.") { }
    }

    public sealed class SecretProtectionException : LocalStoreException
    {
        public SecretProtectionException(string message) : base(message) { }
        public SecretProtectionException(string message, Exception inner) : base(message, inner) { }
    }
}
