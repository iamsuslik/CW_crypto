using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.Ef;
using MyCryptoProject.Server.Messaging;

var app = ServerHost.Build(args, builder =>
{
    builder.Services.AddSqlitePersistence(builder.Configuration);
    builder.Services.AddFragmentBroker(builder.Configuration);
});

app.EnsureDatabaseCreated();
app.Run();
