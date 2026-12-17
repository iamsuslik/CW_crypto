using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyCryptoProject.Server.Messaging;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

public static class ServerConfigChecks
{
    public static Task RunAsync(Action<string, bool> check)
    {
        Topology(check);
        Validation(check);
        Layers(check);
        Registration(check);
        return Task.CompletedTask;
    }

    // аргументы очередей и список узлов

    private static void Topology(Action<string, bool> check)
    {
        var classic = QueueTopology.BuildArguments(new BrokerOptions());
        check("Очередь classic: четыре предохранителя и ничего лишнего", classic.Count == 4
            && classic["x-overflow"] is "reject-publish" && classic.ContainsKey("x-message-ttl") && classic.ContainsKey("x-expires") && classic.ContainsKey("x-max-length-bytes"));
        check("Очередь classic: тип очереди не указывается (совместимо с уже созданными очередями)", !classic.ContainsKey("x-queue-type"));

        var q = QueueTopology.BuildArguments(new BrokerOptions { QueueType = "quorum", QuorumReplicas = 3, DeliveryLimit = 777 });
        check("Очередь quorum: тип, число копий и предел повторных выдач", q["x-queue-type"] is "quorum" && (int)q["x-quorum-initial-group-size"] == 3 && (int)q["x-delivery-limit"] == 777);
        check("Очередь quorum: предохранители classic сохранены", q["x-overflow"] is "reject-publish" && q.ContainsKey("x-message-ttl") && q.ContainsKey("x-expires") && q.ContainsKey("x-max-length-bytes"));
        var q0 = QueueTopology.BuildArguments(new BrokerOptions { QueueType = "QUORUM" });
        check("Очередь quorum: регистр не важен, число копий 0 = решает брокер", q0["x-queue-type"] is "quorum" && !q0.ContainsKey("x-quorum-initial-group-size"));
        check("Очередь quorum: предел выдач задан всегда (иначе RabbitMQ 4 отбросит фрагмент после 20 повторов)", q0.ContainsKey("x-delivery-limit") && (int)q0["x-delivery-limit"] == new BrokerOptions().DeliveryLimit);

        var o = new BrokerOptions();
        var a1 = QueueTopology.BuildArguments(o); a1["x-message-ttl"] = -1;
        check("Аргументы: каждый вызов возвращает новый словарь", (int)QueueTopology.BuildArguments(o)["x-message-ttl"] == o.MessageTtlMs);

        var one = QueueTopology.ResolveEndpoints(new BrokerOptions { HostName = "h", Port = 1234 });
        check("Узлы: список пуст, значит один узел HostName:Port", one.Count == 1 && one[0] == ("h", 1234));
        var three = QueueTopology.ResolveEndpoints(new BrokerOptions { Endpoints = new[] { "a:5672", " b:5673 ", "c" }, Port = 9999 });
        check("Узлы: список разобран, пробелы убраны, без порта берётся Port", three.Count == 3 && three[0] == ("a", 5672) && three[1] == ("b", 5673) && three[2] == ("c", 9999));
        bool bad = false;
        try { QueueTopology.ResolveEndpoints(new BrokerOptions { Endpoints = new[] { "x:abc" } }); } catch (InvalidOperationException) { bad = true; }
        check("Узлы: неверный порт даёт понятную ошибку", bad);
        foreach (string s in new[] { "", "  ", ":5672", "h:0", "h:70000", "h:-1", "h:5 672", "h:" })
            check($"Адрес узла «{s}» отвергается", !QueueTopology.TryParseEndpoint(s, 5672, out _, out _, out string err) && err != null);
        check("Адрес узла «rabbit1:5672» принимается", QueueTopology.TryParseEndpoint("rabbit1:5672", 1, out string h, out int p, out _) && h == "rabbit1" && p == 5672);
    }

    // проверка значений при старте

    private static void Validation(Action<string, bool> check)
    {
        string e;
        check("Настройки по умолчанию корректны", new BrokerOptions().IsValid(out e));
        check("QueueType: quorum допустим", new BrokerOptions { QueueType = "quorum" }.IsValid(out e));
        check("QueueType: неизвестное значение отвергается", !new BrokerOptions { QueueType = "stream" }.IsValid(out e) && e.Contains("QueueType"));
        check("QuorumReplicas: отрицательное отвергается", !new BrokerOptions { QuorumReplicas = -1 }.IsValid(out e) && e.Contains("QuorumReplicas"));
        check("QuorumReplicas: больше 7 отвергается", !new BrokerOptions { QuorumReplicas = 8 }.IsValid(out e));
        check("DeliveryLimit: меньше 1 отвергается", !new BrokerOptions { DeliveryLimit = 0 }.IsValid(out e) && e.Contains("DeliveryLimit"));
        check("Endpoints: неверный адрес отвергается при старте", !new BrokerOptions { Endpoints = new[] { "a:5672", "b:zzz" } }.IsValid(out e) && e.Contains("b:zzz"));
        check("Endpoints: верные адреса принимаются", new BrokerOptions { Endpoints = new[] { "a:5672", "b" } }.IsValid(out e));
    }

    // слои конфигурации

