using System.Collections.Concurrent;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Presentation;
using MyCryptoProject.ClientLogic.Realtime;
using MyCryptoProject.ClientLogic.Storage;
using Env = ClientAppChecks.Env;
using QueueDispatcher = ClientAppChecks.QueueDispatcher;

public static class ClientViewModelChecks
{
    private sealed class SlowHandler : DelegatingHandler
    {
        public int Delay; public int LoginRequests; public bool Down;
        public SlowHandler() : base(new HttpClientHandler { UseProxy = false }) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri.AbsolutePath.EndsWith("auth/login")) Interlocked.Increment(ref LoginRequests);
            if (Down) throw new HttpRequestException("тест: сервер недоступен");
            if (Delay > 0) await Task.Delay(Delay, ct);
            return await base.SendAsync(request, ct);
        }
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        await LoginChecks(check);
        await MainChecks(check);
        LogChecks(check);
    }

    // LoginViewModel

    private static async Task LoginChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var slow = new SlowHandler();
        var app = env.NewApp(null, o => o.HttpHandlerFactory = () => slow);
        var vm = new LoginViewModel(app);
        var signedIn = new List<UserContext>();
        vm.SignedIn += (_, c) => signedIn.Add(c);
        int canChanged = 0;
        vm.LoginCommand.CanExecuteChanged += (_, _) => canChanged++;

        check("Вход (экран): сначала поля пусты, кнопки неактивны", vm.Login == "" && vm.Password == "" && !vm.LoginCommand.CanExecute(null) && !vm.RegisterCommand.CanExecute(null));
        check("Вход (экран): строка состояния пуста, это не ошибка", vm.StatusText == "" && !vm.IsError && !vm.IsBusy);
        check("Вход (экран): адрес сервера показан", vm.ServerText == env.Uri.ToString());
        vm.Login = "someone";
        check("Вход (экран): только логин: кнопки всё ещё неактивны", !vm.LoginCommand.CanExecute(null));
        vm.Password = "pw";
        check("Вход (экран): логин и пароль: кнопки активны", vm.LoginCommand.CanExecute(null) && vm.RegisterCommand.CanExecute(null) && vm.CanSubmit);
        check("Вход (экран): окно уведомлено о смене доступности кнопок", canChanged >= 2);
        vm.Login = "   ";
        check("Вход (экран): логин из пробелов не годится", !vm.LoginCommand.CanExecute(null));
        vm.Login = null;
        check("Вход (экран): null вместо логина превращается в пустую строку", vm.Login == "");

        var withNotice = new LoginViewModel(app, "Сеанс завершён. Войдите снова.");
        check("Вход (экран): сообщение при открытии показывается", withNotice.StatusText == "Сеанс завершён. Войдите снова." && !withNotice.IsError);

        // регистрация
        string login = ClientAppChecks.NewLogin();
        vm.Login = login; vm.Password = "password123";
        await vm.RegisterCommand.ExecuteAsync();
        check("Регистрация (экран): успех виден в строке состояния без ошибки", !vm.IsError && vm.StatusText.Contains("Аккаунт создан"));
        check("Регистрация (экран): поля сохранены, экран не занят", vm.Login == login && vm.Password == "password123" && !vm.IsBusy);
        check("Регистрация (экран): вход после неё не выполнялся", signedIn.Count == 0 && app.Current == null);
        await vm.RegisterCommand.ExecuteAsync();
        check("Повторная регистрация (экран): ошибка с текстом", vm.IsError && vm.StatusText.Length > 0 && !vm.IsBusy);

        // неверный пароль
        vm.Password = "неверный";
        await vm.LoginCommand.ExecuteAsync();
        check("Вход (экран): неверный пароль даёт ошибку и не входит", vm.IsError && vm.StatusText.Length > 0 && signedIn.Count == 0 && app.Current == null);
        check("Вход (экран): после ошибки пароль остался (можно поправить)", vm.Password == "неверный" && !vm.IsBusy && vm.CanSubmit);

        // успешный вход
        vm.Password = "password123";
        await vm.LoginCommand.ExecuteAsync();
        check("Вход (экран): успешный вход сообщён один раз с контекстом", signedIn.Count == 1 && ReferenceEquals(signedIn[0], app.Current));
        check("Вход (экран): пароль стёрт после входа", vm.Password == "");
        check("Вход (экран): строка состояния пуста после входа", vm.StatusText == "" && !vm.IsError && !vm.IsBusy);
        await app.LogoutAsync();

        // занятость, отмена
        slow.Delay = 800;
        vm.Password = "password123";
        Task running = vm.LoginCommand.ExecuteAsync();
        check("Вход (экран): во время входа экран занят", vm.IsBusy && vm.StatusText.Contains("вход"));
        check("Вход (экран): во время входа поля ввода недоступны", !vm.IsIdle);
        check("Вход (экран): во время входа обе кнопки неактивны, «Отмена» активна",
            !vm.LoginCommand.CanExecute(null) && !vm.RegisterCommand.CanExecute(null) && vm.CancelCommand.CanExecute(null));
        Task second = vm.LoginCommand.ExecuteAsync();
        await second;
        vm.CancelCommand.Execute(null);
        await running;
        check("Вход (экран): отмена прерывает вход и сообщает об этом", !vm.IsBusy && vm.StatusText == "Вход отменён." && !vm.IsError);
        check("Вход (экран): после отмены поля ввода снова доступны", vm.IsIdle);
        check("Вход (экран): после отмены нет вошедшего пользователя", app.Current == null && !app.Session.IsAuthenticated);
        check("Вход (экран): второе нажатие во время входа запроса не породило", slow.LoginRequests == 3);
        check("Вход (экран): после отмены «Отмена» неактивна, кнопки снова активны", !vm.CancelCommand.CanExecute(null) && vm.LoginCommand.CanExecute(null));

        // регистрация с отменой
        slow.Delay = 800;
        Task reg = vm.RegisterCommand.ExecuteAsync();
        vm.CancelCommand.Execute(null);
        await reg;
        check("Регистрация (экран): отмена сообщает об этом", vm.StatusText == "Регистрация отменена." && !vm.IsBusy);
        slow.Delay = 0;

        // нет связи
        slow.Down = true;
        await vm.LoginCommand.ExecuteAsync();
        check("Вход (экран): нет связи, понятный текст", vm.IsError && vm.StatusText == "Нет связи с сервером." && !vm.IsBusy);
        slow.Down = false;
        await vm.LoginCommand.ExecuteAsync();
        check("Вход (экран): после восстановления связи вход проходит", signedIn.Count == 2 && app.Current != null);
        await app.LogoutAsync();

        // чужой пароль базы
        var env2App = env.NewApp();
        var vm2 = new LoginViewModel(env2App);
        string login2 = ClientAppChecks.NewLogin();
        var reg2 = await env2App.Api.RegisterAsync(login2, "password123");
        var paths = new UserDataPaths(env.Root, reg2.Value.UserId);
        var pre = new InMemoryLocalStore();
        env.Stores[paths.UserDir] = pre;
        (await KeyStore.OpenAsync(pre, "другой-пароль", 1000)).Dispose();
        vm2.Login = login2; vm2.Password = "password123";
        var got = new List<UserContext>();
        vm2.SignedIn += (_, c) => got.Add(c);
        await vm2.LoginCommand.ExecuteAsync();
        check("Вход (экран): чужой пароль локальной базы объяснён пользователю", vm2.IsError && vm2.StatusText.Contains("другим паролем") && got.Count == 0);
        check("Вход (экран): при этом пользователь не остался вошедшим", env2App.Current == null && !env2App.Session.IsAuthenticated);

        // обработчик входа, бросающий исключение, не ломает экран
        var env3 = env.NewApp();
        var vm3 = new LoginViewModel(env3);
        string login3 = ClientAppChecks.NewLogin();
        await env3.RegisterAsync(login3, "password123");
        vm3.Login = login3; vm3.Password = "password123";
        vm3.SignedIn += (_, _) => throw new InvalidOperationException("ошибка в обработчике окна");
        Exception reported = null;
        vm3.Failure += (_, ex) => reported = ex;
        await vm3.LoginCommand.ExecuteAsync();
        check("Вход (экран): ошибка в обработчике входа не роняет программу и попадает в журнал",
            reported is InvalidOperationException && vm3.IsError && !vm3.IsBusy);
        await env3.LogoutAsync();
    }

    // MainViewModel

    private static async Task MainChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var q = new QueueDispatcher();
        var app = env.NewApp(q);
        string login = ClientAppChecks.NewLogin();
        await app.RegisterAsync(login, "password123");
        var r = await app.LoginAsync(login, "password123");
        UserContext ctx = r.Context;
        var vm = new MainViewModel(app, ctx);

        check("Главный экран: показан вошедший пользователь", vm.UserLogin == login && vm.Title == "Секретный чат — " + login);
        check("Главный экран: описания состояний", MainViewModel.Describe(RealtimeState.Connected) == "Онлайн"
            && MainViewModel.Describe(RealtimeState.Connecting) == "Подключение…"
            && MainViewModel.Describe(RealtimeState.Reconnecting) == "Переподключение…"
            && MainViewModel.Describe(RealtimeState.Disconnected) == "Не в сети");

        bool online = await ClientAppChecks.Until(() => { q.Flush(); return vm.IsOnline; }, 10000);
        check("Главный экран: связь установилась, показано «Онлайн»", online && vm.ConnectionText == "Онлайн");

        var changes = new List<string>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        await app.LogoutAsync();
        check("Главный экран: изменение связи из фонового потока откладывается в поток интерфейса",
            vm.IsOnline && vm.ConnectionText == "Онлайн" && q.Pending > 0);
        q.Flush();
        check("Главный экран: после обработки очереди показано «Не в сети»", !vm.IsOnline && vm.ConnectionText == "Не в сети");
        check("Главный экран: окно уведомлено об изменении текста связи", changes.Contains("ConnectionText") && changes.Contains("IsOnline"));
        vm.Dispose();

        // отписка
        var r2 = await app.LoginAsync(login, "password123");
        var vm2 = new MainViewModel(app, r2.Context);
        await ClientAppChecks.Until(() => { q.Flush(); return vm2.IsOnline; }, 10000);
        vm2.Dispose();
        q.Flush();
        string before = vm2.ConnectionText;
        await app.LogoutAsync();
        q.Flush();
        check("Главный экран: после Dispose состояние больше не меняется", vm2.ConnectionText == before);

        // выход кнопкой
        var r3 = await app.LoginAsync(login, "password123");
        var vm3 = new MainViewModel(app, r3.Context);
        var ended = new List<SessionEndReason>();
        app.SignedOut += (_, e) => ended.Add(e.Reason);
        await vm3.LogoutCommand.ExecuteAsync();
        q.Flush();
        check("Главный экран: команда выхода выводит пользователя", app.Current == null && !app.Session.IsAuthenticated);
        check("Главный экран: выход сообщён окну один раз", ended.Count == 1 && ended[0] == SessionEndReason.LoggedOut);
        vm3.Dispose();
    }

    // FileLog

    private static void LogChecks(Action<string, bool> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "mcp-log-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "sub", "client.log");
        try
        {
            var log = new FileLog(path);
            log.Info("запуск");
            check("Журнал: файл и папки создаются сами", File.Exists(path));
            log.Error("сбой", new InvalidOperationException("подробность"));
            string text = File.ReadAllText(path);
            check("Журнал: записаны уровни и сообщения", text.Contains("INFO запуск") && text.Contains("ERROR сбой"));
            check("Журнал: записано исключение (тип и текст)", text.Contains("InvalidOperationException") && text.Contains("подробность"));

            // много потоков
            Parallel.For(0, 200, i => log.Info("строка-" + i));
            string all = File.ReadAllText(path);
            int found = Enumerable.Range(0, 200).Count(i => all.Contains("строка-" + i + Environment.NewLine));
            check("Журнал: параллельные записи не теряются и не склеиваются", found == 200);

            // ротация
            string rpath = Path.Combine(dir, "rot.log");
            var small = new FileLog(rpath, 2048);
            for (int i = 0; i < 100; i++) small.Info(new string('x', 100) + i);
            check("Журнал: большой файл переименовывается в .1", File.Exists(rpath + ".1") && new FileInfo(rpath).Length <= 4096);

            // неработающий путь
            string blocker = Path.Combine(dir, "file.txt");
            File.WriteAllText(blocker, "x");
            var broken = new FileLog(Path.Combine(blocker, "nested", "x.log"));
            bool threw = false;
            try { broken.Error("не запишется", new Exception("e")); } catch { threw = true; }
            check("Журнал: невозможность записи не бросает исключений", !threw);

            bool badArg = false;
            try { new FileLog(""); } catch (ArgumentException) { badArg = true; }
            check("Журнал: пустой путь отвергается", badArg);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
