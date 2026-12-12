using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Endpoints;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server
{
    /// <summary>
    /// Сборка серверного приложения: регистрация сервисов в DI-контейнере (IoC), цепочка обработки запросов, маршруты.
    /// Вынесено из Program.cs, чтобы тесты могли запускать настоящий сервер с подменёнными хранилищами.
    ///
    /// configure: место, где вызывающий код подключает то, что зависит от окружения
    /// (Program.cs: SQLite и RabbitMQ; тесты: хранилища в памяти).
    /// </summary>
    public static class ServerHost
    {
        public static WebApplication Build(string[] args, Action<WebApplicationBuilder> configure = null)
        {
            var builder = WebApplication.CreateBuilder(args);

            // сначала то, что подключает вызывающий код: оно имеет приоритет над значениями по умолчанию (TryAdd ниже)
            configure?.Invoke(builder);

            var services = builder.Services;

            services.AddOptions<AuthOptions>()
                .Bind(builder.Configuration.GetSection("Auth"))
                .Validate(o => o.IsValid(out _), "Некорректная секция Auth в конфигурации.")
                .ValidateOnStart();

            services.AddOptions<ChatOptions>()
                .Bind(builder.Configuration.GetSection("Chats"))
                .Validate(o => o.IsValid(out _), "Некорректная секция Chats в конфигурации.")
                .ValidateOnStart();

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<PasswordHasher>();
            services.TryAddSingleton<ILoginThrottle, LoginThrottle>();
            services.TryAddScoped<AuthService>();
            services.TryAddScoped<ContactService>();
            services.TryAddScoped<ChatService>();

            if (!services.Any(d => d.ServiceType == typeof(IUserStore)) ||
                !services.Any(d => d.ServiceType == typeof(ISessionStore)) ||
                !services.Any(d => d.ServiceType == typeof(IContactStore)) ||
                !services.Any(d => d.ServiceType == typeof(IChatStore)))
                throw new InvalidOperationException(
                    "Не зарегистрированы хранилища IUserStore/ISessionStore/IContactStore/IChatStore. Подключите AddSqlitePersistence() или AddInMemoryPersistence().");

            var app = builder.Build();

            app.UseMiddleware<TokenAuthenticationMiddleware>();

            app.MapGet("/health", () => Results.Json(new { status = "ok" }));
            app.MapAuthEndpoints();
            app.MapContactEndpoints();
            app.MapChatEndpoints();

            return app;
        }
    }
}
