using Microsoft.EntityFrameworkCore;
using MyCryptoProject.Server.Data.Abstractions;

namespace MyCryptoProject.Server.Data.Ef
{
    public static class SqlitePersistenceExtensions
    {
        public static IServiceCollection AddSqlitePersistence(this IServiceCollection services, IConfiguration configuration)
        {
            string connectionString = configuration.GetConnectionString("Main") ?? "Data Source=server.db";

            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
            services.AddScoped<IUserStore, EfUserStore>();
            services.AddScoped<ISessionStore, EfSessionStore>();
            services.AddScoped<IContactStore, EfContactStore>();
            services.AddScoped<IChatStore, EfChatStore>();
            return services;
        }

        public static WebApplication EnsureDatabaseCreated(this WebApplication app)
        {
            using var scope = app.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
            return app;
        }
    }
}
