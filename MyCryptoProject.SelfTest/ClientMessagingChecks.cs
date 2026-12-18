using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Messaging;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.InMemory;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

public static class ClientMessagingChecks
{
    private const int FastIterations = 1000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);


    /// <summary>«Сервер» Алисы: принимает фрагменты, запоминает их; поведение можно подменить.</summary>
    private sealed class FakeNet : HttpMessageHandler
    {
        public readonly ConcurrentQueue<SendFragmentRequest> Accepted = new();
        public int Calls;
        public int InFlight, MaxInFlight;
        public TimeSpan Delay = TimeSpan.Zero;
        /// <summary>(номер вызова с 1, запрос) -> null: принять; иначе ответить этим кодом/текстом.</summary>
        public Func<int, SendFragmentRequest, (HttpStatusCode Status, string Code)?> Fail;
        /// <summary>Принять фрагмент, но ответ «потерять» (обрыв после приёма).</summary>
        public Func<int, SendFragmentRequest, bool> LoseResponse;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = await request.Content.ReadAsStringAsync(ct);
            var req = JsonSerializer.Deserialize<SendFragmentRequest>(body, Json);
            int call = Interlocked.Increment(ref Calls);
            int now = Interlocked.Increment(ref InFlight);
            int seen;
            while ((seen = Volatile.Read(ref MaxInFlight)) < now && Interlocked.CompareExchange(ref MaxInFlight, now, seen) != seen) { }
            try
            {
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
                var f = Fail?.Invoke(call, req);
                if (f != null)
                    return new HttpResponseMessage(f.Value.Status)
                    { Content = new StringContent(JsonSerializer.Serialize(new { code = f.Value.Code, message = "тест: " + f.Value.Code }, Json), Encoding.UTF8, "application/json") };
                Accepted.Enqueue(req);
                if (LoseResponse != null && LoseResponse(call, req)) throw new HttpRequestException("тест: обрыв после приёма");
                var ok = new FragmentAccepted(Guid.Empty, req.MessageId, req.Index);
                return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent(JsonSerializer.Serialize(ok, Json), Encoding.UTF8, "application/json") };
            }
            finally { Interlocked.Decrement(ref InFlight); }
        }
    }

    /// <summary>Два участника с общим ключом чата, у каждого своя папка и своё хранилище.</summary>
    private sealed class Pair : IAsyncDisposable
    {
        public Guid ChatId = Guid.NewGuid(), AliceId = Guid.NewGuid(), BobId = Guid.NewGuid();
        public string Root = Path.Combine(Path.GetTempPath(), "mcp-msg-" + Guid.NewGuid().ToString("N"));
        public InMemoryLocalStore AStore = new(), BStore = new();
        public KeyStore AKeys, BKeys;
        public UserDataPaths APaths, BPaths;
        public FakeNet Net = new();
        public AppSession ASession = new();
        public ApiClient AApi;
        public MessagingOptions Opt;
        public SendPipeline Send;
        public ReceivePipeline Recv;
        public CipherAlgorithm Algorithm;
        public CipherMode Mode;
        public PaddingMode Padding;

        public static async Task<Pair> CreateAsync(CipherAlgorithm alg = CipherAlgorithm.RC6, CipherMode mode = CipherMode.CBC,
            PaddingMode pad = PaddingMode.PKCS7, Action<MessagingOptions> tune = null, bool startReceive = true)
        {
            var p = new Pair { Algorithm = alg, Mode = mode, Padding = pad };
            p.Opt = new MessagingOptions
            {
                Fragmentation = new FragmentationOptions { FragmentSize = 1000, MaxFragments = 4000, MaxIncompleteMessages = 32 },
                RetryBaseDelay = TimeSpan.FromMilliseconds(1), RetryMaxDelay = TimeSpan.FromMilliseconds(5),
                QueueFullWait = TimeSpan.FromMilliseconds(60), QueueFullPollInterval = TimeSpan.FromMilliseconds(10)
            };
            tune?.Invoke(p.Opt);
            p.APaths = new UserDataPaths(Path.Combine(p.Root, "a"), p.AliceId); p.APaths.EnsureCreated();
            p.BPaths = new UserDataPaths(Path.Combine(p.Root, "b"), p.BobId); p.BPaths.EnsureCreated();
            p.AKeys = await KeyStore.OpenAsync(p.AStore, "alice-password", FastIterations);
            p.BKeys = await KeyStore.OpenAsync(p.BStore, "bob-password", FastIterations);
            var aa = new ChatKeyAgreement(p.AStore, p.AKeys);
            var ba = new ChatKeyAgreement(p.BStore, p.BKeys);

            var hs = ChatKeyAgreement.StartInitiator();
            byte[] A = (byte[])hs.PublicKey.Clone();
            await aa.SaveInitiatorChatAsync(Row(p.ChatId, p.BobId, "bob_m", LocalChatRole.Initiator, alg, mode, pad), hs);
            var inv = ChatKeyAgreement.AcceptInvitation(p.ChatId, alg, ChatConstants.DhGroupModp2048, A);
            byte[] B = (byte[])inv.PublicKey.Clone();
            await ba.SaveInviteeChatAsync(Row(p.ChatId, p.AliceId, "alice_m", LocalChatRole.Invitee, alg, mode, pad), inv, A);
            await aa.CompleteInitiatorAsync(p.ChatId, B);

            p.ASession.Start(new AuthResponse(p.AliceId, "alice_m", "tok", DateTime.UtcNow.AddHours(1)));
            p.AApi = new ApiClient(new HttpClient(p.Net) { BaseAddress = new Uri("http://test.local/") }, p.ASession);
            p.Send = new SendPipeline(p.AStore, p.AKeys, p.AApi, p.APaths, p.Opt);
            p.Recv = new ReceivePipeline(p.BStore, p.BKeys, p.BPaths, p.Opt);
            if (startReceive) await p.Recv.StartAsync();
            return p;
        }

        private static LocalChat Row(Guid chatId, Guid peer, string login, LocalChatRole role, CipherAlgorithm alg, CipherMode mode, PaddingMode pad) => new()
        {
            ChatId = chatId, PeerId = peer, PeerLogin = login, Role = role, Algorithm = alg, Mode = mode, Padding = pad,
            State = LocalChatState.Pending, MyPublicKey = new byte[256], CreatedAtUtc = DateTime.UtcNow
        };

        public IncomingFragment Incoming(SendFragmentRequest r, Guid? chatId = null, Guid? sender = null) =>
            new(chatId ?? ChatId, r.MessageId, sender ?? AliceId, r.Index, r.Total, r.Version, r.Iv, r.Delta, r.Payload);

        /// <summary>Передать Бобу всё, что «сервер» принял от Алисы; возвращает то, что передано.</summary>
        public async Task<List<SendFragmentRequest>> DeliverAllAsync()
        {
            var list = new List<SendFragmentRequest>();
            while (Net.Accepted.TryDequeue(out var r))
            {
                list.Add(r);
                await Recv.OnFragmentAsync(Incoming(r));
            }
            return list;
        }

        public async Task<LocalMessage> WaitFinalAsync(Guid messageId, int seconds = 30)
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end)
            {
                var m = await BStore.GetMessageAsync(messageId);
                if (m != null && m.Status != MessageStatus.Receiving && m.Status != MessageStatus.Decrypting) return m;
                await Task.Delay(10);
            }
            return await BStore.GetMessageAsync(messageId);
        }

        public async ValueTask DisposeAsync()
        {
            try { await Recv.DisposeAsync(); } catch { }
            AKeys.Dispose(); BKeys.Dispose();
            for (int i = 0; i < 5; i++)
            {
                try { if (Directory.Exists(Root)) Directory.Delete(Root, true); return; }
                catch { await Task.Delay(100); }
            }
        }
    }

    private static string TempFile(Pair p, string name, byte[] data)
    {
        string dir = Path.Combine(p.Root, "src");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static Task<int> Close(KeyStore keys, Guid chatId) => keys.CloseChatAsync(chatId, DateTime.UtcNow, "тест");

    /// <summary>Очистка идёт сразу после записи итога в историю, поэтому «файлов нет» проверяем с короткими ожиданиями.</summary>
    private static async Task<bool> Eventually(Func<bool> condition, int milliseconds = 3000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition()) { if (DateTime.UtcNow > end) return false; await Task.Delay(10); }
        return true;
    }

    private static byte[] Rand(int n) => RandomNumberGenerator.GetBytes(n);

    private static bool FilesInside(string dir, string pattern) => Directory.Exists(dir) && Directory.GetFiles(dir, pattern, SearchOption.AllDirectories).Length > 0;

    private sealed class ListProgress : IProgress<MessageProgress>
    {
        public readonly ConcurrentQueue<MessageProgress> Items = new();
        public void Report(MessageProgress v) => Items.Enqueue(v);
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        async Task Guard(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex)
            {
                string text = ex.GetType().Name + ": " + ex.Message;
                for (Exception inner = ex.InnerException; inner != null; inner = inner.InnerException)
                    text += " | inner " + inner.GetType().Name + ": " + inner.Message;
                check("messaging checks section '" + name + "' threw " + text, false);
            }
        }

        await Guard("full circle: algorithms, modes, paddings", () => CircleChecks(check));
        await Guard("sizes and boundaries", () => SizeChecks(check));
        await Guard("delivery order and duplicates", () => OrderChecks(check));
        await Guard("send errors and retries", () => SendErrorChecks(check));
        await Guard("preflight", () => PreflightChecks(check));
        await Guard("cancellation", () => CancelChecks(check));
        await Guard("receive rules", () => ReceiveRuleChecks(check));
        await Guard("bad data", () => BadDataChecks(check));
        await Guard("restart and recovery", () => RecoveryChecks(check));
        await Guard("chat closed", () => CloseChecks(check));
        await Guard("progress and concurrency", () => ProgressChecks(check));
        await Guard("real server", () => RealServerChecks(check));
    }

    // ------------------------------------------------------------------
    // 1. Полный круг
    // ------------------------------------------------------------------
    private static async Task CircleChecks(Action<string, bool> check)
    {
        foreach (var alg in new[] { CipherAlgorithm.RC6, CipherAlgorithm.Twofish })
        foreach (var mode in Enum.GetValues<CipherMode>())
        foreach (var pad in Enum.GetValues<PaddingMode>())
        {
            string tag = $"circle[{alg}/{mode}/{pad}]";
            await using var p = await Pair.CreateAsync(alg, mode, pad);

            string text = "Привет, Боб! Проверка 😀 " + new string('ж', 700);   // несколько фрагментов по 1000 байт
            var prep = await p.Send.PrepareTextAsync(p.ChatId, text);
            check($"{tag}: text is prepared", prep.IsOk && prep.Message.FragmentCount >= 2);
            var res = await p.Send.SendAsync(prep.Message);
            check($"{tag}: text is sent", res.IsOk);
            var sentRow = await p.AStore.GetMessageAsync(prep.Message.MessageId);
            check($"{tag}: the sender's history has a 'Sent' text row", sentRow.Status == MessageStatus.Sent && sentRow.Text == text && sentRow.Direction == MessageDirection.Sent);
            await p.DeliverAllAsync();
            var got = await p.WaitFinalAsync(prep.Message.MessageId);
            check($"{tag}: the receiver got exactly the same text", got.Status == MessageStatus.Received && got.Kind == MessageKind.Text && got.Text == text && got.Direction == MessageDirection.Received);
            check($"{tag}: the time comes from the message header", Math.Abs((got.SentAtUtc - prep.Message.SentAtUtc).TotalSeconds) < 1);
            prep.Message.Dispose();

            byte[] data = Rand(2345);
            string src = TempFile(p, "фото.png", data);
            var fp = await p.Send.PrepareFileAsync(p.ChatId, src);
            var fr = await p.Send.SendAsync(fp.Message);
            check($"{tag}: a file is sent", fp.IsOk && fr.IsOk);
            await p.DeliverAllAsync();
            var fgot = await p.WaitFinalAsync(fp.Message.MessageId);
            check($"{tag}: the received file row is complete", fgot.Status == MessageStatus.Received && fgot.Kind == MessageKind.File && fgot.FileName == "фото.png" && fgot.MimeType == "image/png" && fgot.FileSize == data.Length);
            byte[] back = fgot.RelativePath == null ? null : File.ReadAllBytes(p.BPaths.ToAbsolute(fgot.RelativePath));
            check($"{tag}: the received file is byte-for-byte the same", back != null && back.AsSpan().SequenceEqual(data));
            var fsent = await p.AStore.GetMessageAsync(fp.Message.MessageId);
            check($"{tag}: the sender keeps a copy of the file in history", fsent.RelativePath != null && File.ReadAllBytes(p.APaths.ToAbsolute(fsent.RelativePath)).AsSpan().SequenceEqual(data));
            fp.Message.Dispose();

            bool clean = await Eventually(() => !FilesInside(p.APaths.TempRoot, "*") && !FilesInside(p.BPaths.TempRoot, "*") &&
                                                !Directory.GetDirectories(p.BPaths.IncomingDir(p.ChatId)).Any());
            check($"{tag}: no ciphertext or temporary files are left behind", clean);
        }
    }

    // ------------------------------------------------------------------
    // 2. Размеры
    // ------------------------------------------------------------------
    private static async Task SizeChecks(Action<string, bool> check)
    {
        await using var p = await Pair.CreateAsync(tune: o => o.Fragmentation.FragmentSize = 256);
        bool all = true; string bad = "";
        var sizes = new List<int> { 0, 1, 2, 15, 16, 17 };
        foreach (int k in new[] { 1, 2, 3 }) foreach (int d in new[] { -2, -1, 0, 1, 2 }) sizes.Add(256 * k + d - 40);   // у границ фрагментов, с учётом заголовка
        sizes.Add(256 * 40);
        var ids = new List<(Guid, string)>();
        foreach (int n in sizes.Where(x => x >= 0).Distinct())
        {
            string text = new string('q', n);
            var prep = await p.Send.PrepareTextAsync(p.ChatId, text);
            var res = await p.Send.SendAsync(prep.Message);
            if (!res.IsOk) { all = false; bad += $" send({n})"; }
            ids.Add((prep.Message.MessageId, text));
            prep.Message.Dispose();
        }
        await p.DeliverAllAsync();
        foreach (var (id, text) in ids)
        {
            var got = await p.WaitFinalAsync(id);
            if (got == null || got.Status != MessageStatus.Received || got.Text != text) { all = false; bad += $" recv({text.Length})"; }
        }
        check("sizes: every size from empty to many fragments arrives intact" + bad, all);

        byte[] empty = Array.Empty<byte>();
        var ef = await p.Send.PrepareFileAsync(p.ChatId, TempFile(p, "empty.bin", empty));
        check("sizes: an empty file is prepared and sent", ef.IsOk && (await p.Send.SendAsync(ef.Message)).IsOk);
        await p.DeliverAllAsync();
        var eg = await p.WaitFinalAsync(ef.Message.MessageId);
        check("sizes: an empty file arrives as an empty file", eg.Status == MessageStatus.Received && eg.FileSize == 0 && File.Exists(p.BPaths.ToAbsolute(eg.RelativePath)) && new FileInfo(p.BPaths.ToAbsolute(eg.RelativePath)).Length == 0);

        byte[] big = Rand(300_000);
        var bf = await p.Send.PrepareFileAsync(p.ChatId, TempFile(p, "big.dat", big));
        check("sizes: a larger file is cut into many fragments", bf.IsOk && bf.Message.FragmentCount > 1000);
        check("sizes: and is sent", (await p.Send.SendAsync(bf.Message)).IsOk);
        await p.DeliverAllAsync();
        var bg = await p.WaitFinalAsync(bf.Message.MessageId);
        check("sizes: and arrives intact", bg.Status == MessageStatus.Received && File.ReadAllBytes(p.BPaths.ToAbsolute(bg.RelativePath)).AsSpan().SequenceEqual(big));
        ef.Message.Dispose(); bf.Message.Dispose();
    }

    // ------------------------------------------------------------------
    // 3. Порядок и дубликаты
    // ------------------------------------------------------------------
    private static async Task OrderChecks(Action<string, bool> check)
    {
        await using var p = await Pair.CreateAsync();
        string t1 = new string('a', 5000), t2 = new string('b', 4000), t3 = "короткое";
        var ids = new List<Guid>();
        foreach (string t in new[] { t1, t2, t3 })
        {
            var prep = await p.Send.PrepareTextAsync(p.ChatId, t);
            await p.Send.SendAsync(prep.Message);
            ids.Add(prep.Message.MessageId);
            prep.Message.Dispose();
        }
        var frags = new List<SendFragmentRequest>(p.Net.Accepted);
        var rnd = new Random(7);
        var shuffled = frags.Concat(frags.Take(frags.Count / 2)).OrderBy(_ => rnd.Next()).ToList();   // вперемешку и с повторами
        var outcomes = new List<FragmentOutcome>();
        foreach (var f in shuffled) outcomes.Add(await p.Recv.OnFragmentAsync(p.Incoming(f)));
        check("order: every fragment, including duplicates, is acknowledged", outcomes.All(o => o == FragmentOutcome.Ack));
        var got = new List<LocalMessage>();
        foreach (var id in ids) got.Add(await p.WaitFinalAsync(id));
        check("order: shuffled and duplicated fragments of three messages assemble correctly",
            got[0].Text == t1 && got[1].Text == t2 && got[2].Text == t3 && got.All(g => g.Status == MessageStatus.Received));
        var all = await p.BStore.GetMessagesAsync(p.ChatId);
        check("order: each message appears in the history exactly once", all.Count == 3);

        // запоздалый повтор уже полученного сообщения
        int before = (await p.BStore.GetMessagesAsync(p.ChatId)).Count;
        var late = await p.Recv.OnFragmentAsync(p.Incoming(frags[0]));
        await Task.Delay(100);
        var after = await p.BStore.GetMessagesAsync(p.ChatId);
        check("order: a late duplicate of a finished message is acknowledged and ignored", late == FragmentOutcome.Ack && after.Count == before && after.All(m => m.Status == MessageStatus.Received));

        // то же после перезапуска: сборщик уже не помнит завершённые, помнит только история
        await p.Recv.DisposeAsync();
        var recv2 = new ReceivePipeline(p.BStore, p.BKeys, p.BPaths, p.Opt);
        await recv2.StartAsync();
        var again = await recv2.OnFragmentAsync(p.Incoming(frags[0]));
        await Task.Delay(100);
        check("order: after a restart a repeated fragment of a finished message does not bring it back",
            again == FragmentOutcome.Ack && (await p.BStore.GetMessageAsync(frags[0].MessageId)).Status == MessageStatus.Received
            && !Directory.Exists(Path.Combine(p.BPaths.IncomingDir(p.ChatId), frags[0].MessageId.ToString("N"))));
        await recv2.DisposeAsync();
    }

    // ------------------------------------------------------------------
    // 4. Ошибки отправки
    // ------------------------------------------------------------------
    private static async Task SendErrorChecks(Action<string, bool> check)
    {
        // временный сбой: два раза «сеть», потом норма
        await using (var p = await Pair.CreateAsync())
        {
            p.Net.Fail = (call, r) => call <= 2 ? (HttpStatusCode.ServiceUnavailable, "unavailable") : null;
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('x', 3000));
            var res = await p.Send.SendAsync(prep.Message);
            check("errors: temporary 503 is retried and the message is sent", res.IsOk && p.Net.Accepted.Count == prep.Message.FragmentCount);
            check("errors: the retried send is a 'Sent' row", (await p.AStore.GetMessageAsync(prep.Message.MessageId)).Status == MessageStatus.Sent);
            prep.Message.Dispose();
        }
        // постоянный сбой: Failed и повторная отправка без повторного шифрования
        await using (var p = await Pair.CreateAsync(tune: o => { o.MaxAttempts = 3; o.UploadParallelism = 1; }))
        {
            bool down = true;
            p.Net.Fail = (call, r) => down ? (HttpStatusCode.ServiceUnavailable, "unavailable") : null;
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('y', 3000));
            var res = await p.Send.SendAsync(prep.Message);
            var row = await p.AStore.GetMessageAsync(prep.Message.MessageId);
            check("errors: a persistent outage fails after MaxAttempts", !res.IsOk && res.ErrorCode == "unavailable" && p.Net.Calls == 3);
            check("errors: the row becomes 'Failed' with a readable reason", row.Status == MessageStatus.Failed && !string.IsNullOrWhiteSpace(row.Error));
            down = false;
            p.Net.Calls = 0;
            var again = await p.Send.SendAsync(prep.Message);
            var row2 = await p.AStore.GetMessageAsync(prep.Message.MessageId);
            check("errors: the same prepared message can be sent again without re-encrypting", again.IsOk && row2.Status == MessageStatus.Sent && row2.Error == null);
            check("errors: the retry reuses the history row (still one row)", (await p.AStore.GetMessagesAsync(p.ChatId)).Count == 1);
            var third = await p.Send.SendAsync(prep.Message);
            check("errors: a message that is already sent is not sent twice", !third.IsOk && third.ErrorCode == MessagingCodes.AlreadySent);
            prep.Message.Dispose();
            var disposed = await p.Send.SendAsync(prep.Message);
            check("errors: a disposed prepared message is refused, not a crash", !disposed.IsOk && disposed.ErrorCode == MessagingCodes.Disposed);
        }
        // сеть упала до ответа, хотя сервер принял: повтор даёт дубликат, получатель его отбрасывает
        await using (var p = await Pair.CreateAsync())
        {
            p.Net.LoseResponse = (call, r) => call == 1;
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('z', 3500));
            var res = await p.Send.SendAsync(prep.Message);
            check("errors: a lost response is retried and the send still succeeds", res.IsOk);
            check("errors: the server saw one fragment twice", p.Net.Accepted.Count == prep.Message.FragmentCount + 1);
            await p.DeliverAllAsync();
            var got = await p.WaitFinalAsync(prep.Message.MessageId);
            check("errors: the receiver is not confused by the duplicate", got.Status == MessageStatus.Received && got.Text == new string('z', 3500) && (await p.BStore.GetMessagesAsync(p.ChatId)).Count == 1);
            prep.Message.Dispose();
        }
        // не повторяем то, что повтор не исправит
        foreach (var (status, code) in new[] { (HttpStatusCode.Conflict, "conflict"), (HttpStatusCode.BadRequest, "invalid_input"), (HttpStatusCode.NotFound, "not_found"), (HttpStatusCode.Forbidden, "forbidden") })
        {
            await using var p = await Pair.CreateAsync(tune: o => o.UploadParallelism = 1);
            p.Net.Fail = (c, r) => (status, code);
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('k', 3000));
            var res = await p.Send.SendAsync(prep.Message);
            check($"errors: '{code}' is not retried (one request, then Failed)", !res.IsOk && res.ErrorCode == code && p.Net.Calls == 1 && (await p.AStore.GetMessageAsync(prep.Message.MessageId)).Status == MessageStatus.Failed);
            prep.Message.Dispose();
        }
        // очередь получателя переполнена: ждём, потом сдаёмся
        await using (var p = await Pair.CreateAsync(tune: o => o.UploadParallelism = 1))
        {
            p.Net.Fail = (c, r) => (HttpStatusCode.Conflict, "limit_reached");
            var prep = await p.Send.PrepareTextAsync(p.ChatId, "очередь полна");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = await p.Send.SendAsync(prep.Message);
            check("errors: a full recipient queue is waited on several times and then reported", !res.IsOk && res.ErrorCode == "limit_reached" && p.Net.Calls >= 3 && sw.ElapsedMilliseconds >= 50);
            prep.Message.Dispose();
        }
        await using (var p = await Pair.CreateAsync(tune: o => o.UploadParallelism = 1))
        {
            p.Net.Fail = (c, r) => c <= 3 ? (HttpStatusCode.Conflict, "limit_reached") : null;
            var prep = await p.Send.PrepareTextAsync(p.ChatId, "очередь освободилась");
            var res = await p.Send.SendAsync(prep.Message);
            check("errors: a queue that frees up in time lets the message through", res.IsOk);
            prep.Message.Dispose();
        }
        // сеанс закончился
        await using (var p = await Pair.CreateAsync(tune: o => o.UploadParallelism = 1))
        {
            p.Net.Fail = (c, r) => (HttpStatusCode.Unauthorized, "unauthorized");
            var prep = await p.Send.PrepareTextAsync(p.ChatId, "сеанс");
            var res = await p.Send.SendAsync(prep.Message);
            check("errors: an expired session fails at once and is reported as 'unauthorized'", !res.IsOk && res.ErrorCode == ApiCodes.Unauthorized && p.Net.Calls == 1);
            prep.Message.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 5. Проверки до начала работы
    // ------------------------------------------------------------------
    private static async Task PreflightChecks(Action<string, bool> check)
    {
        await using var p = await Pair.CreateAsync(tune: o => { o.Fragmentation.FragmentSize = 100; o.Fragmentation.MaxFragments = 5; });
        var small = await p.Send.PrepareTextAsync(p.ChatId, "ок");
        check("preflight: a small message is fine", small.IsOk);
        small.Message.Dispose();

        var seenProgress = new ListProgress();
        var big = await p.Send.PrepareTextAsync(p.ChatId, new string('x', 2000), seenProgress);
        check("preflight: a message over the limit is refused BEFORE encrypting", !big.IsOk && big.ErrorCode == MessagingCodes.TooLarge && seenProgress.Items.IsEmpty && !FilesInside(p.APaths.TempRoot, "*"));
        var bigFile = await p.Send.PrepareFileAsync(p.ChatId, TempFile(p, "b.bin", new byte[2000]));
        check("preflight: so is a file over the limit", !bigFile.IsOk && bigFile.ErrorCode == MessagingCodes.TooLarge);
        var none = await p.Send.PrepareTextAsync(Guid.NewGuid(), "x");
        check("preflight: an unknown chat is refused", !none.IsOk && none.ErrorCode == MessagingCodes.ChatNotFound);
        var noFile = await p.Send.PrepareFileAsync(p.ChatId, Path.Combine(p.Root, "нет-такого.txt"));
        check("preflight: a missing file is refused, not a crash", !noFile.IsOk && noFile.ErrorCode == MessagingCodes.FileError);
        var nullText = await p.Send.PrepareTextAsync(p.ChatId, null);
        check("preflight: a null text is refused", !nullText.IsOk && nullText.ErrorCode == MessagingCodes.InvalidInput);
        var badText = await p.Send.PrepareTextAsync(p.ChatId, "плохо \uD800 суррогат");
        check("preflight: text that is not valid Unicode is refused, not a crash", !badText.IsOk && badText.ErrorCode == MessagingCodes.InvalidInput);
        var dirAsFile = await p.Send.PrepareFileAsync(p.ChatId, p.Root);
        check("preflight: a folder instead of a file is refused", !dirAsFile.IsOk);

        // чат ещё не активен
        var pending = new LocalChat { ChatId = Guid.NewGuid(), PeerId = Guid.NewGuid(), PeerLogin = "x", Role = LocalChatRole.Initiator, Algorithm = CipherAlgorithm.RC6, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7, State = LocalChatState.Pending, MyPublicKey = new byte[256], CreatedAtUtc = DateTime.UtcNow };
        await p.AStore.AddChatAsync(pending);
        var np = await p.Send.PrepareTextAsync(pending.ChatId, "x");
        check("preflight: a pending chat is refused", !np.IsOk && np.ErrorCode == MessagingCodes.ChatNotActive);

        // закрытый чат
        await Close(p.AKeys, p.ChatId);
        var closed = await p.Send.PrepareTextAsync(p.ChatId, "x");
        check("preflight: a closed chat is refused", !closed.IsOk && closed.ErrorCode == MessagingCodes.ChatNotActive);

        // подготовили, затем чат закрыли: передача отказывается и ничего не пишет
        await using var q = await Pair.CreateAsync();
        var prep = await q.Send.PrepareTextAsync(q.ChatId, "до закрытия");
        await Close(q.AKeys, q.ChatId);
        var res = await q.Send.SendAsync(prep.Message);
        check("preflight: a chat closed between the two steps stops the sending", !res.IsOk && res.ErrorCode == MessagingCodes.ChatNotActive && q.Net.Calls == 0 && (await q.AStore.GetMessagesAsync(q.ChatId)).Count == 0);
        prep.Message.Dispose();
    }

    // ------------------------------------------------------------------
    // 6. Отмена
    // ------------------------------------------------------------------
    private static async Task CancelChecks(Action<string, bool> check)
    {
        // отмена шифрования
        await using (var p = await Pair.CreateAsync(tune: o => o.Fragmentation.FragmentSize = 4096))
        {
            string src = TempFile(p, "large.bin", Rand(6_000_000));
            using var cts = new CancellationTokenSource();
            var progress = new ActionProgress(m => { if (m.Fraction > 0.1) cts.Cancel(); });
            bool cancelled = false;
            try { await p.Send.PrepareFileAsync(p.ChatId, src, null, progress, cts.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            check("cancel: encryption can be cancelled", cancelled);
            check("cancel: a cancelled encryption leaves no temporary file and no history row", !FilesInside(p.APaths.TempRoot, "*") && (await p.AStore.GetMessagesAsync(p.ChatId)).Count == 0);

            bool preCancelled = false;
            using var done = new CancellationTokenSource(); done.Cancel();
            try { await p.Send.PrepareTextAsync(p.ChatId, "x", null, done.Token); } catch (OperationCanceledException) { preCancelled = true; }
            check("cancel: an already cancelled token is honoured at once", preCancelled);
        }
        // отмена передачи
        await using (var p = await Pair.CreateAsync(tune: o => o.UploadParallelism = 2))
        {
            p.Net.Delay = TimeSpan.FromMilliseconds(20);
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('c', 100_000));
            using var cts = new CancellationTokenSource(150);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool cancelled = false;
            try { await p.Send.SendAsync(prep.Message, null, cts.Token); } catch (OperationCanceledException) { cancelled = true; }
            var row = await p.AStore.GetMessageAsync(prep.Message.MessageId);
            check("cancel: sending can be cancelled and it stops quickly", cancelled && sw.ElapsedMilliseconds < 3000);
            check("cancel: a cancelled send is 'Failed' with the reason", row.Status == MessageStatus.Failed && row.Error.Contains("отмен"));
            check("cancel: not all fragments went out", p.Net.Accepted.Count < prep.Message.FragmentCount);
            p.Net.Delay = TimeSpan.Zero;
            var again = await p.Send.SendAsync(prep.Message);
            check("cancel: after a cancel the same message can be sent again", again.IsOk && (await p.AStore.GetMessageAsync(prep.Message.MessageId)).Status == MessageStatus.Sent);
            prep.Message.Dispose();
        }
        // отмена приёма
        await using (var p = await Pair.CreateAsync())
        {
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('d', 6000));
            await p.Send.SendAsync(prep.Message);
            var frags = new List<SendFragmentRequest>(p.Net.Accepted);
            for (int i = 0; i < frags.Count - 2; i++) await p.Recv.OnFragmentAsync(p.Incoming(frags[i]));
            var mid = await p.BStore.GetMessageAsync(prep.Message.MessageId);
            check("cancel: a partly received message is 'Receiving'", mid.Status == MessageStatus.Receiving);
            await p.Recv.CancelReceiveAsync(prep.Message.MessageId);
            var row = await p.BStore.GetMessageAsync(prep.Message.MessageId);
            check("cancel: receiving can be cancelled: the row is 'Failed'", row.Status == MessageStatus.Failed && row.Error.Contains("отмен"));
            string dir = Path.Combine(p.BPaths.IncomingDir(p.ChatId), prep.Message.MessageId.ToString("N"));
            check("cancel: the half-received data is deleted", !Directory.Exists(dir));
            var late = new List<FragmentOutcome>();
            for (int i = frags.Count - 2; i < frags.Count; i++) late.Add(await p.Recv.OnFragmentAsync(p.Incoming(frags[i])));
            await Task.Delay(50);
            check("cancel: late fragments are acknowledged and do not bring the message back", late.All(o => o == FragmentOutcome.Ack) && (await p.BStore.GetMessageAsync(prep.Message.MessageId)).Status == MessageStatus.Failed && !Directory.Exists(dir));
            await p.Recv.CancelReceiveAsync(Guid.NewGuid());
            await p.Recv.CancelReceiveAsync(prep.Message.MessageId);
            check("cancel: cancelling an unknown or finished message is harmless", true);
            prep.Message.Dispose();
        }
        // отмена расшифровки
        await using (var p = await Pair.CreateAsync(tune: o => o.Fragmentation.FragmentSize = 4096))
        {
            string src = TempFile(p, "dec.bin", Rand(8_000_000));
            var prep = await p.Send.PrepareFileAsync(p.ChatId, src);
            await p.Send.SendAsync(prep.Message);
            var seen = new ManualResetEventSlim();
            p.Recv.ProgressChanged += (_, m) => { if (m.Phase == MessagePhase.Decrypting && m.Fraction > 0 && m.Fraction < 1) seen.Set(); };
            _ = Task.Run(async () => await p.DeliverAllAsync());
            bool started = seen.Wait(30000);
            await p.Recv.CancelReceiveAsync(prep.Message.MessageId);
            await Task.Delay(500);
            var row = await p.BStore.GetMessageAsync(prep.Message.MessageId);
            check("cancel: decryption can be cancelled", started && row.Status == MessageStatus.Failed);
            check("cancel: a cancelled decryption leaves no file in history and no temporary files", row.RelativePath == null && await Eventually(() => !FilesInside(p.BPaths.TempRoot, "*") && !FilesInside(p.BPaths.FilesRoot, "*")));
            prep.Message.Dispose();
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    private sealed class ActionProgress : IProgress<MessageProgress>
    {
        private readonly Action<MessageProgress> _a;
        public ActionProgress(Action<MessageProgress> a) { _a = a; }
        public void Report(MessageProgress v) => _a(v);
    }

    // ------------------------------------------------------------------
    // 7. Правила приёма
    // ------------------------------------------------------------------
    private static async Task ReceiveRuleChecks(Action<string, bool> check)
    {
        await using var p = await Pair.CreateAsync();
        var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('r', 3000));
        await p.Send.SendAsync(prep.Message);
        var frags = new List<SendFragmentRequest>(p.Net.Accepted);
        prep.Message.Dispose();

        var unknown = await p.Recv.OnFragmentAsync(p.Incoming(frags[0], chatId: Guid.NewGuid()));
        check("receive: a fragment for an unknown chat is acknowledged and dropped", unknown == FragmentOutcome.Ack && (await p.BStore.GetMessagesAsync(p.ChatId)).Count == 0);
        var stranger = await p.Recv.OnFragmentAsync(p.Incoming(frags[0], sender: Guid.NewGuid()));
        check("receive: a fragment from someone who is not the peer is dropped", stranger == FragmentOutcome.Ack && (await p.BStore.GetMessagesAsync(p.ChatId)).Count == 0);

        var broken = new[]
        {
            p.Incoming(frags[0]) with { Total = 0 },
            p.Incoming(frags[0]) with { Index = 99999 },
            p.Incoming(frags[0]) with { Payload = Array.Empty<byte>() },
            p.Incoming(frags[0]) with { Version = 99 },
        };
        var outs = new List<FragmentOutcome>();
        foreach (var b in broken) outs.Add(await p.Recv.OnFragmentAsync(b));
        check("receive: malformed fragments are acknowledged (so they do not come back forever) and create nothing", outs.All(o => o == FragmentOutcome.Ack) && (await p.BStore.GetMessagesAsync(p.ChatId)).Count == 0);

        // ошибка диска -> без подтверждения
        string blocker = p.BPaths.IncomingDir(p.ChatId);
        Directory.Delete(blocker, true);
        File.WriteAllText(blocker, "это файл, а не папка");
        var disk = await p.Recv.OnFragmentAsync(p.Incoming(frags[0]));
        check("receive: a disk error is NOT acknowledged, so the server delivers the fragment again", disk == FragmentOutcome.Retry);
        File.Delete(blocker);
        Directory.CreateDirectory(blocker);
        var fine = await p.Recv.OnFragmentAsync(p.Incoming(frags[0]));
        check("receive: once the disk works, the redelivered fragment is accepted", fine == FragmentOutcome.Ack);
    }

    // ------------------------------------------------------------------
    // 8. Плохие данные
    // ------------------------------------------------------------------
    private static async Task BadDataChecks(Action<string, bool> check)
    {
        // у Боба другой ключ
        await using (var p = await Pair.CreateAsync())
        {
            await Close(p.BKeys, p.ChatId);           // ключа не будет
            var prep = await p.Send.PrepareTextAsync(p.ChatId, "секрет");
            await p.Send.SendAsync(prep.Message);
            var o = await p.Recv.OnFragmentAsync(p.Incoming(p.Net.Accepted.First()));
            check("bad data: no key / closed chat on the receiver -> acknowledged and dropped", o == FragmentOutcome.Ack);
            prep.Message.Dispose();
        }
        await using (var p = await Pair.CreateAsync())
        {
            // подменяем ключ Боба на другой, оставляя чат активным
            var chat = await p.BStore.GetChatAsync(p.ChatId);
            await p.BStore.DeleteChatAsync(p.ChatId);
            chat.KeyBlob = null; chat.SecretBlob = null;
            await p.BKeys.AddActiveChatAsync(chat, Rand(32));
            var prep = await p.Send.PrepareTextAsync(p.ChatId, "это нельзя прочитать");
            await p.Send.SendAsync(prep.Message);
            await p.DeliverAllAsync();
            var got = await p.WaitFinalAsync(prep.Message.MessageId);
            check("bad data: a wrong key gives 'Undecryptable', not a crash and not garbage text", got.Status == MessageStatus.Undecryptable && got.Text == null && !string.IsNullOrEmpty(got.Error));
            check("bad data: the failed message leaves no files behind", await Eventually(() => !FilesInside(p.BPaths.TempRoot, "*") && !Directory.GetDirectories(p.BPaths.IncomingDir(p.ChatId)).Any()));
            prep.Message.Dispose();
        }
        // испорченный шифртекст
        await using (var p = await Pair.CreateAsync(mode: CipherMode.ECB, pad: PaddingMode.PKCS7))
        {
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('m', 200));
            await p.Send.SendAsync(prep.Message);
            var frags = new List<SendFragmentRequest>(p.Net.Accepted);
            frags[0].Payload[0] ^= 0xFF; frags[0].Payload[1] ^= 0xFF;
            foreach (var f in frags) await p.Recv.OnFragmentAsync(p.Incoming(f));
            var got = await p.WaitFinalAsync(prep.Message.MessageId);
            check("bad data: damaged ciphertext never turns into a normal message", got.Status != MessageStatus.Received || got.Text != new string('m', 200));
            prep.Message.Dispose();
        }
        // враждебное имя файла (собеседник мог послать что угодно)
        await using (var p = await Pair.CreateAsync())
        {
            byte[] key = await p.AKeys.LoadChatKeyAsync(p.ChatId);
            var chat = await p.AStore.GetChatAsync(p.ChatId);
            foreach (string evil in new[] { @"..\..\..\evil.exe", "../../etc/passwd", @"C:\Windows\system32\x.dll", "con.txt", "a\u202Eb.exe", "\u0001.txt" })
            {
                var cp = CipherParams.Create(chat.Mode, 16);
                using var plain = MessageWriter.OpenContent(MessageKind.File, evil, "text/plain", DateTimeOffset.UtcNow, new MemoryStream(Encoding.UTF8.GetBytes("данные")));
                var ctx = MessageCrypto.CreateContext(chat.Algorithm, key, chat.Mode, chat.Padding, cp);
                using var enc = new MemoryStream();
                await ctx.EncryptAsync(plain, enc, null, CancellationToken.None);
                enc.Position = 0;
                Guid id = Guid.NewGuid();
                foreach (var fr in Fragmenter.Split(enc, enc.Length, id, cp, p.Opt.Fragmentation))
                    await p.Recv.OnFragmentAsync(new IncomingFragment(p.ChatId, id, p.AliceId, fr.Index, fr.Total, fr.Params.Version, fr.Params.Iv, fr.Params.Delta, fr.Payload));
                var got = await p.WaitFinalAsync(id);
                bool inside = got.Status == MessageStatus.Received && got.RelativePath != null &&
                    Path.GetFullPath(p.BPaths.ToAbsolute(got.RelativePath)).StartsWith(Path.GetFullPath(p.BPaths.FilesDir(p.ChatId)), StringComparison.OrdinalIgnoreCase);
                check($"bad data: hostile file name {evil.Replace('\u202E', '?')} is neutralised and stays inside the chat folder", inside);
                check($"bad data: the name stored in history has no path or control characters ({evil.Replace('\u202E', '?')})",
                    got.FileName != null && got.FileName.IndexOfAny(new[] { '\\', '/', ':', '\u202E', '\u0001' }) < 0);
            }
            CryptographicOperations.ZeroMemory(key);
        }
    }

    // ------------------------------------------------------------------
    // 9. Перезапуск
    // ------------------------------------------------------------------
    private static async Task RecoveryChecks(Action<string, bool> check)
    {
        // половина сообщения пришла, программа перезапущена, вторая половина пришла после
        await using (var p = await Pair.CreateAsync())
        {
            string text = new string('p', 8000);
            var prep = await p.Send.PrepareTextAsync(p.ChatId, text);
            await p.Send.SendAsync(prep.Message);
            var frags = new List<SendFragmentRequest>(p.Net.Accepted);
            int half = frags.Count / 2;
            for (int i = 0; i < half; i++) await p.Recv.OnFragmentAsync(p.Incoming(frags[i]));
            await p.Recv.DisposeAsync();

            var recv2 = new ReceivePipeline(p.BStore, p.BKeys, p.BPaths, p.Opt);
            await recv2.StartAsync();
            var mid = await p.BStore.GetMessageAsync(prep.Message.MessageId);
            check("recovery: a half-received message survives a restart as 'Receiving'", mid.Status == MessageStatus.Receiving);
            for (int i = 0; i < frags.Count; i++) await recv2.OnFragmentAsync(p.Incoming(frags[i]));   // сервер доставит всё снова
            var end = DateTime.UtcNow.AddSeconds(30);
            LocalMessage got;
            while ((got = await p.BStore.GetMessageAsync(prep.Message.MessageId)).Status is MessageStatus.Receiving or MessageStatus.Decrypting && DateTime.UtcNow < end) await Task.Delay(10);
            check("recovery: after the restart the message completes and is read correctly", got.Status == MessageStatus.Received && got.Text == text);
            await recv2.DisposeAsync();
            prep.Message.Dispose();
        }
        // сообщение полностью собрано на диске, но не расшифровано (программу закрыли)
        await using (var p = await Pair.CreateAsync(startReceive: false))
        {
            string text = new string('q', 5000);
            var prep = await p.Send.PrepareTextAsync(p.ChatId, text);
            await p.Send.SendAsync(prep.Message);
            var asm = new FragmentAssembler(p.BPaths.IncomingDir(p.ChatId), p.Opt.Fragmentation);
            foreach (var r in p.Net.Accepted) asm.Add(new Fragment(r.MessageId, r.Index, r.Total, new CipherParams(r.Version, r.Iv, r.Delta), r.Payload));
            await p.BStore.AddMessageAsync(new LocalMessage { MessageId = prep.Message.MessageId, ChatId = p.ChatId, Direction = MessageDirection.Received, Kind = MessageKind.Text, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Decrypting });
            await p.Recv.StartAsync();
            var got = await p.WaitFinalAsync(prep.Message.MessageId);
            check("recovery: a fully assembled but undecrypted message is decrypted at startup", got.Status == MessageStatus.Received && got.Text == text);
            check("recovery: and its ciphertext is removed afterwards", await Eventually(() => !Directory.GetDirectories(p.BPaths.IncomingDir(p.ChatId)).Any()));
            prep.Message.Dispose();
        }
        // время сообщения берётся из заголовка, а не из часов получателя
        {
            var clock = new FakeClock();
            clock.Advance(TimeSpan.FromDays(400));
            await using var p = await Pair.CreateAsync(startReceive: false);
            var recv = new ReceivePipeline(p.BStore, p.BKeys, p.BPaths, p.Opt, clock);
            await recv.StartAsync();
            var prep = await p.Send.PrepareTextAsync(p.ChatId, "время");
            await p.Send.SendAsync(prep.Message);
            foreach (var r in p.Net.Accepted) await recv.OnFragmentAsync(p.Incoming(r));
            var got = await p.WaitFinalAsync(prep.Message.MessageId);
            check("time: the message time is the sender's time from the header, not the receiver's clock", got.Status == MessageStatus.Received && Math.Abs((got.SentAtUtc - prep.Message.SentAtUtc).TotalSeconds) < 1);
            await recv.DisposeAsync();
            prep.Message.Dispose();
        }
        // время ожидания недокачанного истекло
        {
            var clock = new FakeClock();
            await using var p = await Pair.CreateAsync(startReceive: false);
            var recv = new ReceivePipeline(p.BStore, p.BKeys, p.BPaths, p.Opt, clock);
            await recv.StartAsync();
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('t', 5000));
            await p.Send.SendAsync(prep.Message);
            await recv.OnFragmentAsync(p.Incoming(p.Net.Accepted.First()));
            check("expiry: nothing is purged while the message is fresh", await recv.PurgeExpiredAsync() == 0 && (await p.BStore.GetMessageAsync(prep.Message.MessageId)).Status == MessageStatus.Receiving);
            clock.Advance(TimeSpan.FromHours(2));
            check("expiry: a message that stopped arriving is purged", await recv.PurgeExpiredAsync() == 1);
            var row = await p.BStore.GetMessageAsync(prep.Message.MessageId);
            check("expiry: and its history row becomes 'Failed' instead of 'Receiving' forever", row.Status == MessageStatus.Failed && !string.IsNullOrEmpty(row.Error));
            check("expiry: its data is gone from the disk", !Directory.GetDirectories(p.BPaths.IncomingDir(p.ChatId)).Any());
            await recv.DisposeAsync();
            prep.Message.Dispose();
        }
        // записи без данных
        await using (var p = await Pair.CreateAsync(startReceive: false))
        {
            var orphan = new LocalMessage { MessageId = Guid.NewGuid(), ChatId = p.ChatId, Direction = MessageDirection.Received, Kind = MessageKind.Text, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Receiving };
            var orphan2 = new LocalMessage { MessageId = Guid.NewGuid(), ChatId = p.ChatId, Direction = MessageDirection.Received, Kind = MessageKind.Text, SentAtUtc = DateTime.UtcNow, Status = MessageStatus.Decrypting };
            var hung = new LocalMessage { MessageId = Guid.NewGuid(), ChatId = p.ChatId, Direction = MessageDirection.Sent, Kind = MessageKind.Text, SentAtUtc = DateTime.UtcNow, Text = "x", Status = MessageStatus.Sending };
            await p.BStore.AddMessageAsync(orphan); await p.BStore.AddMessageAsync(orphan2); await p.AStore.AddMessageAsync(hung);
            File.WriteAllText(Path.Combine(p.BPaths.TempRoot, "left.dec"), "мусор");
            File.WriteAllText(Path.Combine(p.APaths.TempRoot, "left.enc"), "мусор");
            await p.Recv.StartAsync();
            await p.Send.RecoverAsync();
            var o1 = await p.BStore.GetMessageAsync(orphan.MessageId); var o2 = await p.BStore.GetMessageAsync(orphan2.MessageId);
            var h = await p.AStore.GetMessageAsync(hung.MessageId);
            check("recovery: receive rows whose data is gone become 'Failed'", o1.Status == MessageStatus.Failed && o2.Status == MessageStatus.Failed && !string.IsNullOrEmpty(o1.Error));
            check("recovery: a send that was interrupted becomes 'Failed'", h.Status == MessageStatus.Failed);
            check("recovery: leftover temporary files are removed at startup", !FilesInside(p.APaths.TempRoot, "*") && !FilesInside(p.BPaths.TempRoot, "*"));
            check("recovery: start can be called twice without harm", await Task.Run(async () => { await p.Recv.StartAsync(); return true; }));
        }
    }

    // ------------------------------------------------------------------
    // 10. Закрытие чата
    // ------------------------------------------------------------------
    private static async Task CloseChecks(Action<string, bool> check)
    {
        await using var p = await Pair.CreateAsync();
        var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('e', 6000));
        await p.Send.SendAsync(prep.Message);
        var frags = new List<SendFragmentRequest>(p.Net.Accepted);
        for (int i = 0; i < frags.Count - 1; i++) await p.Recv.OnFragmentAsync(p.Incoming(frags[i]));
        string dir = p.BPaths.IncomingDir(p.ChatId);
        check("close: there is half-received data on disk before closing", Directory.Exists(dir) && Directory.GetDirectories(dir).Any());
        await Close(p.BKeys, p.ChatId);
        await p.Recv.OnChatClosedAsync(p.ChatId);
        var row = await p.BStore.GetMessageAsync(prep.Message.MessageId);
        check("close: the unfinished message becomes 'Failed' and its data is deleted", row.Status == MessageStatus.Failed && !Directory.Exists(dir));
        var late = await p.Recv.OnFragmentAsync(p.Incoming(frags[^1]));
        check("close: a fragment arriving after closing is acknowledged and dropped", late == FragmentOutcome.Ack && !Directory.Exists(dir));
        await Close(p.AKeys, p.ChatId);
        var send = await p.Send.PrepareTextAsync(p.ChatId, "после закрытия");
        check("close: nothing can be sent into a closed chat", !send.IsOk);
        prep.Message.Dispose();
    }

    // ------------------------------------------------------------------
    // 11. Прогресс и параллелизм
    // ------------------------------------------------------------------
    private static async Task ProgressChecks(Action<string, bool> check)
    {
        await using (var p = await Pair.CreateAsync(tune: o => { o.Fragmentation.FragmentSize = 4096; }))
        {
            var enc = new ListProgress(); var up = new ListProgress();
            var prep = await p.Send.PrepareFileAsync(p.ChatId, TempFile(p, "pr.bin", Rand(500_000)), null, enc);
            await p.Send.SendAsync(prep.Message, up);
            var e = enc.Items.ToList(); var u = up.Items.ToList();
            check("progress: encryption reports only 'Encrypting' with values in [0,1], never going back", e.Count > 2 && e.All(x => x.Phase == MessagePhase.Encrypting && x.MessageId == prep.Message.MessageId && x.Fraction >= 0 && x.Fraction <= 1) && e.Zip(e.Skip(1), (a, b) => b.Fraction >= a.Fraction).All(x => x));
            check("progress: encryption ends at 100%", e[^1].Fraction == 1.0);
            check("progress: upload reports 'Uploading', one step per fragment, and ends at 100%", u.All(x => x.Phase == MessagePhase.Uploading && x.Fraction >= 0 && x.Fraction <= 1) && u.Count >= prep.Message.FragmentCount && u.Max(x => x.Fraction) == 1.0);

            var rec = new ListProgress();
            p.Recv.ProgressChanged += (_, m) => rec.Report(m);
            await p.DeliverAllAsync();
            await p.WaitFinalAsync(prep.Message.MessageId);
            var r = rec.Items.ToList();
            check("progress: receiving reports 'Receiving' up to 100% and decryption reports 'Decrypting' up to 100%",
                r.Any(x => x.Phase == MessagePhase.Receiving && x.Fraction == 1.0) && r.Any(x => x.Phase == MessagePhase.Decrypting && x.Fraction == 1.0) && r.All(x => x.Fraction >= 0 && x.Fraction <= 1));
            prep.Message.Dispose();
        }
        // параллелизм
        await using (var p = await Pair.CreateAsync(tune: o => { o.UploadParallelism = 3; o.MaxConcurrentSends = 1; }))
        {
            p.Net.Delay = TimeSpan.FromMilliseconds(15);
            var prep = await p.Send.PrepareTextAsync(p.ChatId, new string('u', 20_000));
            await p.Send.SendAsync(prep.Message);
            check("concurrency: at most UploadParallelism requests of one message are in flight", p.Net.MaxInFlight <= 3);
            check("concurrency: and really more than one at a time", p.Net.MaxInFlight >= 2);
            prep.Message.Dispose();
        }
        await using (var p = await Pair.CreateAsync(tune: o => { o.UploadParallelism = 2; o.MaxConcurrentSends = 1; }))
        {
            p.Net.Delay = TimeSpan.FromMilliseconds(10);
            var a = await p.Send.PrepareTextAsync(p.ChatId, new string('1', 10_000));
            var b = await p.Send.PrepareTextAsync(p.ChatId, new string('2', 10_000));
            await Task.WhenAll(p.Send.SendAsync(a.Message), p.Send.SendAsync(b.Message));
            check("concurrency: two messages sent at the same time never exceed the total limit", p.Net.MaxInFlight <= 2);
            a.Message.Dispose(); b.Message.Dispose();
        }
        var bad = false;
        try { new MessagingOptions { UploadParallelism = 0 }.Validate(); } catch (InvalidOperationException) { bad = true; }
        var bad2 = false;
        try { new MessagingOptions { MaxAttempts = 0 }.Validate(); } catch (InvalidOperationException) { bad2 = true; }
        check("options: nonsense settings are refused", bad && bad2);
    }

    // ------------------------------------------------------------------
    // 12. Настоящий сервер
    // ------------------------------------------------------------------
    private static async Task RealServerChecks(Action<string, bool> check)
    {
        var app = ServerHost.Build(Array.Empty<string>(), b =>
        {
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Configuration["Auth:PasswordIterations"] = "1000";
            b.Services.AddInMemoryPersistence();
        });
        await app.StartAsync();
        string root = Path.Combine(Path.GetTempPath(), "mcp-msg-real-" + Guid.NewGuid().ToString("N"));
        try
        {
            var baseUri = new Uri(app.Urls.First());
            ApiClient New(out AppSession s) { s = new AppSession(); return new ApiClient(new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = baseUri }, s); }
            var alice = New(out var aSession); var bob = New(out var bSession);
            await alice.RegisterAsync("alice_m", "password123"); await alice.LoginAsync("alice_m", "password123");
            await bob.RegisterAsync("bob_m", "password123"); await bob.LoginAsync("bob_m", "password123");
            await alice.AddContactAsync("bob_m");
            await bob.AcceptContactRequestAsync(aSession.UserId);

            var aStore = new InMemoryLocalStore();
            using var aKeys = await KeyStore.OpenAsync(aStore, "alice-pass", FastIterations);
            var agr = new ChatKeyAgreement(aStore, aKeys);
            var hs = ChatKeyAgreement.StartInitiator();
            byte[] A = (byte[])hs.PublicKey.Clone();
            var created = await alice.CreateChatAsync(new CreateChatRequest("bob_m", "RC6", "CBC", "PKCS7", ChatConstants.DhGroupModp2048, A));
            Guid chatId = created.Value.ChatId;
            await agr.SaveInitiatorChatAsync(new LocalChat { ChatId = chatId, PeerId = bSession.UserId, PeerLogin = "bob_m", Role = LocalChatRole.Initiator, Algorithm = CipherAlgorithm.RC6, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7, State = LocalChatState.Pending, MyPublicKey = A, CreatedAtUtc = DateTime.UtcNow }, hs);
            var inv = ChatKeyAgreement.AcceptInvitation(chatId, CipherAlgorithm.RC6, ChatConstants.DhGroupModp2048, A);
            byte[] B = (byte[])inv.PublicKey.Clone();
            await bob.AcceptChatAsync(chatId, B);
            await agr.CompleteInitiatorAsync(chatId, B);
            await alice.ConnectChatAsync(chatId); await bob.ConnectChatAsync(chatId);

            var paths = new UserDataPaths(root, aSession.UserId); paths.EnsureCreated();
            var opt = new MessagingOptions { Fragmentation = new FragmentationOptions { FragmentSize = 2000 } };
            var send = new SendPipeline(aStore, aKeys, alice, paths, opt);
            var prep = await send.PrepareTextAsync(chatId, new string('s', 9000));
            var res = await send.SendAsync(prep.Message);
            check("real server: a multi-fragment message is accepted by the real server", prep.IsOk && prep.Message.FragmentCount >= 5 && res.IsOk);
            check("real server: the sender's row is 'Sent'", (await aStore.GetMessageAsync(prep.Message.MessageId)).Status == MessageStatus.Sent);
            prep.Message.Dispose();

            // собеседник закрыл чат, а Алиса ещё не знает: сервер ответит отказом, отправка не падает
            await bob.CloseChatAsync(chatId);
            var prep2 = await send.PrepareTextAsync(chatId, "в закрытый чат");
            var res2 = await send.SendAsync(prep2.Message);
            check("real server: sending into a chat the peer has closed fails cleanly with 'conflict'", !res2.IsOk && res2.ErrorCode == "conflict");
            check("real server: and the row is 'Failed' with a readable reason", (await aStore.GetMessageAsync(prep2.Message.MessageId)).Status == MessageStatus.Failed);
            prep2.Message.Dispose();
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
