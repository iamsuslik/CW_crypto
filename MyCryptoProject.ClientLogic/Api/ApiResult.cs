namespace MyCryptoProject.ClientLogic.Api
{
    // Коды ошибок, которые возвращает клиент
    public static class ApiCodes
    {
        // Нет связи с сервером (отказ в соединении, обрыв, неверный адрес)
        public const string Network = "network";

        // Сервер не ответил за отведённое время
        public const string Timeout = "timeout";

        // Сервер ответил, но ответ не удалось разобрать (не тот формат)
        public const string BadResponse = "bad_response";

        // Сервер сообщил, что токен недействителен, либо вход ещё не выполнен 
        public const string Unauthorized = "unauthorized";
    }

    // Описание неудачи: что случилось и что сказать пользователю 
    public sealed class ApiFailure
    {
        public string Code { get; }

        public string Message { get; }

        public int HttpStatus { get; }

        public ApiFailure(string code, string message, int httpStatus)
        {
            Code = code;
            Message = message;
            HttpStatus = httpStatus;
        }

        public bool IsTransient => Code == ApiCodes.Network || Code == ApiCodes.Timeout || Code == "unavailable";

        public override string ToString() => $"{Code}: {Message}";
    }

    public class ApiResult
    {
        public ApiFailure Error { get; }
        public bool IsOk => Error == null;

        protected ApiResult(ApiFailure error) { Error = error; }

        public static ApiResult Success() => new ApiResult(null);
        public static ApiResult Failure(ApiFailure error) => new ApiResult(error ?? throw new ArgumentNullException(nameof(error)));
    }

    public sealed class ApiResult<T> : ApiResult
    {
        public T Value { get; }

        private ApiResult(T value, ApiFailure error) : base(error) { Value = value; }

        public static ApiResult<T> Success(T value) => new ApiResult<T>(value, null);
        public static new ApiResult<T> Failure(ApiFailure error) => new ApiResult<T>(default, error ?? throw new ArgumentNullException(nameof(error)));
    }
}
