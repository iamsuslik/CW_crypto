using MyCryptoProject.Contracts;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Endpoints
{
    /// <summary>Перевод итога операции сервиса (OpStatus) в HTTP-ответ единого формата ApiError.</summary>
    public static class ApiResults
    {
        public static IResult Error(OpStatus status, string message) => status switch
        {
            OpStatus.InvalidInput => Results.Json(new ApiError("invalid_input", message), statusCode: StatusCodes.Status400BadRequest),
            OpStatus.Forbidden => Results.Json(new ApiError("forbidden", message), statusCode: StatusCodes.Status403Forbidden),
            OpStatus.NotFound => Results.Json(new ApiError("not_found", message), statusCode: StatusCodes.Status404NotFound),
            OpStatus.Conflict => Results.Json(new ApiError("conflict", message), statusCode: StatusCodes.Status409Conflict),
            OpStatus.LimitReached => Results.Json(new ApiError("limit_reached", message), statusCode: StatusCodes.Status409Conflict),
            OpStatus.Unavailable => Results.Json(new ApiError("unavailable", message), statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Json(new ApiError("server_error", "Внутренняя ошибка сервера."), statusCode: StatusCodes.Status500InternalServerError)
        };

        public static IResult From<T>(OpResult<T> result, int successStatus = StatusCodes.Status200OK)
            => result.IsOk
                ? Results.Json(result.Value, statusCode: successStatus)
                : Error(result.Status, result.Message);
    }
}
