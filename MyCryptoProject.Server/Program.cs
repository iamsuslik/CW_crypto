using MyCryptoProject.Server.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddFragmentBroker(builder.Configuration);
// сюда позже добавятся: контроллеры/gRPC, база данных, сервисы авторизации и контактов

var app = builder.Build();

app.MapGet("/health", () => "ok");   // чтобы было что проверить в браузере

app.Run();
