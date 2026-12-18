using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Presentation;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;
using Env = ClientAppChecks.Env;

public static class ClientConversationChecks
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);


    internal sealed class Tap : DelegatingHandler
    {
        public readonly ConcurrentQueue<(Guid ChatId, SendFragmentRequest Req)> Sent = new();
        public volatile bool Down;
        public volatile int DelayMs;

        public Tap() { InnerHandler = new HttpClientHandler { UseProxy = false }; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            if (request.Method != HttpMethod.Post || !path.EndsWith("/fragments", StringComparison.Ordinal))
                return await base.SendAsync(request, ct);

            if (Down) throw new HttpRequestException("тест: связи нет");
            string body = await request.Content.ReadAsStringAsync(ct);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (DelayMs > 0) await Task.Delay(DelayMs, ct);
            var response = await base.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                Guid chatId = Guid.Parse(parts[^2]);
                Sent.Enqueue((chatId, JsonSerializer.Deserialize<SendFragmentRequest>(body, Json)));
            }
            return response;
        }
    }

    internal sealed class Dialogs : IDialogService
    {
        public string OpenPath, SavePath;
        public readonly List<string> Suggested = new();
        public bool ConfirmAnswer = true;
        public string PickFileToOpen(string title = null) => OpenPath;
        public string PickFileToSave(string suggestedFileName, string title = null) { Suggested.Add(suggestedFileName); return SavePath; }
        public int ConfirmCalls; public string LastConfirm;
        public bool Confirm(string text, string title = null) { ConfirmCalls++; LastConfirm = text; return ConfirmAnswer; }
        public bool ShowDialog(object viewModel) => false;
    }

    internal sealed class Side
    {
        public string Login; public ClientApp App; public UserContext Ctx; public Dialogs Dlg = new(); public ChatsViewModel Vm; public Tap Net = new();
        public int Pumped;
        public Guid UserId => App.Session.UserId;

        public static async Task<Side> StartAsync(Env env, Action<MessagingOptions> tune = null)
        {
            var s = new Side { Login = ClientAppChecks.NewLogin() };
            s.App = env.NewApp(null, o =>
            {
                o.HttpHandlerFactory = () => s.Net;
                var m = new MessagingOptions
                {
                    MaxAttempts = 2, RetryBaseDelay = TimeSpan.FromMilliseconds(10), RetryMaxDelay = TimeSpan.FromMilliseconds(20),
                    Fragmentation = new FragmentationOptions { FragmentSize = 64 * 1024, MaxIncompleteMessages = 32 }
                };
                tune?.Invoke(m);
                o.Messaging = m;
            });
            await s.App.RegisterAsync(s.Login, "password123");
            s.Ctx = (await s.App.LoginAsync(s.Login, "password123")).Context;
            s.Vm = new ChatsViewModel(s.App, s.Ctx, s.Dlg);
            return s;
        }
    }

    internal sealed class Duo
    {
        public Side A, B; public Guid ChatId;
        public ConversationViewModel CA => A.Vm.Conversation;
        public ConversationViewModel CB => B.Vm.Conversation;

        public static async Task<Duo> CreateAsync(Env env, CipherAlgorithm alg, CipherMode mode, PaddingMode pad, Action<MessagingOptions> tuneAlice = null)
        {
            var d = new Duo { A = await Side.StartAsync(env, tuneAlice), B = await Side.StartAsync(env) };
            await d.A.App.Api.AddContactAsync(d.B.Login);
            await d.B.App.Api.AddContactAsync(d.A.Login); // встречная заявка = принятие
            var made = await d.A.Ctx.Chats.CreateChatAsync(d.B.Login, alg, mode, pad);
            d.ChatId = made.Value.ChatId;
            await ClientAppChecks.Until(() => d.B.Ctx.Chats.Invitations.Count == 1);
            await d.B.Ctx.Chats.AcceptAsync(d.ChatId);
            await d.A.Vm.RefreshAllAsync(); await d.B.Vm.RefreshAllAsync();
            await ClientAppChecks.Until(() => d.A.Vm.Chats.Count == 1 && d.A.Vm.Chats[0].IsActive && d.B.Vm.Chats.Count == 1 && d.B.Vm.Chats[0].IsActive);
            d.A.Vm.SelectedChat = d.A.Vm.Chats[0];
            d.B.Vm.SelectedChat = d.B.Vm.Chats[0];
            return d;
        }


        public async Task PumpAsync(int take = int.MaxValue, bool again = false)
        {
            var all = A.Net.Sent.ToArray();
            int from = again ? 0 : A.Pumped;
            int to = (int)Math.Min((long)all.Length, (long)from + take);
            for (int i = from; i < to; i++)
            {
                var (chat, r) = all[i];
                await B.Ctx.Receive.OnFragmentAsync(new IncomingFragment(chat, r.MessageId, A.UserId, r.Index, r.Total, r.Version, r.Iv, r.Delta, r.Payload));
            }
            if (!again) A.Pumped = to;
        }
    }

    internal static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "mcp-conv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    internal static string MakeFile(string dir, string name, int bytes, bool zeros = false)
    {
        string p = Path.Combine(dir, name);
        var data = new byte[bytes];
        if (!zeros) new Random(bytes).NextBytes(data);
        File.WriteAllBytes(p, data);
        return p;
    }

    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private static bool SameFile(string a, string b) => File.Exists(a) && File.Exists(b) && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

    internal static int EncFiles(Side s) => Directory.Exists(s.Ctx.Paths.TempRoot) ? Directory.GetFiles(s.Ctx.Paths.TempRoot, "*.enc").Length : 0;

    // запуск

    public static async Task RunAsync(Action<string, bool> check)
    {
        ItemChecks(check);
        await TextChecks(check);
        await FileChecks(check);
        await ErrorChecks(check);
        await CancelChecks(check);
        await ModeChecks(check);
        await ClosedAndSwitchChecks(check);
    }

    // элементы ленты

    private static void ItemChecks(Action<string, bool> check)
    {
        check("Размер: байты", FileSizes.Format(512) == "512 Б");
        check("Размер: килобайты", FileSizes.Format(100 * 1024).StartsWith("100") && FileSizes.Format(100 * 1024).EndsWith("КБ"));
        check("Размер: мегабайты", FileSizes.Format(5L * 1024 * 1024).EndsWith("МБ"));
        check("Размер: гигабайты", FileSizes.Format(3L * 1024 * 1024 * 1024).EndsWith("ГБ"));
        check("Размер: нет значения", FileSizes.Format(null) == "");

        var text = new MessageItem(Guid.NewGuid());
        text.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.Text, Text = "<b>привет</b>", SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Received }, null, false);
        check("Элемент: чужой текст показывается как есть", !text.IsMine && text.IsText && text.Text == "<b>привет</b>" && !text.ShowProgress && !text.CanSave && !text.IsFailed);
        check("Элемент: у текста нет карточки файла и картинки", !text.ShowFileCard && !text.HasImage && text.StatusText == "");

        var img = new MessageItem(Guid.NewGuid());
        img.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.File, FileName = "a.png", MimeType = "image/png", FileSize = 100, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Received, RelativePath = "x" }, "/tmp/a.png", true);
        check("Элемент: картинка показывается превью, карточки нет", img.IsImage && img.HasImage && img.ImagePath == "/tmp/a.png" && !img.ShowFileCard && img.CanSave);

        var big = new MessageItem(Guid.NewGuid());
        big.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.File, FileName = "huge.png", MimeType = "image/png", FileSize = MessageItem.MaxPreviewBytes + 1, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Received, RelativePath = "x" }, "/tmp/h.png", true);
        check("Элемент: слишком большая картинка остаётся карточкой файла", big.IsImage && !big.HasImage && big.ShowFileCard && big.CanSave);

        var noFile = new MessageItem(Guid.NewGuid());
        noFile.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.File, FileName = "a.png", MimeType = "image/png", FileSize = 100, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Received, RelativePath = "x" }, "/tmp/a.png", false);
        check("Элемент: файла на диске нет, сохранить нельзя, превью нет", !noFile.CanSave && !noFile.HasImage && noFile.ShowFileCard);

        var doc = new MessageItem(Guid.NewGuid());
        doc.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.File, FileName = "r.pdf", MimeType = "application/pdf", FileSize = 2048, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Received, RelativePath = "x" }, "/tmp/r.pdf", true);
        check("Элемент: обычный файл показывается карточкой", !doc.IsImage && !doc.HasImage && doc.ShowFileCard && doc.SizeText.Contains("КБ") && doc.FileName == "r.pdf");

        var recv = new MessageItem(Guid.NewGuid());
        recv.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.File, FileName = "r.pdf", SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Receiving }, null, false);
        check("Элемент: идёт приём, есть полоса и отмена, сохранить пока нельзя", recv.ShowProgress && recv.CanCancel && !recv.CanSave && recv.StatusText == "Приём…");
        recv.ApplyProgress(MessagePhase.Receiving, 0.5);
        check("Элемент: ход приёма попадает в полосу и подпись", recv.Progress == 0.5 && recv.ProgressText == "Приём 50 %");
        recv.ApplyProgress(MessagePhase.Decrypting, 2);
        check("Элемент: ход расшифровки, доля ограничена единицей", recv.Progress == 1 && recv.ProgressText == "Расшифровка 100 %");
        recv.ApplyProgress(MessagePhase.Uploading, 0.3);
        check("Элемент: чужие этапы полосу не трогают", recv.Progress == 1);
        recv.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.File, FileName = "r.pdf", SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Failed, Error = "Приём отменён." }, null, false);
        check("Элемент: приём отменён, полосы нет, ошибка видна", !recv.ShowProgress && !recv.CanCancel && recv.IsFailed && recv.StatusText == "Не получено" && recv.ErrorText == "Приём отменён.");

        var mine = new MessageItem(Guid.NewGuid());
        mine.Update(new LocalMessage { Direction = MessageDirection.Sent, Kind = MessageKind.Text, Text = "x", SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Failed, Error = "нет связи" }, null, false);
        check("Элемент: своё неотправленное помечено", mine.IsMine && mine.StatusText == "Не отправлено" && mine.IsFailed && !mine.CanCancel);
        mine.Update(new LocalMessage { Direction = MessageDirection.Sent, Kind = MessageKind.Text, Text = "x", SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Sending }, null, false);
        check("Элемент: своё отправляется, отмена через кнопку под полем ввода", mine.StatusText == "Отправляется…" && !mine.IsFailed && !mine.CanCancel && mine.ErrorText == "");
        var bad = new MessageItem(Guid.NewGuid());
        bad.Update(new LocalMessage { Direction = MessageDirection.Received, Kind = MessageKind.Text, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Undecryptable, Error = "ключ" }, null, false);
        check("Элемент: нерасшифрованное помечено", bad.IsFailed && bad.StatusText == "Не удалось расшифровать");
    }

    // текст

    private static async Task TextChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var d = await Duo.CreateAsync(env, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        var a = d.CA; var b = d.CB;
        check("Переписка: у выбранного чата есть окно переписки", a != null && b != null && a.PeerLogin == d.B.Login && b.PeerLogin == d.A.Login);
        check("Переписка: можно писать, лента пуста", a.CanWrite && !a.IsReadOnly && a.ReadOnlyText == "" && a.Items.Count == 0);
        check("Переписка: режим CBC требует IV, дельты нет", a.NeedsIv && !a.NeedsDelta && !a.HasIv);
        check("Кнопки: без текста шифровать и отправлять нельзя", !a.EncryptCommand.CanExecute(null) && !a.SendCommand.CanExecute(null));
        check("Кнопки: IV и выбор файла доступны, отмены не активны", a.GenerateIvCommand.CanExecute(null) && a.PickFileCommand.CanExecute(null) && !a.CancelEncryptCommand.CanExecute(null) && !a.CancelSendCommand.CanExecute(null));

        a.Text = "   ";
        check("Кнопки: из одних пробелов сообщение не составить", !a.EncryptCommand.CanExecute(null));
        a.Text = "Привет, Боб!";
        check("Кнопки: с текстом «Зашифровать» активна, «Отправить» ещё нет", a.EncryptCommand.CanExecute(null) && !a.SendCommand.CanExecute(null) && !a.IsPrepared);

        await a.EncryptCommand.ExecuteAsync();
        check("Шаг 1: сообщение зашифровано и ждёт кнопки «Отправить»", a.IsPrepared && a.PreparedText.Contains("Нажмите «Отправить»") && !a.IsError);
        check("Шаг 1: полоса шифрования дошла до конца, шифрование закончено", a.EncryptProgress == 1 && !a.IsEncrypting);
        check("Шаг 1: IV создан сам и показан (16 байт, 8 групп)", a.HasIv && a.IvText.Split(' ').Length == 8 && a.DeltaText == "");
        check("Шаг 1: «Отправить» стала активной", a.SendCommand.CanExecute(null));
        check("Шаг 1: ничего не ушло на сервер", d.A.Net.Sent.IsEmpty);
        check("Шаг 1: в ленте сообщения пока нет", a.Items.Count == 0);
        string firstIv = a.IvText;

        a.Text = "Привет, Боб!!";
        check("Правка текста после шифрования отменяет готовый шифртекст", !a.IsPrepared && !a.SendCommand.CanExecute(null));
        check("Правка текста не меняет IV, пока ничего не отправлено", a.IvText == firstIv);
        check("Временного файла шифртекста не осталось", EncFiles(d.A) == 0);

        await a.EncryptCommand.ExecuteAsync();
        await a.SendCommand.ExecuteAsync();
        check("Шаг 2: сообщение отправлено, поле очищено, сообщение об успехе", !a.IsError && a.StatusText == "Сообщение отправлено." && a.Text == "" && !a.IsPrepared);
        check("Шаг 2: полоса отправки дошла до конца, отправка закончена", a.SendProgress == 1 && !a.IsSending);
        check("Шаг 2: IV потрачен и очищен", a.IvText == "");
        check("Шаг 2: фрагмент ушёл на сервер", d.A.Net.Sent.Count >= 1);
        check("Шаг 2: в ленте появилось своё сообщение «Отправлено»",
            await ClientAppChecks.Until(() => a.Items.Count == 1 && a.Items[0].Status == MessageStatus.Sent) && a.Items[0].IsMine && a.Items[0].Text == "Привет, Боб!!" && a.Items[0].StatusText == "Отправлено");
        check("Шаг 2: временного файла шифртекста не осталось", EncFiles(d.A) == 0);

        // доставка Бобу
        check("Боб: до доставки лента пуста", b.Items.Count == 0);
        await d.PumpAsync();
        check("Боб: сообщение пришло и расшифровано", await ClientAppChecks.Until(() => b.Items.Count == 1 && b.Items[0].Status == MessageStatus.Received));
        check("Боб: текст сообщения верный, оно чужое", b.Items[0].Text == "Привет, Боб!!" && !b.Items[0].IsMine && b.Items[0].TimeText.Length >= 4);
        await d.PumpAsync(again: true);
        await Task.Delay(300);
        check("Боб: повторная доставка не создаёт дубликата", b.Items.Count == 1);

        // у второго сообщения новый IV
        a.Text = "второе";
        await a.EncryptCommand.ExecuteAsync();
        string secondIv = a.IvText;
        check("Второе сообщение получило другой IV", secondIv.Length > 0 && secondIv != firstIv);
        await a.SendCommand.ExecuteAsync();

        // ручной IV
        a.Text = "третье";
        a.GenerateIvCommand.Execute(null);
        string manual = a.IvText;
        check("Кнопка IV: значение создано и показано", manual.Length > 0 && manual != secondIv && !a.IsError);
        await a.EncryptCommand.ExecuteAsync();
        check("Кнопка IV: при шифровании IV не меняется", a.IvText == manual);
        a.GenerateIvCommand.Execute(null);
        check("Кнопка IV: новый IV отменяет готовый шифртекст", !a.IsPrepared && a.IvText != manual);
        manual = a.IvText;
        await a.EncryptCommand.ExecuteAsync();
        int before = d.A.Net.Sent.Count;
        await a.SendCommand.ExecuteAsync();
        var last = d.A.Net.Sent.Last().Req;
        check("Кнопка IV: на сервер ушёл именно показанный IV", Convert.ToHexString(last.Iv) == manual.Replace(" ", "") && d.A.Net.Sent.Count > before);
        await d.PumpAsync();
        check("Боб получил все три сообщения по порядку", await ClientAppChecks.Until(() => b.Items.Count == 3 && b.Items.All(i => i.Status == MessageStatus.Received))
            && b.Items[1].Text == "второе" && b.Items[2].Text == "третье");

        // переключение: недописанное сохраняется
        b.Text = "черновик";
        d.B.Vm.SelectedChat = null;
        check("Выбор снят: окна переписки нет", d.B.Vm.Conversation == null);
        d.B.Vm.SelectedChat = d.B.Vm.Chats[0];
        check("Выбор возвращён: то же окно, черновик на месте", ReferenceEquals(d.B.Vm.Conversation, b) && b.Text == "черновик");

        d.A.Vm.Dispose(); d.B.Vm.Dispose();
        check("Выход: окно переписки освобождено, команды не работают", !a.EncryptCommand.CanExecute(null));
    }

    // файлы и картинки

    private static async Task FileChecks(Action<string, bool> check)
    {
        string dir = TempDir();
        await using var env = await Env.StartAsync();
        var d = await Duo.CreateAsync(env, CipherAlgorithm.Twofish, CipherMode.CTR, PaddingMode.Iso10126);
        var a = d.CA; var b = d.CB;

        string doc = MakeFile(dir, "отчёт.bin", 300 * 1024 + 7);
        d.A.Dlg.OpenPath = null;
        a.PickFileCommand.Execute(null);
        check("Файл: отказ в диалоге ничего не меняет", !a.HasAttachment && a.IsTextEnabled);

        a.Text = "будет проигнорирован";
        d.A.Dlg.OpenPath = doc;
        a.PickFileCommand.Execute(null);
        check("Файл: выбран, показаны имя и размер", a.HasAttachment && a.AttachmentName == "отчёт.bin" && a.AttachmentSize.Contains("КБ"));
        check("Файл: пока выбран, текстовое поле недоступно, текст не потерян", !a.IsTextEnabled && a.Text == "будет проигнорирован");
        check("Файл: «Зашифровать» активна, убрать файл можно", a.EncryptCommand.CanExecute(null) && a.ClearAttachmentCommand.CanExecute(null));

        a.ClearAttachmentCommand.Execute(null);
        check("Файл: убран, поле снова доступно", !a.HasAttachment && a.IsTextEnabled && a.AttachmentName == "");
        await a.EncryptCommand.ExecuteAsync();
        check("Файл: текст зашифрован до выбора файла", a.IsPrepared);
        d.A.Dlg.OpenPath = doc;
        a.PickFileCommand.Execute(null);
        check("Файл: выбор файла отменяет ранее зашифрованный текст", !a.IsPrepared && a.HasAttachment);
        a.ClearAttachmentCommand.Execute(null);
        a.Text = "";
        check("Файл: без файла и текста шифровать нельзя", !a.EncryptCommand.CanExecute(null));

        a.PickFileCommand.Execute(null);
        await a.EncryptCommand.ExecuteAsync();
        check("Файл: зашифрован (несколько фрагментов)", a.IsPrepared && a.PreparedText.Contains("фрагментов: ") && !a.IsError);
        a.ClearAttachmentCommand.Execute(null);
        check("Файл: если убрать файл, шифртекст отменяется", !a.IsPrepared);
        a.PickFileCommand.Execute(null);
        await a.EncryptCommand.ExecuteAsync();
        await a.SendCommand.ExecuteAsync();
        check("Файл: отправлен, выбор очищен", !a.IsError && !a.HasAttachment && a.StatusText == "Сообщение отправлено.");
        check("Файл: ушло больше одного фрагмента", d.A.Net.Sent.Count > 1);
        check("Файл: у себя показан карточкой, сохранить можно",
            await ClientAppChecks.Until(() => a.Items.Count == 1 && a.Items[0].Status == MessageStatus.Sent && a.Items[0].CanSave) && a.Items[0].IsFile && a.Items[0].FileName == "отчёт.bin" && !a.Items[0].IsImage && a.Items[0].ShowFileCard);

        await d.PumpAsync();
        check("Боб: файл получен", await ClientAppChecks.Until(() => b.Items.Count == 1 && b.Items[0].Status == MessageStatus.Received && b.Items[0].CanSave));
        var item = b.Items[0];
        check("Боб: имя и размер файла показаны", item.IsFile && item.FileName == "отчёт.bin" && item.SizeText.Contains("КБ") && item.ShowFileCard && !item.HasImage);

        d.B.Dlg.SavePath = null;
        await b.SaveFileCommand.ExecuteAsync(item);
        check("Сохранение: отказ в диалоге не создаёт файлов и не даёт ошибки", !b.IsError && !b.StatusText.StartsWith("Файл сохранён"));
        string saved = Path.Combine(dir, "сохранённый.bin");
        d.B.Dlg.SavePath = saved;
        await b.SaveFileCommand.ExecuteAsync(item);
        check("Сохранение: файл записан, содержимое совпало с отправленным", !b.IsError && SameFile(saved, doc) && b.StatusText.StartsWith("Файл сохранён"));
        check("Сохранение: предложено безопасное имя", d.B.Dlg.Suggested.Count >= 1 && d.B.Dlg.Suggested[^1] == UserDataPaths.SafeFileName("отчёт.bin"));

        // имя файла от собеседника недоверенное
        Guid hostileId = Guid.NewGuid();
        string hostilePath = d.B.Ctx.Paths.FilePath(d.ChatId, hostileId, "evil.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(hostilePath)!);
        File.WriteAllBytes(hostilePath, new byte[] { 1, 2, 3 });
        await d.B.Ctx.Store.AddMessageAsync(new LocalMessage
        {
            MessageId = hostileId, ChatId = d.ChatId, Direction = MessageDirection.Received, Kind = MessageKind.File, SentAtUtc = DateTime.UtcNow,
            FileName = "..\\..\\evil:*?.exe", MimeType = "application/octet-stream", FileSize = 3, Status = MessageStatus.Received,
            RelativePath = d.B.Ctx.Paths.ToRelative(hostilePath)
        });
        await b.ReloadAsync();
        var hostile = b.Items.First(i => i.MessageId == hostileId);
        d.B.Dlg.SavePath = Path.Combine(dir, "из_чужого_имени.bin");
        await b.SaveFileCommand.ExecuteAsync(hostile);
        check("Чужое имя файла: в диалог попало только очищенное", d.B.Dlg.Suggested[^1] == "evil.exe" && SameFile(d.B.Dlg.SavePath, hostilePath));

        // сохранение поверх файла самой истории запрещено
        string history = d.B.Ctx.Paths.ToAbsolute((await d.B.Ctx.Store.GetMessageAsync(item.MessageId)).RelativePath);
        d.B.Dlg.SavePath = history;
        long lenBefore = new FileInfo(history).Length;
        await b.SaveFileCommand.ExecuteAsync(item);
        check("Сохранение: нельзя перезаписать файл истории", b.IsError && new FileInfo(history).Length == lenBefore && SameFile(history, doc));

        // недоступная папка
        d.B.Dlg.SavePath = Path.Combine(dir, "нет_такой_папки", "x.bin");
        await b.SaveFileCommand.ExecuteAsync(item);
        check("Сохранение: недоступное место даёт понятную ошибку без падения", b.IsError && b.StatusText.StartsWith("Не удалось сохранить файл"));

        // файл истории удалён с диска
        File.Delete(history);
        d.B.Dlg.SavePath = Path.Combine(dir, "ещё.bin");
        await b.SaveFileCommand.ExecuteAsync(item);
        check("Сохранение: файл истории пропал, понятная ошибка", b.IsError && b.StatusText.Contains("не найден") && !File.Exists(Path.Combine(dir, "ещё.bin")));
        await b.ReloadAsync();
        check("Сохранение: после перечитывания сохранять уже нельзя", !b.Items[0].CanSave);

        // картинка
        string png = Path.Combine(dir, "картинка.png");
        File.WriteAllBytes(png, Png);
        d.A.Dlg.OpenPath = png;
        a.PickFileCommand.Execute(null);
        await a.EncryptCommand.ExecuteAsync();
        await a.SendCommand.ExecuteAsync();
        await d.PumpAsync();
        check("Картинка: у отправителя показана превью", await ClientAppChecks.Until(() => a.Items.Count == 2 && a.Items[1].Status == MessageStatus.Sent) && a.Items[1].IsImage && a.Items[1].HasImage && !a.Items[1].ShowFileCard && File.Exists(a.Items[1].ImagePath));
        MessageItem bi = null;
        check("Картинка: у получателя тоже", await ClientAppChecks.Until(() => (bi = b.Items.FirstOrDefault(i => i.IsImage && i.Status == MessageStatus.Received)) != null) && bi.HasImage && File.Exists(bi.ImagePath) && SameFile(bi.ImagePath, png));
        check("Картинку можно и сохранить как файл", bi.CanSave);

        // не сохранённая картинка не открывается сама: просто путь, ничего не запускается
        check("Картинка: путь внутри папки пользователя", bi.ImagePath.StartsWith(d.B.Ctx.Paths.UserDir));

        d.A.Vm.Dispose(); d.B.Vm.Dispose();
        try { Directory.Delete(dir, true); } catch { }
    }



    private static async Task ErrorChecks(Action<string, bool> check)
    {
        string dir = TempDir();
        await using var env = await Env.StartAsync();
        var d = await Duo.CreateAsync(env, CipherAlgorithm.RC6, CipherMode.PCBC, PaddingMode.AnsiX923, m => m.Fragmentation = new FragmentationOptions { FragmentSize = 64 * 1024, MaxFragments = 16, MaxIncompleteMessages = 32 });
        var a = d.CA; var b = d.CB;

        // слишком большой файл (допустимо 1 МиБ)
        string big = MakeFile(dir, "большой.bin", 2 * 1024 * 1024, zeros: true);
        d.A.Dlg.OpenPath = big;
        a.PickFileCommand.Execute(null);
        await a.EncryptCommand.ExecuteAsync();
        check("Ошибка: слишком большой файл отклонён до шифрования", a.IsError && a.StatusText.Contains("Слишком большое") && !a.IsPrepared && !a.IsEncrypting);
        check("Ошибка: после неё всё работает, файл остался выбран", a.HasAttachment && a.EncryptCommand.CanExecute(null) && EncFiles(d.A) == 0);
        a.ClearAttachmentCommand.Execute(null);

        // файл исчез после выбора
        string gone = MakeFile(dir, "исчезнет.bin", 1000);
        d.A.Dlg.OpenPath = gone;
        a.PickFileCommand.Execute(null);
        File.Delete(gone);
        await a.EncryptCommand.ExecuteAsync();
        check("Ошибка: файл удалён после выбора, понятное сообщение без падения", a.IsError && a.StatusText.Contains("Файл не найден") && !a.IsPrepared);
        a.ClearAttachmentCommand.Execute(null);

        // несуществующий путь из диалога
        d.A.Dlg.OpenPath = Path.Combine(dir, "нет.bin");
        a.PickFileCommand.Execute(null);
        check("Ошибка: выбран несуществующий файл, вложение не создано", a.IsError && !a.HasAttachment);

        // потеря связи при отправке
        a.Text = "через обрыв";
        await a.EncryptCommand.ExecuteAsync();
        d.A.Net.Down = true;
        await a.SendCommand.ExecuteAsync();
        check("Ошибка: нет связи, понятное сообщение и подсказка повторить", a.IsError && a.StatusText.Contains("Нет связи с сервером.") && a.StatusText.Contains("ещё раз") && !a.IsSending);
        check("Ошибка: готовое сообщение сохранено для повтора", a.IsPrepared && a.SendCommand.CanExecute(null) && a.Text == "через обрыв");
        check("Ошибка: в ленте оно помечено «Не отправлено»", await ClientAppChecks.Until(() => a.Items.Count == 1 && a.Items[0].Status == MessageStatus.Failed) && a.Items[0].StatusText == "Не отправлено" && a.Items[0].ErrorText != "");
        d.A.Net.Down = false;
        await a.SendCommand.ExecuteAsync();
        check("Повтор: после восстановления связи отправлено без шифрования заново", !a.IsError && a.StatusText == "Сообщение отправлено." && !a.IsPrepared);
        check("Повтор: та же запись в ленте стала «Отправлено» (дубликата нет)", await ClientAppChecks.Until(() => a.Items.Count == 1 && a.Items[0].Status == MessageStatus.Sent));
        await d.PumpAsync(again: true);
        check("Повтор: Боб получил сообщение один раз", await ClientAppChecks.Until(() => b.Items.Count == 1 && b.Items[0].Status == MessageStatus.Received) && b.Items[0].Text == "через обрыв");

        // нет файла: Отправить без шифрования
        check("Ошибка: «Отправить» без шифрования недоступна", !a.SendCommand.CanExecute(null));
        await a.SendCommand.ExecuteAsync();
        check("Ошибка: принудительный вызов «Отправить» ничего не ломает", !a.IsSending && a.Items.Count == 1);

        d.A.Vm.Dispose(); d.B.Vm.Dispose();
        try { Directory.Delete(dir, true); } catch { }
    }

    // отмены и ход работы

    private static async Task CancelChecks(Action<string, bool> check)
    {
        string dir = TempDir();
        await using var env = await Env.StartAsync();
        var d = await Duo.CreateAsync(env, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        var a = d.CA; var b = d.CB;

        // отмена шифрования
        string large = MakeFile(dir, "крупный.bin", 24 * 1024 * 1024, zeros: true);
        d.A.Dlg.OpenPath = large;
        a.PickFileCommand.Execute(null);
        Task enc = a.EncryptCommand.ExecuteAsync();
        bool started = await ClientAppChecks.Until(() => a.IsEncrypting && a.EncryptProgress > 0);
        check("Шифрование: идёт, полоса растёт, доступна отмена и недоступно остальное",
            started && a.CancelEncryptCommand.CanExecute(null) && !a.EncryptCommand.CanExecute(null) && !a.IsTextEnabled && !a.PickFileCommand.CanExecute(null) && !a.ClearAttachmentCommand.CanExecute(null));
        a.CancelEncryptCommand.Execute(null);
        await enc;
        check("Шифрование: отменено, ничего не готово, сообщение пользователю", !a.IsPrepared && !a.IsEncrypting && a.StatusText == "Шифрование отменено." && !a.IsError);
        check("Шифрование: временный файл удалён", EncFiles(d.A) == 0);
        check("Шифрование: интерфейс снова доступен", a.EncryptCommand.CanExecute(null) && !a.CancelEncryptCommand.CanExecute(null) && a.PickFileCommand.CanExecute(null));
        a.ClearAttachmentCommand.Execute(null);

        // отмена отправки и повтор
        string mid = MakeFile(dir, "средний.bin", 1024 * 1024);
        d.A.Dlg.OpenPath = mid;
        a.PickFileCommand.Execute(null);
        await a.EncryptCommand.ExecuteAsync();
        check("Отправка: файл зашифрован", a.IsPrepared);
        d.A.Net.DelayMs = 250;
        Task send = a.SendCommand.ExecuteAsync();
        bool sending = await ClientAppChecks.Until(() => a.IsSending && a.SendProgress > 0);
        check("Отправка: идёт, полоса растёт, доступна отмена", sending && a.CancelSendCommand.CanExecute(null) && !a.SendCommand.CanExecute(null) && !a.EncryptCommand.CanExecute(null));
        a.CancelSendCommand.Execute(null);
        await send;
        d.A.Net.DelayMs = 0;
        check("Отправка: отменена, сообщение пользователю", !a.IsSending && a.StatusText.Contains("Отправка отменена") && !a.IsError);
        check("Отправка: готовое сообщение сохранено, можно повторить", a.IsPrepared && a.SendCommand.CanExecute(null));
        check("Отправка: в ленте «Не отправлено»", await ClientAppChecks.Until(() => a.Items.Count == 1 && a.Items[0].Status == MessageStatus.Failed) && a.Items[0].ErrorText.Contains("отменена"));
        int partial = d.A.Net.Sent.Count;
        await a.SendCommand.ExecuteAsync();
        check("Повтор после отмены: отправлено, та же запись «Отправлено»", !a.IsError && await ClientAppChecks.Until(() => a.Items.Count == 1 && a.Items[0].Status == MessageStatus.Sent));
        await d.PumpAsync(again: true);
        check("Повтор после отмены: Боб получил файл один раз и целым",
            await ClientAppChecks.Until(() => b.Items.Count == 1 && b.Items[0].Status == MessageStatus.Received && b.Items[0].CanSave));
        string got = Path.Combine(dir, "полученный.bin");
        d.B.Dlg.SavePath = got;
        await b.SaveFileCommand.ExecuteAsync(b.Items[0]);
        check("Повтор после отмены: содержимое файла совпало", SameFile(got, mid) && partial >= 0);

        // приём: частичная доставка, ход и отмена
        string recvFile = MakeFile(dir, "для_приёма.bin", 1024 * 1024 + 5);
        d.A.Dlg.OpenPath = recvFile;
        a.PickFileCommand.Execute(null);
        await a.EncryptCommand.ExecuteAsync();
        await a.SendCommand.ExecuteAsync();
        var frags = d.A.Net.Sent.ToArray();
        var lastMsg = frags[^1].Req.MessageId;
        var ofLast = frags.Where(x => x.Req.MessageId == lastMsg).ToArray();
        check("Приём: у файла несколько фрагментов", ofLast.Length > 4);
        for (int i = 0; i < 4; i++)
        {
            var (chat, r) = ofLast[i];
            await d.B.Ctx.Receive.OnFragmentAsync(new IncomingFragment(chat, r.MessageId, d.A.UserId, r.Index, r.Total, r.Version, r.Iv, r.Delta, r.Payload));
        }
        MessageItem incoming = null;
        check("Приём: в ленте появилась запись «идёт приём»", await ClientAppChecks.Until(() => (incoming = b.Items.FirstOrDefault(i => i.Status == MessageStatus.Receiving)) != null));
        check("Приём: есть полоса, подпись и кнопка отмены, сохранить пока нельзя", incoming.ShowProgress && incoming.CanCancel && !incoming.CanSave && incoming.StatusText == "Приём…");
        check("Приём: ход виден (доля больше нуля)", await ClientAppChecks.Until(() => incoming.Progress > 0 && incoming.ProgressText.StartsWith("Приём")));
        await b.CancelReceiveCommand.ExecuteAsync(incoming);
        check("Приём: отменён, запись «Не получено» с причиной", await ClientAppChecks.Until(() => incoming.Status == MessageStatus.Failed) && incoming.IsFailed && incoming.ErrorText.Contains("отменён") && !incoming.ShowProgress && !incoming.CanCancel);
        check("Приём: сообщение пользователю", b.StatusText == "Приём отменён." && !b.IsError);
        for (int i = 4; i < ofLast.Length; i++)
        {
            var (chat, r) = ofLast[i];
            await d.B.Ctx.Receive.OnFragmentAsync(new IncomingFragment(chat, r.MessageId, d.A.UserId, r.Index, r.Total, r.Version, r.Iv, r.Delta, r.Payload));
        }
        await Task.Delay(400);
        check("Приём: поздние фрагменты отменённого сообщения отброшены", b.Items.First(i => i.MessageId == incoming.MessageId).Status == MessageStatus.Failed);

        a.Text = "готово, но не отправлено";
        await a.EncryptCommand.ExecuteAsync();
        check("Выход: перед ним есть готовое сообщение и временный файл", a.IsPrepared && EncFiles(d.A) == 1);
        d.A.Vm.Dispose(); d.B.Vm.Dispose();
        check("Выход при готовом сообщении: временные файлы убраны", EncFiles(d.A) == 0);
        try { Directory.Delete(dir, true); } catch { }
    }

    // режимы

    private static async Task ModeChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();

        var ecb = await Duo.CreateAsync(env, CipherAlgorithm.RC6, CipherMode.ECB, PaddingMode.Zeros);
        var e = ecb.CA;
        check("ECB: IV и дельта не нужны, кнопка IV недоступна", !e.NeedsIv && !e.NeedsDelta && !e.GenerateIvCommand.CanExecute(null));
        e.Text = "ecb";
        await e.EncryptCommand.ExecuteAsync();
        check("ECB: шифруется без IV, поля IV пусты", e.IsPrepared && e.IvText == "" && e.DeltaText == "");
        await e.SendCommand.ExecuteAsync();
        await ecb.PumpAsync();
        check("ECB: сообщение дошло", await ClientAppChecks.Until(() => ecb.CB.Items.Count == 1 && ecb.CB.Items[0].Text == "ecb"));
        ecb.A.Vm.Dispose(); ecb.B.Vm.Dispose();

        var rd = await Duo.CreateAsync(env, CipherAlgorithm.Twofish, CipherMode.RandomDelta, PaddingMode.Iso10126);
        var r = rd.CA;
        check("RandomDelta: нужны и IV, и дельта", r.NeedsIv && r.NeedsDelta);
        r.GenerateIvCommand.Execute(null);
        check("RandomDelta: показаны IV и дельта (по 16 байт)", r.IvText.Split(' ').Length == 8 && r.DeltaText.Split(' ').Length == 8);
        string iv = r.IvText, delta = r.DeltaText;
        r.Text = "дельта";
        await r.EncryptCommand.ExecuteAsync();
        check("RandomDelta: при шифровании значения не изменились", r.IvText == iv && r.DeltaText == delta && r.IsPrepared);
        await r.SendCommand.ExecuteAsync();
        check("RandomDelta: после отправки оба значения очищены", r.IvText == "" && r.DeltaText == "");
        var sent = rd.A.Net.Sent.Last().Req;
        check("RandomDelta: на сервер ушли показанные IV и дельта", Convert.ToHexString(sent.Iv) == iv.Replace(" ", "") && Convert.ToHexString(sent.Delta) == delta.Replace(" ", ""));
        await rd.PumpAsync();
        check("RandomDelta: сообщение дошло и расшифровано", await ClientAppChecks.Until(() => rd.CB.Items.Count == 1 && rd.CB.Items[0].Text == "дельта"));
        rd.A.Vm.Dispose(); rd.B.Vm.Dispose();
    }

    // закрытый чат и переключение

    private static async Task ClosedAndSwitchChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var d = await Duo.CreateAsync(env, CipherAlgorithm.RC6, CipherMode.CFB, PaddingMode.PKCS7);
        var a = d.CA; var b = d.CB;

        a.Text = "до закрытия";
        await a.EncryptCommand.ExecuteAsync();
        await a.SendCommand.ExecuteAsync();
        await d.PumpAsync();
        await ClientAppChecks.Until(() => b.Items.Count == 1 && b.Items[0].Status == MessageStatus.Received);

        // второй чат, ещё не принятый
        var second = await d.A.Ctx.Chats.CreateChatAsync(d.B.Login, CipherAlgorithm.Twofish, CipherMode.OFB, PaddingMode.PKCS7);
        check("Переключение: второй чат создан", second.IsOk && await ClientAppChecks.Until(() => d.A.Vm.Chats.Count == 2));
        var pending = d.A.Vm.Chats.First(c => c.ChatId == second.Value.ChatId);
        d.A.Vm.SelectedChat = pending;
        var cp = d.A.Vm.Conversation;
        check("Переключение: в неактивном чате писать нельзя, причина объяснена", !ReferenceEquals(cp, a) && cp.IsReadOnly && cp.ReadOnlyText.Contains("не активен") && !cp.EncryptCommand.CanExecute(null));
        cp.Text = "нельзя";
        check("Переключение: даже с текстом шифровать нельзя", !cp.EncryptCommand.CanExecute(null));
        d.A.Vm.SelectedChat = d.A.Vm.Chats.First(c => c.ChatId == d.ChatId);
        check("Переключение: возврат к первому чату даёт то же окно", ReferenceEquals(d.A.Vm.Conversation, a) && a.Items.Count == 1);

        // закрытие: подготовленное сбрасывается, история остаётся
        a.Text = "не успею";
        await a.EncryptCommand.ExecuteAsync();
        check("Закрытие: перед ним сообщение готово", a.IsPrepared);
        await d.A.Ctx.Chats.CloseAsync(d.ChatId);
        check("Закрытие: писать больше нельзя, причина объяснена",
            await ClientAppChecks.Until(() => a.IsReadOnly && a.ReadOnlyText.Contains("закрыт")) && !a.CanWrite);
        check("Закрытие: готовое к отправке сброшено, кнопки отключены", !a.IsPrepared && !a.SendCommand.CanExecute(null) && !a.EncryptCommand.CanExecute(null) && !a.PickFileCommand.CanExecute(null) && !a.GenerateIvCommand.CanExecute(null));
        check("Закрытие: временный файл убран", EncFiles(d.A) == 0);
        check("Закрытие: история осталась", a.Items.Count == 1 && a.Items[0].Text == "до закрытия");
        check("Закрытие: у закрытого чата отпечаток скрыт", await ClientAppChecks.Until(() => d.A.Vm.SelectedChat.IsClosed) && d.A.Vm.FingerprintText == "");
        check("Закрытие: у собеседника тоже, история на месте", await ClientAppChecks.Until(() => b.IsReadOnly) && b.Items.Count == 1 && b.Items[0].Text == "до закрытия");

        d.A.Vm.Dispose(); d.B.Vm.Dispose();
    }
}
