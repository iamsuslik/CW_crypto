namespace MyCryptoProject.Contracts.Contacts
{
    public sealed record AddContactRequest(string Login);

    public sealed record ContactInfo(Guid UserId, string Login, DateTime AddedAtUtc);
}