    private static string ServerDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            string c = Path.Combine(d.FullName, "MyCryptoProject.Server");
            if (File.Exists(Path.Combine(c, "appsettings.json"))) return c;
        }
        return null;
    }

    private static IConfigurationRoot Build(string dir, string environment, params string[] commandLine)
    {
        var b = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(dir, "appsettings.json"), optional: false)
            .AddJsonFile(Path.Combine(dir, $"appsettings.{environment}.json"), optional: true);
        if (commandLine.Length > 0) b.AddCommandLine(commandLine);
        return b.Build();
    }

    private static void Layers(Action<string, bool> check)
    {
        string dir = ServerDir();
        check("Конфигурация: папка сервера с appsettings.json найдена", dir != null);
        if (dir == null) return;

        foreach (string env in new[] { "Development", "Production", "Cluster", "InMemory" })
        {
            string f = Path.Combine(dir, $"appsettings.{env}.json");
            check($"Файл appsettings.{env}.json существует", File.Exists(f));
            var cfg = Build(dir, env);
            var broker = cfg.GetSection("Broker").Get<BrokerOptions>() ?? new BrokerOptions();
            var auth = cfg.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions();
            var chats = cfg.GetSection("Chats").Get<ChatOptions>() ?? new ChatOptions();
            check($"Среда {env}: итоговые Broker, Auth и Chats проходят проверку при старте", broker.IsValid(out _) && auth.IsValid(out _) && chats.IsValid(out _));
            check($"Среда {env}: из основного файла сохранились остальные ключи", cfg["ConnectionStrings:Main"] != null && cfg["Auth:MinLoginLength"] != null);
        }

        var cluster = Build(dir, "Cluster").GetSection("Broker").Get<BrokerOptions>();
        check("Cluster: очереди quorum, три копии, узлы кластера", cluster.QueueType == "quorum" && cluster.QuorumReplicas == 3 && cluster.Endpoints.Length == 3);
        check("Cluster: порты трёх узлов 5672, 5673, 5674", string.Join(",", QueueTopology.ResolveEndpoints(cluster).Select(x => x.Port)) == "5672,5673,5674");
        check("Cluster: брокер RabbitMq", cluster.Provider == "RabbitMq");

        var inMem = Build(dir, "InMemory");
        check("InMemory: и хранилище, и брокер в памяти (Docker не нужен)", inMem["Persistence:Provider"] == "InMemory" && inMem["Broker:Provider"] == "InMemory");

        var dev = Build(dir, "Development");
        var prod = Build(dir, "Production");
        check("Production и Development различаются настройками журнала", dev["Logging:LogLevel:Default"] != prod["Logging:LogLevel:Default"]);
        check("Production: стойкость пароля не ниже, чем в Development", int.Parse(prod["Auth:PasswordIterations"]) >= int.Parse(dev["Auth:PasswordIterations"]));
        check("Production: пароль хэшируется не менее 600000 итераций", int.Parse(prod["Auth:PasswordIterations"]) >= 600000);

        var none = Build(dir, "Staging");
        check("Среда без своего файла: действует основной файл (необязательный слой пропускается)", none["ConnectionStrings:Main"] != null && none["Persistence:Provider"] == null);

        var over = Build(dir, "Cluster", "--Broker:QueueType=classic", "--Broker:Endpoints:0=zzz:1");
        check("Аргумент командной строки сильнее файла среды", over["Broker:QueueType"] == "classic" && over["Broker:Endpoints:0"] == "zzz:1");
    }

    // выбор реализации в контейнере зависимостей

    private static Type BrokerImpl(string provider)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(provider == null ? new Dictionary<string, string>() : new() { ["Broker:Provider"] = provider }).Build();
        var services = new ServiceCollection();
        services.AddFragmentBroker(cfg);
        var all = services.Where(d => d.ServiceType == typeof(IFragmentBroker)).ToList();
        if (all.Count != 1 || all[0].Lifetime != ServiceLifetime.Singleton) return null;
        return all[0].ImplementationType;
    }

    private static void Registration(Action<string, bool> check)
    {
        check("DI: Provider=InMemory даёт брокер в памяти, один экземпляр на приложение", BrokerImpl("InMemory") == typeof(InMemoryFragmentBroker));
        check("DI: Provider=inmemory (другой регистр) тоже", BrokerImpl("inmemory") == typeof(InMemoryFragmentBroker));
        check("DI: Provider=RabbitMq даёт RabbitMqBroker", BrokerImpl("RabbitMq") == typeof(RabbitMqBroker));
        check("DI: Provider не задан, значит RabbitMq (безопасное значение по умолчанию)", BrokerImpl(null) == typeof(RabbitMqBroker));


        var cfg = new ConfigurationBuilder().Build();
        var s = new ServiceCollection();
        s.AddSingleton<IFragmentBroker, InMemoryFragmentBroker>();
        s.AddFragmentBroker(cfg);
        check("DI: заранее зарегистрированный брокер не заменяется", s.Count(d => d.ServiceType == typeof(IFragmentBroker)) == 1 && s.First(d => d.ServiceType == typeof(IFragmentBroker)).ImplementationType == typeof(InMemoryFragmentBroker));
    }
}
