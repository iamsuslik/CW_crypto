namespace MyCryptoProject.Server.Data.Entities
{
    public enum ContactStatus
    {
        Accepted = 0,

        Pending = 1
    }
    
    public sealed class Contact
    {
        public Guid OwnerId { get; set; }
        public Guid ContactUserId { get; set; }
        public ContactStatus Status { get; set; } = ContactStatus.Accepted;
        public DateTime CreatedAtUtc { get; set; }
    }
}
