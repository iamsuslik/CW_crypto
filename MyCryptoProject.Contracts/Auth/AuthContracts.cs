namespace MyCryptoProject.Contracts.Auth
{
    public sealed record RegisterRequest(string Login, string Password);

    public sealed record LoginRequest(string Login, string Password);
    public sealed record UserInfo(Guid UserId, string Login);

    public sealed record AuthResponse(Guid UserId, string Login, string Token, DateTime ExpiresAtUtc);
}
