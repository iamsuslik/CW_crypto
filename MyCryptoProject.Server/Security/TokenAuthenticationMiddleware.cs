using MyCryptoProject.Contracts;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Security
{
    public sealed class TokenAuthenticationMiddleware
    {
        private readonly RequestDelegate _next;

        public TokenAuthenticationMiddleware(RequestDelegate next) => _next = next;

        public async Task InvokeAsync(HttpContext context, AuthService auth)
        {
            string header = context.Request.Headers.Authorization.ToString();
            const string prefix = "Bearer ";
            if (header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string token = header.Substring(prefix.Length).Trim();
                AuthenticatedUser user = await auth.AuthenticateAsync(token, context.RequestAborted);
                if (user != null) context.SetUser(user);
            }
            await _next(context);
        }
    }

    public static class HttpContextAuthExtensions
    {
        private const string Key = "auth.user";

        public static void SetUser(this HttpContext context, AuthenticatedUser user) => context.Items[Key] = user;

        public static AuthenticatedUser GetUser(this HttpContext context)
            => context.Items.TryGetValue(Key, out var v) ? v as AuthenticatedUser : null;

        public static TBuilder RequireAuth<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
            => builder.AddEndpointFilter((ctx, next) =>
                ctx.HttpContext.GetUser() == null
                    ? ValueTask.FromResult<object>(Results.Json(
                        new ApiError("unauthorized", "Требуется вход в систему."), statusCode: StatusCodes.Status401Unauthorized))
                    : next(ctx));
    }
}
