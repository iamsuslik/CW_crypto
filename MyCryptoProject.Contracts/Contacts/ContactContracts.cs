namespace MyCryptoProject.Contracts.Contacts
{
    public static class ContactStates
    {
        public const string Accepted = "accepted";

        public const string Pending = "pending";
    }

    public sealed record AddContactRequest(string Login);

    public sealed record ContactInfo(Guid UserId, string Login, DateTime AddedAtUtc, string Status = ContactStates.Accepted);

    public sealed record ContactRequestInfo(Guid UserId, string Login, DateTime CreatedAtUtc, bool Incoming);
}
