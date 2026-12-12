using Microsoft.EntityFrameworkCore;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Ef
{
    public sealed class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<User> Users => Set<User>();
        public DbSet<Session> Sessions => Set<Session>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Chat> Chats => Set<Chat>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<User>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Login).IsRequired().HasMaxLength(64);
                e.Property(x => x.LoginKey).IsRequired().HasMaxLength(64);
                e.Property(x => x.PasswordHash).IsRequired();

                e.HasIndex(x => x.LoginKey).IsUnique();
            });

            modelBuilder.Entity<Session>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.TokenHash).IsRequired();
                e.HasIndex(x => x.TokenHash).IsUnique(); // поиск по токену
                e.HasIndex(x => x.ExpiresAtUtc);
            });

            modelBuilder.Entity<Contact>(e =>
            {
                e.HasKey(x => new { x.OwnerId, x.ContactUserId });
            });

            modelBuilder.Entity<Chat>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Algorithm).IsRequired().HasMaxLength(32);
                e.Property(x => x.Mode).IsRequired().HasMaxLength(32);
                e.Property(x => x.Padding).IsRequired().HasMaxLength(32);
                e.Property(x => x.GroupId).IsRequired().HasMaxLength(32);
                e.HasIndex(x => x.InitiatorId);
                e.HasIndex(x => x.PeerId);
                e.HasIndex(x => new { x.State, x.CreatedAtUtc });
            });
        }
    }
}
