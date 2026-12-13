using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server.Endpoints
{
    public static class FragmentEndpoints
    {
        public static IEndpointRouteBuilder MapFragmentEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/chats").RequireAuth();

            group.MapPost("{id:guid}/fragments", async (Guid id, SendFragmentRequest request, HttpContext http,
                FragmentService fragments, CancellationToken ct) =>
            {
                if (request == null) return ApiResults.Error(OpStatus.InvalidInput, "Пустой запрос.");
                return ApiResults.From(await fragments.SendAsync(http.GetUser().UserId, id, request, ct), StatusCodes.Status202Accepted);
            });

            return app;
        }
    }
}
