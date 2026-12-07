using Microsoft.EntityFrameworkCore;
using MyCryptoProject.Server.Data.Entities;

namespace MyCryptoProject.Server.Data.Ef
{
    public sealed class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<User> Users => Set<User>();
        public DbSet<Session> Sessions => Set<Session>();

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
                e.HasIndex(x => x.ExpiresAtUtc); // очистка просроченных
            });
        }
    }
}
