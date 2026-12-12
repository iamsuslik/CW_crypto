namespace MyCryptoProject.Server.Data.Entities
{
    public sealed class Contact
    {
        public Guid OwnerId { get; set; }
        public Guid ContactUserId { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}
