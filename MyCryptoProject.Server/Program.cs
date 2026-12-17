using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.Ef;
using MyCryptoProject.Server.Data.InMemory;
using MyCryptoProject.Server.Messaging;

// Точка входа сервера: «корень композиции» (composition root). Здесь, и только здесь, выбираются реализации
// зависимостей по конфигурации; остальное (сервисы, маршруты) собирается в ServerHost.Build.
// Конфигурация читается слоями (последний побеждает):
//   appsettings.json -> appsettings.{ASPNETCORE_ENVIRONMENT}.json -> переменные окружения -> аргументы командной строки.
// Поэтому смена окружения (Development, Production, Cluster, InMemory) не требует перекомпиляции.
var app = ServerHost.Build(args, builder =>
{
    // Хранилище: Persistence:Provider = "Sqlite" (по умолчанию) или "InMemory".
    bool inMemory = string.Equals(builder.Configuration["Persistence:Provider"], "InMemory", StringComparison.OrdinalIgnoreCase);
    if (inMemory) builder.Services.AddInMemoryPersistence();
    else builder.Services.AddSqlitePersistence(builder.Configuration);

    // Брокер: Broker:Provider = "RabbitMq" (по умолчанию) или "InMemory".
    builder.Services.AddFragmentBroker(builder.Configuration);
});

// Файл базы создаётся только для SQLite: у хранилища в памяти его нет.
if (!string.Equals(app.Configuration["Persistence:Provider"], "InMemory", StringComparison.OrdinalIgnoreCase))
    app.EnsureDatabaseCreated();
app.Run();
