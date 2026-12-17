using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Chats;
using MyCryptoProject.ClientLogic.Presentation;
using MyCryptoProject.ClientLogic.Realtime;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.InMemory;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

public static class ClientAppChecks
{

    private sealed class Probe : ObservableObject
    {
        private string _name; private int _count;
        public readonly List<string> Raised = new();
        public Probe() { PropertyChanged += (_, e) => Raised.Add(e.PropertyName); }
        public string Name { get => _name; set => SetProperty(ref _name, value); }
        public int Count { get => _count; set => SetProperty(ref _count, value); }
    }

    internal sealed class QueueDispatcher : IUiDispatcher
    {
        public readonly Queue<Action> Queue = new();
        public void Post(Action action) { lock (Queue) Queue.Enqueue(action); }
        public int Pending { get { lock (Queue) return Queue.Count; } }
        public void Flush() { while (true) { Action a; lock (Queue) { if (Queue.Count == 0) return; a = Queue.Dequeue(); } a(); } }
    }

    private sealed class RecordingContext : SynchronizationContext
    {
        public int Posts;
        public override void Post(SendOrPostCallback d, object state) { Interlocked.Increment(ref Posts); d(state); }
    }


    private sealed class CountingDispatcher : IUiDispatcher
    {
        public int Posts;
        public void Post(Action action) { Interlocked.Increment(ref Posts); action(); }
    }

    internal sealed class Env : IAsyncDisposable
    {
        public WebApplication App;
        public Uri Uri;
        public string Root = Path.Combine(Path.GetTempPath(), "mcp-app-" + Guid.NewGuid().ToString("N"));
        public readonly ConcurrentDictionary<string, InMemoryLocalStore> Stores = new();
        private readonly List<ClientApp> _apps = new();

        public static async Task<Env> StartAsync()
        {
            var e = new Env();
            e.App = ServerHost.Build(Array.Empty<string>(), b =>
            {
                b.WebHost.UseUrls("http://127.0.0.1:0");
                b.Logging.ClearProviders();
                b.Configuration["Auth:PasswordIterations"] = "1000";
                b.Configuration["Broker:Provider"] = "InMemory";
                b.Services.AddInMemoryPersistence();
            });
            await e.App.StartAsync();
            e.Uri = new Uri(e.App.Urls.First());
            return e;
        }

