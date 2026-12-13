using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Endpoints;
using MyCryptoProject.Server.Hubs;
using MyCryptoProject.Server.Messaging;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

namespace MyCryptoProject.Server
{
    /// <summary>
    /// Сборка серверного приложения: регистрация сервисов в DI-контейнере (IoC), цепочка обработки запросов, маршруты.
    /// Вынесено из Program.cs, чтобы тесты могли запускать настоящий сервер с подменёнными хранилищами.
    ///
    /// configure: место, где вызывающий код подключает то, что зависит от окружения
    /// (Program.cs: SQLite и RabbitMQ; тесты: хранилища в памяти, брокер в памяти по умолчанию).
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

            services.AddOptions<FragmentOptions>()
                .Bind(builder.Configuration.GetSection("Fragments"))
                .Validate(o => o.IsValid(out _), "Некорректная секция Fragments в конфигурации.")
                .ValidateOnStart();

            services.AddOptions<BrokerOptions>()
                .Bind(builder.Configuration.GetSection("Broker"))
                .Validate(o => o.IsValid(out _), "Некорректная секция Broker в конфигурации.")
                .ValidateOnStart();

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<PasswordHasher>();
            services.TryAddSingleton<ILoginThrottle, LoginThrottle>();
            services.TryAddScoped<AuthService>();
            services.TryAddScoped<ContactService>();
            services.TryAddScoped<ChatService>();
            services.TryAddScoped<FragmentService>();

            // Брокер: Program.cs подключает настоящий (AddFragmentBroker). Если ничего не подключено, как в проверках,
            // берём брокер в памяти. Брокер, как и сервис доставки, один на весь сервер (Singleton)
            services.TryAddSingleton<IFragmentBroker, InMemoryFragmentBroker>();
            services.TryAddSingleton<IFragmentPusher, SignalRFragmentPusher>();
            services.TryAddSingleton<FragmentDeliveryService>();

            // Подписчики на события чатов. Сначала доставка, потом очереди: при закрытии чата сначала отключаем
            // получателя, затем удаляем очередь
            services.AddSingleton<IChatLifecycleObserver>(sp => sp.GetRequiredService<FragmentDeliveryService>());
            services.AddSingleton<IChatLifecycleObserver, ChatQueueObserver>();

            services.AddSignalR(o =>
            {
                // В хаб от клиента приходит только подтверждение приёма (Guid, около сотни байт), а фрагменты идут по HTTP
                o.MaximumReceiveMessageSize = 4 * 1024;
            });

            if (!services.Any(d => d.ServiceType == typeof(IUserStore)) ||
                !services.Any(d => d.ServiceType == typeof(ISessionStore)) ||
                !services.Any(d => d.ServiceType == typeof(IContactStore)) ||
                !services.Any(d => d.ServiceType == typeof(IChatStore)))
                throw new InvalidOperationException(
                    "Не зарегистрированы хранилища IUserStore/ISessionStore/IContactStore/IChatStore. Подключите AddSqlitePersistence() или AddInMemoryPersistence().");

            // Предел размера любого запроса: фрагмент 256 КиБ в base64 занимает около 350 КБ, а стандартный предел Kestrel 30 МБ
            var fragmentSettings = builder.Configuration.GetSection("Fragments").Get<FragmentOptions>() ?? new FragmentOptions();
            long bodyLimit = Math.Max(fragmentSettings.MaxRequestBodyBytes, 64 * 1024);
            builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = bodyLimit);

            var app = builder.Build();

            app.UseMiddleware<TokenAuthenticationMiddleware>();

            // Хаб не относится к маршрутам минимального API, поэтому RequireAuth на него не действует:
            // закрываем его отдельно, ДО установки соединения (401)
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments(FragmentHub.Root) && context.GetUser() == null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new ApiError("unauthorized", "Требуется вход в систему."));
                    return;
                }
                await next();
            });

            app.MapGet("/health", () => Results.Json(new { status = "ok" }));
            app.MapAuthEndpoints();
            app.MapContactEndpoints();
            app.MapChatEndpoints();
            app.MapFragmentEndpoints();

            var fragmentOptions = app.Services.GetRequiredService<IOptions<FragmentOptions>>().Value;
            app.MapHub<ChatHub>(FragmentHub.Path, o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.TransportMaxBufferSize = fragmentOptions.HubSendBufferBytes;
            });

            return app;
        }
    }
}
