using MyCryptoProject.Contracts;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Server.Messaging;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Endpoints
{
    public static class AuthEndpoints
    {
        public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/auth");

            group.MapPost("/register", async (RegisterRequest request, AuthService auth, CancellationToken ct) =>
            {
                if (request == null) return Error(AuthStatus.InvalidInput, "Пустой запрос.");
                var result = await auth.RegisterAsync(request.Login, request.Password, ct);
                return result.IsOk
                    ? Results.Json(result.Value, statusCode: StatusCodes.Status201Created)
                    : Error(result.Status, result.Message);
            });

            group.MapPost("/login", async (LoginRequest request, AuthService auth, CancellationToken ct) =>
            {
                if (request == null) return Error(AuthStatus.InvalidInput, "Пустой запрос.");
                var result = await auth.LoginAsync(request.Login, request.Password, ct);
                return result.IsOk
                    ? Results.Json(result.Value)
                    : Error(result.Status, result.Message);
            });

            group.MapPost("/logout", async (HttpContext http, AuthService auth, FragmentDeliveryService delivery, CancellationToken ct) =>
            {
                Guid sessionId = http.GetUser().SessionId;
                await auth.LogoutAsync(sessionId, ct);
                delivery.DetachSession(sessionId);
                return Results.NoContent();
            }).RequireAuth();

            // Проверка, что токен ещё действует. клиент вызывает при запуске
            group.MapGet("/me", (HttpContext http) =>
            {
                var user = http.GetUser();
                return Results.Json(new UserInfo(user.UserId, user.Login));
            }).RequireAuth();

            return app;
        }

        private static IResult Error(AuthStatus status, string message) => status switch
        {
            AuthStatus.InvalidInput => Results.Json(new ApiError("invalid_input", message), statusCode: StatusCodes.Status400BadRequest),
            AuthStatus.LoginTaken => Results.Json(new ApiError("login_taken", message), statusCode: StatusCodes.Status409Conflict),
            AuthStatus.InvalidCredentials => Results.Json(new ApiError("invalid_credentials", message), statusCode: StatusCodes.Status401Unauthorized),
            AuthStatus.Throttled => Results.Json(new ApiError("too_many_attempts", message), statusCode: StatusCodes.Status429TooManyRequests),
            _ => Results.Json(new ApiError("server_error", "Внутренняя ошибка сервера."), statusCode: StatusCodes.Status500InternalServerError)
        };
    }
}
