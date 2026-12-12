using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Endpoints
{
    public static class ChatEndpoints
    {
        public static IEndpointRouteBuilder MapChatEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/chats").RequireAuth();

            group.MapGet("", async (HttpContext http, ChatService chats, CancellationToken ct) =>
                Results.Json(await chats.ListAsync(http.GetUser().UserId, ct)));

            group.MapPost("", async (CreateChatRequest request, HttpContext http, ChatService chats, CancellationToken ct) =>
            {
                if (request == null) return ApiResults.Error(OpStatus.InvalidInput, "Пустой запрос.");
                return ApiResults.From(await chats.CreateAsync(http.GetUser().UserId, request, ct), StatusCodes.Status201Created);
            });

            group.MapGet("{id:guid}", async (Guid id, HttpContext http, ChatService chats, CancellationToken ct) =>
                ApiResults.From(await chats.GetAsync(http.GetUser().UserId, id, ct)));

            group.MapPost("{id:guid}/accept", async (Guid id, AcceptChatRequest request, HttpContext http, ChatService chats, CancellationToken ct) =>
            {
                if (request == null) return ApiResults.Error(OpStatus.InvalidInput, "Пустой запрос.");
                return ApiResults.From(await chats.AcceptAsync(http.GetUser().UserId, id, request.PublicKey, ct));
            });

            group.MapPost("{id:guid}/reject", async (Guid id, HttpContext http, ChatService chats, CancellationToken ct) =>
                ApiResults.From(await chats.RejectAsync(http.GetUser().UserId, id, ct)));

            group.MapPost("{id:guid}/close", async (Guid id, HttpContext http, ChatService chats, CancellationToken ct) =>
                ApiResults.From(await chats.CloseAsync(http.GetUser().UserId, id, ct)));

            group.MapPost("{id:guid}/connect", async (Guid id, HttpContext http, ChatService chats, CancellationToken ct) =>
                ApiResults.From(await chats.ConnectAsync(http.GetUser().UserId, id, ct)));

            group.MapPost("{id:guid}/disconnect", async (Guid id, HttpContext http, ChatService chats, CancellationToken ct) =>
                ApiResults.From(await chats.DisconnectAsync(http.GetUser().UserId, id, ct)));

            return app;
        }
    }
}
