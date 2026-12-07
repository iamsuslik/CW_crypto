namespace MyCryptoProject.Server.Data.Entities
{
    public sealed class User
    {
        public Guid Id { get; set; }

        public string Login { get; set; }

        public string LoginKey { get; set; }
        public string PasswordHash { get; set; }

        public DateTime CreatedAtUtc { get; set; }
    }
}
