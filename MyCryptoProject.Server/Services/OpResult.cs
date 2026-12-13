namespace MyCryptoProject.Server.Services
{
    public enum OpStatus
    {
        Ok,
        InvalidInput,
        NotFound,
        Forbidden,
        Conflict,
        LimitReached,
        Unavailable
    }

    public sealed record OpResult<T>(OpStatus Status, T Value, string Message)
    {
        public bool IsOk => Status == OpStatus.Ok;
        public static OpResult<T> Success(T value) => new(OpStatus.Ok, value, null);
        public static OpResult<T> Fail(OpStatus status, string message) => new(status, default, message);
    }
}
