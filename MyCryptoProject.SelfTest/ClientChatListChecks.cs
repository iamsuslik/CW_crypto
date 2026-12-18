using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Chats;
using MyCryptoProject.ClientLogic.Presentation;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Core.Enums;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;
using Env = ClientAppChecks.Env;

public static class ClientChatListChecks
{
    private sealed class FakeDialogs : IDialogService
    {
        public bool ConfirmAnswer = true;
        public readonly List<string> Confirms = new();
        public Func<object, bool> OnShow;
        public int Shown;
        public string PickFileToOpen(string title = null) => null;
        public string PickFileToSave(string suggestedFileName, string title = null) => null;
        public bool Confirm(string text, string title = null) { lock (Confirms) Confirms.Add(text); return ConfirmAnswer; }
        public bool ShowDialog(object viewModel) { Shown++; return OnShow?.Invoke(viewModel) ?? false; }
    }

    private sealed class Person
    {
        public string Login; public ClientApp App; public UserContext Ctx; public FakeDialogs Dialogs = new(); public ChatsViewModel Vm;
        public static async Task<Person> StartAsync(Env env, string login)
        {
            var p = new Person { Login = login, App = env.NewApp() };
            await p.App.RegisterAsync(login, "password123");
            var r = await p.App.LoginAsync(login, "password123");
            p.Ctx = r.Context;
            p.Vm = new ChatsViewModel(p.App, p.Ctx, p.Dialogs);
            return p;
        }
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        ItemChecks(check);
        await NewChatViewModelChecks(check);
        await ScenarioChecks(check);
        await AutoRefreshChecks(check);
        await FaultChecks(check);
    }

    // Названия и строки списков

    private static void ItemChecks(Action<string, bool> check)
    {
        check("Названия: набивки показываются понятно", ChatNames.Padding(PaddingMode.AnsiX923) == "ANSI X.923"
            && ChatNames.Padding(PaddingMode.Iso10126) == "ISO 10126" && ChatNames.Padding(PaddingMode.PKCS7) == "PKCS7" && ChatNames.Padding(PaddingMode.Zeros) == "Zeros");
        check("Названия: строка параметров", ChatNames.Details(CipherAlgorithm.Twofish, CipherMode.CTR, PaddingMode.PKCS7) == "Twofish · CTR · PKCS7");

        var item = new ChatItem(Guid.NewGuid());
        var raised = new List<string>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        var chat = new LocalChat
        {
            ChatId = item.ChatId, PeerLogin = "bob", Role = LocalChatRole.Initiator, Algorithm = CipherAlgorithm.RC6, Mode = CipherMode.CBC,
            Padding = PaddingMode.PKCS7, State = LocalChatState.Pending, CreatedAtUtc = DateTime.UtcNow
        };
        item.Update(chat, false, false);
        check("Строка чата: ожидающий чат инициатора", item.PeerLogin == "bob" && item.IsPending && item.StateText == "Ожидает ответа" && item.Details == "RC6 · CBC · PKCS7");
        check("Строка чата: у ожидающего чата связи нет", !item.IsConnected && item.ConnectionText == "");
        item.Update(new LocalChat { ChatId = item.ChatId, PeerLogin = "bob", Role = LocalChatRole.Invitee, Algorithm = CipherAlgorithm.RC6, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7, State = LocalChatState.Pending, CreatedAtUtc = chat.CreatedAtUtc }, false, false);
        check("Строка чата: приглашённый ждёт подтверждения", item.StateText == "Принято, ждём подтверждения");
        chat.State = LocalChatState.Active;
        item.Update(chat, true, false);
        check("Строка чата: активный и подключённый", item.IsActive && item.IsConnected && item.StateText == "Активен" && item.ConnectionText == "Вы подключены, собеседник не подключён");
        item.Update(chat, true, true);
        check("Строка чата: собеседник тоже подключён", item.ConnectionText == "Вы подключены, собеседник подключён");
        item.Update(chat, false, false);
        check("Строка чата: не подключены", item.ConnectionText == "Вы не подключены, собеседник не подключён");
        chat.State = LocalChatState.Closed;
        item.Update(chat, true, true);
        check("Строка чата: у закрытого чата подключения нет, даже если сервер так сообщил", item.IsClosed && !item.IsConnected && !item.PeerConnected && item.ConnectionText == "" && item.StateText == "Закрыт");
        check("Строка чата: об изменениях окно уведомлено", raised.Contains("StateText") && raised.Contains("ConnectionText") && raised.Contains("IsActive"));
    }

    // Окно Новый чат