        public ClientApp NewApp(IUiDispatcher ui = null, Action<ClientAppOptions> tune = null)
        {
            var opt = new ClientAppOptions
            {
                ServerAddress = Uri,
                DataRoot = Root,
                KdfIterations = 1000,
                HttpHandlerFactory = () => new HttpClientHandler { UseProxy = false },
                StoreFactory = p => Stores.GetOrAdd(p.UserDir, _ => new InMemoryLocalStore()),
                Chats = new ChatServiceOptions { PollInterval = TimeSpan.FromMilliseconds(200) },
                Realtime = new RealtimeOptions { RetryDelays = new[] { TimeSpan.FromMilliseconds(100) } },
                PurgeInterval = TimeSpan.FromMilliseconds(200)
            };
            tune?.Invoke(opt);
            var app = new ClientApp(opt, ui ?? new ImmediateDispatcher());
            _apps.Add(app);
            return app;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var a in _apps) { try { await a.DisposeAsync(); } catch { } }
            try { await App.StopAsync(); await App.DisposeAsync(); } catch { }
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        }
    }

    internal static async Task<bool> Until(Func<bool> cond, int ms = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end) { if (cond()) return true; await Task.Delay(20); }
        return cond();
    }

    private static int _n;
    internal static string NewLogin() => "app_" + Interlocked.Increment(ref _n);

    public static async Task RunAsync(Action<string, bool> check)
    {
        ObservableChecks(check);
        DispatcherChecks(check);
        CommandChecks(check);
        await AsyncCommandChecks(check);
        await SignInChecks(check);
        await SignOutChecks(check);
        await LocalFailureChecks(check);
    }

    // ObservableObject

    private static void ObservableChecks(Action<string, bool> check)
    {
        var p = new Probe();
        p.Name = "a";
        check("ObservableObject: новое значение поднимает уведомление с именем свойства", p.Raised.SequenceEqual(new[] { "Name" }));
        p.Name = "a";
        check("ObservableObject: то же значение уведомления не даёт", p.Raised.Count == 1);
        p.Count = 5; p.Name = "b";
        check("ObservableObject: каждое изменение даёт своё уведомление", p.Raised.SequenceEqual(new[] { "Name", "Count", "Name" }));
        check("ObservableObject: значение действительно записано", p.Name == "b" && p.Count == 5);
        p.Name = null;
        check("ObservableObject: null тоже значение", p.Name == null && p.Raised.Count == 4);
    }

    // Диспетчеры

    private static void DispatcherChecks(Action<string, bool> check)
    {
        int x = 0;
        new ImmediateDispatcher().Post(() => x = 7);
        check("ImmediateDispatcher выполняет действие сразу", x == 7);
        bool threw = false;
        try { new ImmediateDispatcher().Post(null); } catch (ArgumentNullException) { threw = true; }
        check("ImmediateDispatcher: пустое действие отвергается", threw);

        var ctx = new RecordingContext();
        var d = new SynchronizationContextDispatcher(ctx);
        d.Post(() => x = 9);
        check("SynchronizationContextDispatcher отправляет действие в захваченный контекст", ctx.Posts == 1 && x == 9);

        bool noContext = Task.Run(() =>
        {
            try { new SynchronizationContextDispatcher(); return false; }
            catch (InvalidOperationException) { return true; }
        }).GetAwaiter().GetResult();
        check("SynchronizationContextDispatcher без контекста сообщает понятную ошибку", noContext);

        var q = new QueueDispatcher();
        Task t = q.InvokeAsync(() => x = 11);
        check("InvokeAsync: до выполнения очереди действие не сделано", x == 9 && !t.IsCompleted);
        q.Flush();
        check("InvokeAsync: после выполнения очереди задача завершена", t.IsCompletedSuccessfully && x == 11);
        Task bad = q.InvokeAsync(() => throw new InvalidOperationException("e"));
        q.Flush();
        check("InvokeAsync: исключение действия попадает в задачу", bad.IsFaulted && bad.Exception.InnerException is InvalidOperationException);
    }

    // RelayCommand

    private static void CommandChecks(Action<string, bool> check)
    {
        bool can = false; int runs = 0; object seen = null;
        var cmd = new RelayCommand(o => { runs++; seen = o; }, _ => can);
        check("RelayCommand: пока нельзя, CanExecute = false", !cmd.CanExecute(null));
        cmd.Execute(null);
        check("RelayCommand: пока нельзя, действие не выполняется", runs == 0);
        can = true;
        check("RelayCommand: когда можно, CanExecute = true", cmd.CanExecute(null));
        cmd.Execute("param");
        check("RelayCommand: действие выполнено, параметр передан", runs == 1 && (string)seen == "param");

        int raised = 0;
        cmd.CanExecuteChanged += (_, _) => raised++;
        cmd.RaiseCanExecuteChanged();
        check("RelayCommand: RaiseCanExecuteChanged поднимает событие", raised == 1);

        var q = new QueueDispatcher();
        var viaUi = new RelayCommand(() => { }, null, q);
        int raised2 = 0;
        viaUi.CanExecuteChanged += (_, _) => raised2++;
        viaUi.RaiseCanExecuteChanged();
        check("RelayCommand: событие откладывается в поток интерфейса", raised2 == 0 && q.Pending == 1);
        q.Flush();
        check("RelayCommand: после выполнения очереди событие поднято", raised2 == 1);

        var broken = new RelayCommand(() => { }, () => throw new InvalidOperationException());
        check("RelayCommand: ошибка в проверке означает «нельзя», а не падение", !broken.CanExecute(null));
        broken.Execute(null);
        check("RelayCommand: после такой ошибки Execute молчит", true);

        var noHandlers = new RelayCommand(() => { });
        noHandlers.RaiseCanExecuteChanged();
        check("RelayCommand: без подписчиков RaiseCanExecuteChanged безопасен", noHandlers.CanExecute(null));

        var badHandler = new RelayCommand(() => { });
        badHandler.CanExecuteChanged += (_, _) => throw new InvalidOperationException("обработчик окна");
        badHandler.RaiseCanExecuteChanged();
        check("RelayCommand: ошибка обработчика события не вылетает наружу", true);

        bool threwNull = false;
        try { new RelayCommand((Action)null); } catch (ArgumentNullException) { threwNull = true; }
        check("RelayCommand: пустое действие отвергается", threwNull);
    }

    // AsyncRelayCommand

    private static async Task AsyncCommandChecks(Action<string, bool> check)
    {
        // обычный ход: идёт -> неактивна -> повтор игнорируется -> готово
        var gate = new TaskCompletionSource();
        int runs = 0; object seen = null;
        var cmd = new AsyncRelayCommand(async (o, ct) => { Interlocked.Increment(ref runs); seen = o; await gate.Task; });
        int raised = 0;
        cmd.CanExecuteChanged += (_, _) => Interlocked.Increment(ref raised);
        check("AsyncRelayCommand: до запуска можно и не выполняется", cmd.CanExecute(null) && !cmd.IsRunning);
        Task first = cmd.ExecuteAsync("p");
        check("AsyncRelayCommand: во время работы IsRunning и кнопка неактивна", cmd.IsRunning && !cmd.CanExecute(null));
        Task second = cmd.ExecuteAsync("q");
        await second;
        check("AsyncRelayCommand: повторное нажатие во время работы игнорируется", runs == 1);
        gate.SetResult();
        await first;
        check("AsyncRelayCommand: после окончания снова можно", !cmd.IsRunning && cmd.CanExecute(null));
        check("AsyncRelayCommand: параметр передан", (string)seen == "p");
        check("AsyncRelayCommand: о смене доступности сообщено при запуске и при окончании", raised >= 2);
        await cmd.ExecuteAsync(null);
        check("AsyncRelayCommand: после окончания можно запустить заново", runs == 2);

        // отмена
        var started = new TaskCompletionSource();
        int failedForCancel = 0;
        var cancellable = new AsyncRelayCommand(async ct => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); });
        cancellable.Failed += (_, _) => failedForCancel++;
        Task run = cancellable.ExecuteAsync();
        await started.Task;
        cancellable.Cancel();
        bool finished = await Task.WhenAny(run, Task.Delay(3000)) == run;
        check("AsyncRelayCommand: Cancel прерывает выполнение", finished && !cancellable.IsRunning);
        check("AsyncRelayCommand: отмена не считается ошибкой", failedForCancel == 0);
        cancellable.Cancel();
        check("AsyncRelayCommand: Cancel без работы безопасен", !cancellable.IsRunning);

        // ошибка
        Exception got = null;
        var failing = new AsyncRelayCommand(ct => throw new InvalidOperationException("сбой"));
        failing.Failed += (_, ex) => got = ex;
        bool threw = false;
        try { await failing.ExecuteAsync(); } catch { threw = true; }
        check("AsyncRelayCommand: ошибка не выбрасывается наружу", !threw);
        check("AsyncRelayCommand: ошибка передана подписчику Failed", got is InvalidOperationException && got.Message == "сбой");
        check("AsyncRelayCommand: после ошибки команда снова доступна", !failing.IsRunning && failing.CanExecute(null));

        // ошибка в самом обработчике ошибки
        var failing2 = new AsyncRelayCommand(ct => throw new InvalidOperationException("a"));
        failing2.Failed += (_, _) => throw new InvalidOperationException("b");
        threw = false;
        try { await failing2.ExecuteAsync(); } catch { threw = true; }
        check("AsyncRelayCommand: ошибка обработчика Failed тоже не выбрасывается", !threw && !failing2.IsRunning);

        // условие
        bool allowed = false; int ran = 0;
        var conditional = new AsyncRelayCommand(ct => { ran++; return Task.CompletedTask; }, () => allowed);
        await conditional.ExecuteAsync();
        check("AsyncRelayCommand: пока нельзя, не выполняется", ran == 0 && !conditional.CanExecute(null));
        allowed = true;
        await conditional.ExecuteAsync();
        check("AsyncRelayCommand: когда можно, выполняется", ran == 1);
        var brokenCan = new AsyncRelayCommand(ct => Task.CompletedTask, () => throw new InvalidOperationException());
        await brokenCan.ExecuteAsync();
        check("AsyncRelayCommand: ошибка в проверке означает «нельзя»", !brokenCan.CanExecute(null));

        // событие через диспетчер
        var q = new QueueDispatcher();
        var viaUi = new AsyncRelayCommand(ct => Task.CompletedTask, null, q);
        int r = 0;
        viaUi.CanExecuteChanged += (_, _) => r++;
        await viaUi.ExecuteAsync();
        check("AsyncRelayCommand: события откладываются в поток интерфейса", r == 0 && q.Pending == 2);
        q.Flush();
        check("AsyncRelayCommand: после выполнения очереди события получены", r == 2);

        // Execute из ICommand (как у кнопки)
        int ranViaIcommand = 0;
        var viaButton = new AsyncRelayCommand(ct => { ranViaIcommand++; return Task.CompletedTask; });
        viaButton.Execute(null);
        await Until(() => ranViaIcommand == 1 && !viaButton.IsRunning, 2000);
        check("AsyncRelayCommand: ICommand.Execute запускает действие", ranViaIcommand == 1);

        // отмена во время ошибки гонки
        var spin = new AsyncRelayCommand(async ct => { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { throw; } });
        Task s = spin.ExecuteAsync();
        await Task.Delay(30);
        for (int i = 0; i < 50; i++) spin.Cancel();
        await s;
        check("AsyncRelayCommand: частые Cancel не ломают команду", !spin.IsRunning);
    }

    // ClientApp: вход

    private static async Task SignInChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var ui = new CountingDispatcher();
        var app = env.NewApp(ui);

        var empty = await app.LoginAsync("", "x");
        check("Вход: пустой логин отвергается до обращения к серверу", !empty.IsOk && empty.ErrorCode == ClientAppCodes.InvalidInput && !app.Session.IsAuthenticated);
        var emptyPw = await app.LoginAsync("user", "");
        check("Вход: пустой пароль отвергается", !emptyPw.IsOk && emptyPw.ErrorCode == ClientAppCodes.InvalidInput);
        var emptyReg = await app.RegisterAsync(" ", "x");
        check("Регистрация: пустой логин отвергается", !emptyReg.IsOk && emptyReg.ErrorCode == ClientAppCodes.InvalidInput);

        string login = NewLogin();
        var reg = await app.RegisterAsync(login, "password123");
        check("Регистрация проходит", reg.IsOk);
        var dup = await app.RegisterAsync(login, "password123");
        check("Повторная регистрация того же логина отвергается с понятным текстом", !dup.IsOk && !string.IsNullOrWhiteSpace(dup.ErrorMessage));

        var wrong = await app.LoginAsync(login, "неверный-пароль");
        check("Вход с неверным паролем не удался", !wrong.IsOk && wrong.Context == null);
        check("Неудачный вход не оставляет сеанса и пользователя", !app.Session.IsAuthenticated && app.Current == null);
        check("Неудачный вход не создаёт папку и базу", env.Stores.IsEmpty);

        var ok = await app.LoginAsync(" " + login + " ", "password123");
        check("Вход с верным паролем удался (пробелы вокруг логина отброшены)", ok.IsOk && ok.Context != null);
        UserContext ctx = ok.Context;
        check("Вход: Current указывает на пользователя", ReferenceEquals(app.Current, ctx) && ctx.Login == login && ctx.UserId == app.Session.UserId);
        check("Вход: папка пользователя и подпапки созданы",
            Directory.Exists(ctx.Paths.UserDir) && Directory.Exists(ctx.Paths.TempRoot) && Directory.Exists(ctx.Paths.FilesRoot) && Directory.Exists(ctx.Paths.IncomingRoot));
        check("Вход: все службы собраны", ctx.Keys != null && ctx.Send != null && ctx.Receive != null && ctx.Chats != null && ctx.Realtime != null && ctx.Store != null);
        check("Вход: база создана фабрикой и привязана к пользователю", env.Stores.Count == 1);

        var poll = await ctx.Chats.PollOnceAsync();
        check("Вход: служба чатов рабочая (опрос сервера проходит)", poll.Succeeded);
        check("Вход: фоновое соединение запущено", await Until(() => ctx.Realtime.State == RealtimeState.Connected, 10000));
        check("Вход: окну ничего про выход не сообщали", ui.Posts == 0);

        // второй вход при уже вошедшем пользователе
        string login2 = NewLogin();
        await app.RegisterAsync(login2, "password123");
        var again = await app.LoginAsync(login2, "password123");
        check("Повторный вход другим пользователем удался", again.IsOk && app.Current.Login == login2);
        check("Повторный вход: прежний пользователь остановлен", (await ctx.Chats.PollOnceAsync()).Succeeded == false || ctx.Realtime.State == RealtimeState.Disconnected);
        check("Повторный вход: прежний пользователь не получил второго экземпляра служб", !ReferenceEquals(app.Current, ctx));
        check("Повторный вход: окну сообщили о выходе прежнего пользователя", ui.Posts == 1);

        await app.LogoutAsync();
        check("Выход после повторного входа работает", app.Current == null && !app.Session.IsAuthenticated);
    }

    // ClientApp: выход и конец сеанса

    private static async Task SignOutChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var ui = new CountingDispatcher();
        var app = env.NewApp(ui);
        var events = new List<SessionEndReason>();
        app.SignedOut += (_, e) => { lock (events) events.Add(e.Reason); };

        string login = NewLogin();
        await app.RegisterAsync(login, "password123");
        var r = await app.LoginAsync(login, "password123");
        UserContext ctx = r.Context;
        await Until(() => ctx.Realtime.State == RealtimeState.Connected, 10000);

        await app.LogoutAsync();
        check("Выход: пользователя больше нет, сеанс закончен", app.Current == null && !app.Session.IsAuthenticated);
        check("Выход: событие SignedOut поднято один раз с причиной «вышел сам»",
            await Until(() => { lock (events) return events.Count == 1; }) && events[0] == SessionEndReason.LoggedOut);
        check("Выход: соединение закрыто", ctx.Realtime.State == RealtimeState.Disconnected);
        var poll = await ctx.Chats.PollOnceAsync();
        check("Выход: опрос чатов остановлен (сеанса нет)", !poll.Succeeded);
        check("Выход: служба чатов освобождена", poll.ErrorCode == ChatCodes.Disposed);
        check("Выход: приём фрагментов остановлен (очередь больше не принимает)",
            !ctx.Realtime.Ingress.Enqueue(new FragmentPush(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, 1, 1, new byte[16], new byte[0], new byte[] { 1 })));

        await app.LogoutAsync();
        await Task.Delay(100);
        check("Повторный выход безопасен и событие не дублирует", events.Count == 1);

        // повторный вход тем же пользователем
        var back = await app.LoginAsync(login, "password123");
        check("Повторный вход тем же пользователем удался (хранилище ключей открылось тем же паролем)", back.IsOk);
        check("Повторный вход: база та же, а не новая", env.Stores.Count == 1);

        // конец сеанса по инициативе сервера
        UserContext ctx2 = back.Context;
        app.Session.End(SessionEndReason.Expired);
        check("Конец сеанса: SignedOut с причиной «истёк»",
            await Until(() => { lock (events) return events.Count == 2; }) && events[1] == SessionEndReason.Expired);
        check("Конец сеанса: пользователя нет", await Until(() => app.Current == null));
        check("Конец сеанса: соединение закрыто", await Until(() => ctx2.Realtime.State == RealtimeState.Disconnected));

        // после конца сеанса можно войти снова
        var third = await app.LoginAsync(login, "password123");
        check("После конца сеанса можно войти снова", third.IsOk && app.Current != null);

        // освобождение приложения
        await app.DisposeAsync();
        check("DisposeAsync: пользователь выведен", app.Current == null && !app.Session.IsAuthenticated);
        var afterDispose = await app.LoginAsync(login, "password123");
        check("После DisposeAsync вход невозможен", !afterDispose.IsOk && afterDispose.ErrorCode == ClientAppCodes.Disposed);
        await app.DisposeAsync();
        check("DisposeAsync повторно безопасен", true);

        // параллельные входы и выходы не ломают приложение
        var app2 = env.NewApp();
        string l3 = NewLogin();
        await app2.RegisterAsync(l3, "password123");
        var tasks = new List<Task>();
        for (int i = 0; i < 6; i++) tasks.Add(i % 2 == 0 ? app2.LoginAsync(l3, "password123") : app2.LogoutAsync());
        await Task.WhenAll(tasks);
        await app2.LogoutAsync();
        check("Параллельные входы и выходы заканчиваются согласованным состоянием", app2.Current == null && !app2.Session.IsAuthenticated);

        // отмена входа
        var app3 = env.NewApp();
        string l4 = NewLogin();
        await app3.RegisterAsync(l4, "password123");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool canceled = false;
        try { await app3.LoginAsync(l4, "password123", cts.Token); } catch (OperationCanceledException) { canceled = true; }
        check("Отменённый вход бросает отмену и не оставляет сеанса", canceled && !app3.Session.IsAuthenticated && app3.Current == null);
    }

    // ClientApp: сбои локальной части

    private sealed class ThrowingStore : ILocalStore
    {
        private readonly InMemoryLocalStore _inner = new();
        public Task InitializeAsync(CancellationToken ct = default) => throw new IOException("тест: диск недоступен");
        public Task<byte[]> GetMetaAsync(string name, CancellationToken ct = default) => _inner.GetMetaAsync(name, ct);
        public Task SetMetaAsync(string name, byte[] value, CancellationToken ct = default) => _inner.SetMetaAsync(name, value, ct);
        public Task<bool> AddChatAsync(LocalChat chat, CancellationToken ct = default) => _inner.AddChatAsync(chat, ct);
        public Task<LocalChat> GetChatAsync(Guid chatId, CancellationToken ct = default) => _inner.GetChatAsync(chatId, ct);
        public Task<IReadOnlyList<LocalChat>> GetChatsAsync(CancellationToken ct = default) => _inner.GetChatsAsync(ct);
        public Task<bool> ActivateChatAsync(Guid chatId, byte[] keyBlob, byte[] peerPublicKey, CancellationToken ct = default) => _inner.ActivateChatAsync(chatId, keyBlob, peerPublicKey, ct);
        public Task<int> CloseChatAsync(Guid chatId, DateTime closedAtUtc, string reason, CancellationToken ct = default) => _inner.CloseChatAsync(chatId, closedAtUtc, reason, ct);
        public Task<bool> DeleteChatAsync(Guid chatId, CancellationToken ct = default) => _inner.DeleteChatAsync(chatId, ct);
        public Task<bool> AddMessageAsync(LocalMessage message, CancellationToken ct = default) => _inner.AddMessageAsync(message, ct);
        public Task<LocalMessage> GetMessageAsync(Guid messageId, CancellationToken ct = default) => _inner.GetMessageAsync(messageId, ct);
        public Task<IReadOnlyList<LocalMessage>> GetMessagesAsync(Guid chatId, CancellationToken ct = default) => _inner.GetMessagesAsync(chatId, ct);
        public Task<IReadOnlyList<LocalMessage>> GetMessagesByStatusAsync(IReadOnlyCollection<MessageStatus> statuses, CancellationToken ct = default) => _inner.GetMessagesByStatusAsync(statuses, ct);
        public Task<bool> UpdateMessageAsync(LocalMessage message, CancellationToken ct = default) => _inner.UpdateMessageAsync(message, ct);
        public Task<int> MarkMessagesAsync(IReadOnlyCollection<MessageStatus> from, MessageStatus to, string error, CancellationToken ct = default) => _inner.MarkMessagesAsync(from, to, error, ct);
    }

    private static async Task LocalFailureChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();

        // 1. локальная база защищена другим паролем
        var app = env.NewApp();
        string login = NewLogin();
        var reg = await app.Api.RegisterAsync(login, "password123");
        Guid id = reg.Value.UserId;
        var paths = new UserDataPaths(env.Root, id);
        var pre = new InMemoryLocalStore();
        env.Stores[paths.UserDir] = pre;
        (await KeyStore.OpenAsync(pre, "совсем-другой-пароль", 1000)).Dispose();

        var wrongLocal = await app.LoginAsync(login, "password123");
        check("Чужой пароль базы: вход отклонён понятным кодом", !wrongLocal.IsOk && wrongLocal.ErrorCode == ClientAppCodes.WrongLocalPassword);
        check("Чужой пароль базы: вход на сервере отменён (нельзя остаться вошедшим без ключей)", !app.Session.IsAuthenticated && app.Current == null);

        // 2. база не открывается
        var app2 = env.NewApp(null, o => o.StoreFactory = _ => new ThrowingStore());
        string login2 = NewLogin();
        await app2.RegisterAsync(login2, "password123");
        var broken = await app2.LoginAsync(login2, "password123");
        check("База не открылась: вход отклонён кодом локальной ошибки", !broken.IsOk && broken.ErrorCode == ClientAppCodes.LocalError);
        check("База не открылась: вход на сервере отменён", !app2.Session.IsAuthenticated && app2.Current == null);
        check("База не открылась: текст ошибки понятен", !string.IsNullOrWhiteSpace(broken.ErrorMessage));

        // сеанс закончился, пока собирались службы
        ClientApp app2b = null;
        int signedOut = 0;
        app2b = env.NewApp(null, o => o.StoreFactory = p => { app2b.Session.End(SessionEndReason.Expired); return new InMemoryLocalStore(); });
        app2b.SignedOut += (_, _) => Interlocked.Increment(ref signedOut);
        string login2b = NewLogin();
        await app2b.RegisterAsync(login2b, "password123");
        var racing = await app2b.LoginAsync(login2b, "password123");
        check("Сеанс кончился во время сборки: вход отклонён", !racing.IsOk && racing.ErrorCode == ApiCodes.Unauthorized);
        check("Сеанс кончился во время сборки: пользователя нет, службы остановлены", app2b.Current == null && await Until(() => Volatile.Read(ref signedOut) == 1));

        // 3. восстановление после прошлого запуска при входе: незавершённая отправка становится не отправлено
        var app3 = env.NewApp();
        string login3 = NewLogin();
        var reg3 = await app3.Api.RegisterAsync(login3, "password123");
        var paths3 = new UserDataPaths(env.Root, reg3.Value.UserId);
        var st = new InMemoryLocalStore();
        env.Stores[paths3.UserDir] = st;
        var keys = await KeyStore.OpenAsync(st, "password123", 1000);
        Guid chatId = Guid.NewGuid(), msgId = Guid.NewGuid();
        await st.AddChatAsync(new LocalChat
        {
            ChatId = chatId, PeerId = Guid.NewGuid(), PeerLogin = "x", Role = LocalChatRole.Initiator,
            Algorithm = CipherAlgorithm.RC6, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7, State = LocalChatState.Closed,
            MyPublicKey = new byte[] { 1 }, CreatedAtUtc = DateTime.UtcNow
        });
        await st.AddMessageAsync(new LocalMessage
        {
            MessageId = msgId, ChatId = chatId, Direction = MessageDirection.Sent, Kind = MyCryptoProject.Core.Messaging.MessageKind.Text,
            SentAtUtc = DateTime.UtcNow, Text = "незавершённое", Status = MessageStatus.Sending
        });
        keys.Dispose();
        paths3.EnsureCreated();
        string leftover = Path.Combine(paths3.TempRoot, Guid.NewGuid().ToString("N") + ".enc");
        File.WriteAllBytes(leftover, new byte[10]);

        var rec = await app3.LoginAsync(login3, "password123");
        check("Восстановление: вход удался", rec.IsOk);
        var after = await st.GetMessageAsync(msgId);
        check("Восстановление: незавершённая отправка стала «не отправлено»", after != null && after.Status == MessageStatus.Failed);
        check("Восстановление: временный файл прошлого запуска удалён", !File.Exists(leftover));
        await app3.LogoutAsync();
    }
}
