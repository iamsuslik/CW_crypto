using MyCryptoProject.Contracts.Contacts;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Endpoints
{
    public static class ContactEndpoints
    {
        public static IEndpointRouteBuilder MapContactEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/contacts").RequireAuth();

            group.MapGet("", async (HttpContext http, ContactService contacts, CancellationToken ct) =>
                Results.Json(await contacts.ListAsync(http.GetUser().UserId, ct)));

            group.MapPost("", async (AddContactRequest request, HttpContext http, ContactService contacts, CancellationToken ct) =>
            {
                if (request == null) return ApiResults.Error(OpStatus.InvalidInput, "Пустой запрос.");
                var result = await contacts.AddAsync(http.GetUser().UserId, request.Login, ct);
                return ApiResults.From(result, StatusCodes.Status201Created);
            });

            group.MapDelete("{userId:guid}", async (Guid userId, HttpContext http, ContactService contacts, CancellationToken ct) =>
            {
                var result = await contacts.RemoveAsync(http.GetUser().UserId, userId, ct);
                return result.IsOk ? Results.NoContent() : ApiResults.Error(result.Status, result.Message);
            });

            return app;
        }
    }
}