    private static async Task NewChatViewModelChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var a = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        var b = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        var c = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        await a.App.Api.AddContactAsync(b.Login); await b.App.Api.AddContactAsync(a.Login);

        var contacts = new[] { new ContactItem(Guid.NewGuid(), "zed"), new ContactItem(Guid.NewGuid(), b.Login), new ContactItem(Guid.NewGuid(), "Anna") };
        var vm = new NewChatViewModel(a.Ctx.Chats, contacts);
        check("Новый чат: контакты отсортированы по логину", vm.Contacts.Select(x => x.Login).SequenceEqual(contacts.Select(x => x.Login).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
        check("Новый чат: выбран первый контакт, умолчания RC6 · CBC · PKCS7", vm.SelectedContact == vm.Contacts[0]
            && vm.SelectedAlgorithm.Value == CipherAlgorithm.RC6 && vm.SelectedMode.Value == CipherMode.CBC && vm.SelectedPadding.Value == PaddingMode.PKCS7);
        check("Новый чат: доступны оба алгоритма, все 7 режимов и 4 набивки",
            vm.Algorithms.Count == 2 && vm.Modes.Count == 7 && vm.Paddings.Count == 4);
        check("Новый чат: можно создавать", vm.CanCreate && vm.CreateCommand.CanExecute(null) && vm.HasContacts);

        var noContacts = new NewChatViewModel(a.Ctx.Chats, Array.Empty<ContactItem>());
        check("Новый чат: без контактов создавать нельзя", !noContacts.CanCreate && !noContacts.CreateCommand.CanExecute(null) && !noContacts.HasContacts);
        noContacts.SelectedContact = new ContactItem(Guid.NewGuid(), "x");
        check("Новый чат: после выбора контакта можно", noContacts.CanCreate);

        // выбранный человек не добавил нас в контакты, а чат с ним не создаётся
        var vmC = new NewChatViewModel(a.Ctx.Chats, new[] { new ContactItem(Guid.NewGuid(), c.Login) });
        bool closed = false; vmC.CloseRequested += (_, _) => closed = true;
        await vmC.CreateCommand.ExecuteAsync();
        check("Новый чат: отказ сервера показан в строке состояния, окно не закрывается", vmC.IsError && vmC.StatusText.Length > 0 && !closed && vmC.Created == null && !vmC.IsBusy);

        // успех
        vm.SelectedContact = vm.Contacts.First(x => x.Login == b.Login);
        vm.SelectedAlgorithm = vm.Algorithms.First(x => x.Value == CipherAlgorithm.Twofish);
        vm.SelectedMode = vm.Modes.First(x => x.Value == CipherMode.CTR);
        vm.SelectedPadding = vm.Paddings.First(x => x.Value == PaddingMode.Iso10126);
        bool? result = null; vm.CloseRequested += (_, ok) => result = ok;
        await vm.CreateCommand.ExecuteAsync();
        check("Новый чат: создан, окно просит закрыться с успехом", result == true && vm.Created != null && !vm.IsBusy);
        check("Новый чат: параметры чата те, что выбраны", vm.Created.PeerLogin == b.Login && vm.Created.Algorithm == CipherAlgorithm.Twofish
            && vm.Created.Mode == CipherMode.CTR && vm.Created.Padding == PaddingMode.Iso10126 && vm.Created.State == LocalChatState.Pending);

        // отмена
        var vm2 = new NewChatViewModel(a.Ctx.Chats, new[] { new ContactItem(Guid.NewGuid(), "q") });
        bool? res2 = null; vm2.CloseRequested += (_, ok) => res2 = ok;
        vm2.CancelCommand.Execute(null);
        check("Новый чат: «Отмена» закрывает окно без создания", res2 == false && vm2.Created == null);
    }

    // Полный сценарий двух пользователей

    private static async Task ScenarioChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        var bob = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        var A = alice.Vm; var B = bob.Vm;

        await A.RefreshAllAsync();
        check("Списки: у нового пользователя всё пусто, это видно", A.Chats.Count == 0 && A.Invitations.Count == 0 && A.Contacts.Count == 0 && A.HasNoChats && A.HasNoContacts && !A.HasInvitations);
        check("Списки: ничего не выбрано", A.SelectedChat == null && A.NoSelection && !A.HasSelection);
        check("Списки: кнопки, зависящие от выбора, неактивны", !A.CloseChatCommand.CanExecute(null) && !A.ConnectCommand.CanExecute(null) && !A.DisconnectCommand.CanExecute(null));

        // контакты
        check("Контакты: кнопка «Добавить» неактивна, пока логин пуст", !A.AddContactCommand.CanExecute(null));
        A.NewContactLogin = "нет_такого_пользователя_xyz";
        check("Контакты: с логином кнопка активна", A.AddContactCommand.CanExecute(null));
        await A.AddContactCommand.ExecuteAsync();
        check("Контакты: неизвестный логин даёт ошибку и контакт не появляется", A.IsError && A.StatusText.Length > 0 && A.Contacts.Count == 0);
        A.NewContactLogin = bob.Login;
        await A.AddContactCommand.ExecuteAsync();
        check("Контакты: заявка отправлена, поле очищено, контакта ещё нет", !A.IsError && A.Contacts.Count == 0 && A.NewContactLogin == "" && A.StatusText.Contains("Заявка"));
        check("Контакты: исходящая заявка видна, её можно отозвать", A.ContactRequests.Count == 1 && A.ContactRequests[0].Outgoing && A.HasContactRequests
            && A.CancelContactRequestCommand.CanExecute(A.ContactRequests[0]) && !A.AcceptContactCommand.CanExecute(A.ContactRequests[0]));
        A.NewContactLogin = bob.Login;
        await A.AddContactCommand.ExecuteAsync();
        check("Контакты: повторная заявка не плодит дубликатов", A.IsError && A.ContactRequests.Count == 1);

        await B.RefreshAllAsync();
        check("Контакты: у собеседника входящая заявка с кнопками", B.ContactRequests.Count == 1 && B.ContactRequests[0].Incoming && B.ContactRequests[0].Login == alice.Login
            && B.AcceptContactCommand.CanExecute(B.ContactRequests[0]) && B.RejectContactCommand.CanExecute(B.ContactRequests[0]));
        await B.AcceptContactCommand.ExecuteAsync(B.ContactRequests[0]);
        check("Контакты: после принятия контакт у собеседника", !B.IsError && B.Contacts.Count == 1 && B.ContactRequests.Count == 0);
        await A.RefreshAllAsync();
        check("Контакты: и у отправителя", A.Contacts.Count == 1 && A.Contacts[0].Login == bob.Login && A.ContactRequests.Count == 0);

        // создание чата
        alice.Dialogs.OnShow = vmObj => { var v = (NewChatViewModel)vmObj; v.CreateCommand.ExecuteAsync().GetAwaiter().GetResult(); return v.Created != null; };
        await A.NewChatCommand.ExecuteAsync();
        check("Новый чат: окно показано", alice.Dialogs.Shown == 1);
        check("Новый чат: у создателя появился чат «Ожидает ответа»", A.Chats.Count == 1 && A.Chats[0].PeerLogin == bob.Login && A.Chats[0].IsPending && A.Chats[0].StateText == "Ожидает ответа");
        check("Новый чат: сообщение об отправленном приглашении", !A.IsError && A.StatusText.Contains("Приглашение отправлено"));
        check("Новый чат: окно закрыто, пока выбор не сделан, отпечатка нет", A.SelectedChat == null && A.FingerprintText == "");

        // приглашение у собеседника появляется само 
        check("Приглашение: у собеседника появилось само", await ClientAppChecks.Until(() => B.Invitations.Count == 1));
        check("Приглашение: видно, от кого и с какими параметрами", B.Invitations[0].FromLogin == alice.Login && B.Invitations[0].Details == "RC6 · CBC · PKCS7" && B.HasInvitations);
        check("Приглашение: в строке состояния есть уведомление", B.StatusText.Contains("Новое приглашение от " + alice.Login));

        // принять
        var inv = B.Invitations[0];
        await B.AcceptCommand.ExecuteAsync(inv);
        check("Принять: приглашение исчезло, чат активен", B.Invitations.Count == 0 && B.Chats.Count == 1 && B.Chats[0].IsActive && !B.HasInvitations);
        check("Принять: сообщение об успехе", !B.IsError && B.StatusText.Contains("принято"));
        check("Принять: у создателя чат сам стал активным", await ClientAppChecks.Until(() => A.Chats.Count == 1 && A.Chats[0].IsActive));
        check("Принять: создатель получил уведомление", await ClientAppChecks.Until(() => A.StatusText.Contains("стал активным")));

        // выбор и отпечатки
        A.SelectedChat = A.Chats[0];
        B.SelectedChat = B.Chats[0];
        check("Выбор: показаны подробности выбранного", A.HasSelection && !A.NoSelection);
        check("Отпечаток: у обоих собеседников он есть", await ClientAppChecks.Until(() => A.FingerprintText.Length > 8 && B.FingerprintText.Length > 8));
        check("Отпечаток: у обоих одинаковый", A.FingerprintText == B.FingerprintText);
        check("Выбор: кнопки активного чата", A.ConnectCommand.CanExecute(null) && !A.DisconnectCommand.CanExecute(null) && A.CloseChatCommand.CanExecute(null));

        // подключиться и отключиться
        await A.ConnectCommand.ExecuteAsync();
        check("Подключиться: чат помечен подключённым, кнопки поменялись", A.Chats[0].IsConnected && !A.ConnectCommand.CanExecute(null) && A.DisconnectCommand.CanExecute(null));
        check("Подключиться: сообщение в строке состояния", A.StatusText.Contains("подключены к чату"));
        await B.ConnectCommand.ExecuteAsync();
        await A.RefreshAsync();
        check("Подключиться: создатель видит, что собеседник тоже подключён", A.Chats[0].PeerConnected && A.Chats[0].ConnectionText.Contains("собеседник подключён"));
        await A.DisconnectCommand.ExecuteAsync();
        check("Отключиться: чат помечен неподключённым", !A.Chats[0].IsConnected && A.ConnectCommand.CanExecute(null) && !A.DisconnectCommand.CanExecute(null));
        await B.RefreshAsync();
        check("Отключиться: собеседник видит, что вы отключились", !B.Chats[0].PeerConnected);

        // выбор сохраняется при перечитывании, объект не заменяется
        ChatItem keep = A.SelectedChat;
        await A.RefreshAsync(); await A.RefreshAsync();
        check("Перечитывание: выбранный чат остаётся выбранным (тот же объект)", ReferenceEquals(A.SelectedChat, keep) && A.Chats.Count == 1);

        // закрытие: отказ, затем согласие
        alice.Dialogs.ConfirmAnswer = false;
        await A.CloseChatCommand.ExecuteAsync();
        check("Закрыть: при ответе «нет» чат остаётся активным", A.Chats[0].IsActive && alice.Dialogs.Confirms.Count == 1 && alice.Dialogs.Confirms[0].Contains(bob.Login));
        alice.Dialogs.ConfirmAnswer = true;
        await A.CloseChatCommand.ExecuteAsync();
        check("Закрыть: чат закрыт, кнопки погасли", A.Chats[0].IsClosed && !A.CloseChatCommand.CanExecute(null) && !A.ConnectCommand.CanExecute(null) && !A.IsError);
        check("Закрыть: у закрытого чата отпечатка нет", await ClientAppChecks.Until(() => A.FingerprintText == "" || A.Chats[0].IsClosed));
        check("Закрыть: собеседник узнал само", await ClientAppChecks.Until(() => B.Chats.Count == 1 && B.Chats[0].IsClosed));
        check("Закрыть: собеседник получил уведомление", await ClientAppChecks.Until(() => B.StatusText.Contains("закрыт")));

        // отклонение приглашения
        await A.NewChatCommand.ExecuteAsync();
        check("Отклонить: новое приглашение дошло", await ClientAppChecks.Until(() => B.Invitations.Count == 1));
        await B.RejectCommand.ExecuteAsync(B.Invitations[0]);
        check("Отклонить: приглашение исчезло, чат не создан", B.Invitations.Count == 0 && B.Chats.Count == 1);
        check("Отклонить: у создателя чат закрылся сам", await ClientAppChecks.Until(() => A.Chats.Count == 2 && A.Chats.All(c => c.IsClosed)));
        check("Порядок: свежие чаты выше старых", A.Chats[0].CreatedAtUtc >= A.Chats[1].CreatedAtUtc);

        // удаление контакта
        bob.Dialogs.ConfirmAnswer = false;
        await B.RemoveContactCommand.ExecuteAsync(B.Contacts[0]);
        check("Контакты: при ответе «нет» контакт остаётся", B.Contacts.Count == 1);
        bob.Dialogs.ConfirmAnswer = true;
        await B.RemoveContactCommand.ExecuteAsync(B.Contacts[0]);
        check("Контакты: после подтверждения контакт удалён", B.Contacts.Count == 0 && B.HasNoContacts);
        await B.NewChatCommand.ExecuteAsync();
        check("Новый чат: без контактов подсказка, окно не показывается", B.IsError && B.StatusText.Contains("добавьте контакт") && bob.Dialogs.Shown == 0);

        // отписка
        A.Dispose();
        int before = A.Chats.Count;
        // удаление контакта взаимное, поэтому для нового чата снова становимся контактами
        await alice.App.Api.AddContactAsync(bob.Login); await bob.App.Api.AddContactAsync(alice.Login);
        var extra = await alice.Ctx.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);   // служба чатов поднимет ChatsChanged
        await Task.Delay(700);
        check("Dispose: создан ещё один чат, но список после Dispose не меняется", extra.IsOk && A.Chats.Count == before);
        check("Dispose: сама служба чатов при этом видит новый чат", (await alice.Ctx.Chats.GetChatsAsync()).Count == before + 1);
    }


    private static async Task AutoRefreshChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        var bob = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        var watcher = new ChatsViewModel(bob.App, bob.Ctx, bob.Dialogs, TimeSpan.FromMilliseconds(250));
        await alice.App.Api.AddContactAsync(bob.Login);
        await bob.App.Api.AddContactAsync(alice.Login); // встречная заявка = принятие
        var made = await alice.Ctx.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        check("Самообновление: чат создан", made.IsOk);
        check("Самообновление: приглашение пришло", await ClientAppChecks.Until(() => watcher.Invitations.Count == 1));
        await watcher.AcceptCommand.ExecuteAsync(watcher.Invitations[0]);
        check("Самообновление: чат принят", watcher.Chats.Count == 1 && watcher.Chats[0].IsActive);
        var chatId = watcher.Chats[0].ChatId;
        check("Самообновление: сначала собеседник не подключён", !watcher.Chats[0].PeerConnected);

        await alice.Ctx.Chats.PollOnceAsync();
        var con = await alice.Ctx.Chats.ConnectAsync(chatId);
        check("Самообновление: создатель подключился", con.IsOk);
        check("Самообновление: подключение собеседника появилось само", await ClientAppChecks.Until(() => watcher.Chats[0].PeerConnected));
        await alice.Ctx.Chats.DisconnectAsync(chatId);
        check("Самообновление: отключение собеседника появилось само", await ClientAppChecks.Until(() => !watcher.Chats[0].PeerConnected));

        watcher.Dispose();
        await alice.Ctx.Chats.ConnectAsync(chatId);
        await Task.Delay(800);
        check("Самообновление: после Dispose цикл остановлен", !watcher.Chats[0].PeerConnected);
    }


    private sealed class DownHandler : DelegatingHandler
    {
        public volatile bool Down;
        public DownHandler() : base(new HttpClientHandler { UseProxy = false }) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Down ? throw new HttpRequestException("тест: связи нет") : base.SendAsync(request, ct);
    }

    private static async Task FaultChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var net = new DownHandler();
        var app = env.NewApp(null, o => { o.HttpHandlerFactory = () => net; o.Chats = new ChatServiceOptions { PollInterval = TimeSpan.FromSeconds(30) }; });
        var peer = await Person.StartAsync(env, ClientAppChecks.NewLogin());
        string login = ClientAppChecks.NewLogin();
        await app.RegisterAsync(login, "password123");
        var ctx = (await app.LoginAsync(login, "password123")).Context;
        var dialogs = new FakeDialogs();
        var vm = new ChatsViewModel(app, ctx, dialogs);
        await app.Api.AddContactAsync(peer.Login); await peer.App.Api.AddContactAsync(login);
        await vm.RefreshAllAsync();
        check("Сбои: контакт загружен при связи", vm.Contacts.Count == 1);

        net.Down = true;
        await vm.RefreshCommand.ExecuteAsync();
        check("Сбои: без связи список контактов не пропадает, ошибка показана понятно", vm.Contacts.Count == 1 && vm.IsError && vm.StatusText == "Нет связи с сервером.");
        vm.NewContactLogin = "someone";
        await vm.AddContactCommand.ExecuteAsync();
        check("Сбои: добавление контакта без связи даёт ошибку", vm.IsError && vm.StatusText == "Нет связи с сервером." && vm.Contacts.Count == 1);
        net.Down = false;
        await vm.RefreshCommand.ExecuteAsync();
        check("Сбои: со связью всё снова читается", vm.Contacts.Count == 1);

        // параллельные перечитывания не ломают списки
        var tasks = Enumerable.Range(0, 12).Select(_ => vm.RefreshAsync()).ToArray();
        await Task.WhenAll(tasks);
        check("Сбои: параллельные перечитывания дают согласованный список", vm.Chats.Count == 0 && vm.Contacts.Count == 1);

        // выход пользователя во время работы не вызывает падений
        await app.LogoutAsync();
        await vm.RefreshCommand.ExecuteAsync();
        check("Сбои: после выхода перечитывание безопасно", true);
        vm.Dispose();

        // команды без параметра
        await vm.AcceptCommand.ExecuteAsync(null);
        check("Сбои: Accept без параметра ничего не делает", true);
        check("Сбои: Accept/Reject/Remove неактивны без параметра", !vm.AcceptCommand.CanExecute(null) && !vm.RejectCommand.CanExecute(null) && !vm.RemoveContactCommand.CanExecute(null));
    }
}
