// Проверки настоящего соединения SignalR: настоящий сервер в этом же процессе, настоящий RealtimeClient.
// Файл компилируется только там, где есть пакет Microsoft.AspNetCore.SignalR.Client (на машине разработчика).
// Запуск из Program.cs: await SignalRChecks.RunAsync(Check);
//
// Что проверяется: подключение с токеном, полный круг «Алиса отправила по HTTP, сервер толкнул по SignalR, Боб принял и
// расшифровал, подтверждение дошло до сервера», доставка отложенного, повторная доставка, обрыв и переподключение,
// конец сеанса, неверный токен.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.ClientLogic.Chats;
using MyCryptoProject.ClientLogic.Messaging;
using MyCryptoProject.ClientLogic.Realtime;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Messaging;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.InMemory;
using MyCryptoProject.Server.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

public static class SignalRChecks
{
    private const int FastIterations = 1000;

    private sealed class Peer : IAsyncDisposable
    {
        public string Login;
        public Guid Id;
        public AppSession Session = new();
        public ApiClient Api;
        public InMemoryLocalStore Store = new();
        public KeyStore Keys;
        public UserDataPaths Paths;
        public ReceivePipeline Receive;
        public SendPipeline Send;
        public ChatService Chats;
        public RealtimeClient Realtime;
        public ConditionalHandler Handler;

        public async ValueTask DisposeAsync()
        {
            if (Realtime != null) await Realtime.DisposeAsync();
            Chats.Dispose();
            await Receive.DisposeAsync();
            Keys.Dispose();
        }
    }

    /// <summary>Обёртка над ReceivePipeline: может притвориться, что фрагмент не удалось сохранить (Retry).</summary>
    private sealed class ConditionalHandler : IFragmentHandler
    {
        private readonly IFragmentHandler _inner;
        public Func<IncomingFragment, bool> RefuseOnce;                 // true: первый раз ответить Retry
        private readonly HashSet<(Guid, int)> _refused = new();
        public int Calls;
        public ConditionalHandler(IFragmentHandler inner) { _inner = inner; }
        public Task<FragmentOutcome> OnFragmentAsync(IncomingFragment f, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            if (RefuseOnce != null && RefuseOnce(f))
            {
                lock (_refused) { if (_refused.Add((f.MessageId, f.Index))) return Task.FromResult(FragmentOutcome.Retry); }
            }
            return _inner.OnFragmentAsync(f, ct);
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        public WebApplication App;
        public Uri Uri;
        public FragmentDeliveryService Delivery;
        public string Root = Path.Combine(Path.GetTempPath(), "mcp-signalr-" + Guid.NewGuid().ToString("N"));
        private readonly List<Peer> _peers = new();
        private int _n;

        public static async Task<Env> StartAsync()
        {
            var e = new Env();
            e.App = ServerHost.Build(Array.Empty<string>(), b =>
            {
                b.WebHost.UseUrls("http://127.0.0.1:0");
                b.Logging.ClearProviders();
                b.Configuration["Auth:PasswordIterations"] = "1000";
                b.Configuration["Broker:Provider"] = "InMemory";
                b.Configuration["Broker:RedeliveryDelayMs"] = "50";
                b.Configuration["Fragments:AckTimeoutMs"] = "700";      // повторная доставка без подтверждения: быстро
                b.Services.AddInMemoryPersistence();
            });
            await e.App.StartAsync();
            e.Uri = new Uri(e.App.Urls.First());
            e.Delivery = e.App.Services.GetRequiredService<FragmentDeliveryService>();
            return e;
        }

        public async Task<Peer> PeerAsync(string prefix, int fragmentSize = 20_000)
        {
            var p = new Peer { Login = prefix + "_" + (++_n) };
            p.Api = new ApiClient(new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Uri, Timeout = TimeSpan.FromSeconds(30) }, p.Session);
            p.Id = (await p.Api.RegisterAsync(p.Login, "password123")).Value.UserId;
            await p.Api.LoginAsync(p.Login, "password123");
            p.Keys = await KeyStore.OpenAsync(p.Store, p.Login + "-pass", FastIterations);
            p.Paths = new UserDataPaths(Path.Combine(Root, p.Login), p.Id);
            p.Paths.EnsureCreated();
            var options = new MessagingOptions { Fragmentation = new FragmentationOptions { FragmentSize = fragmentSize, MaxIncompleteMessages = 64 } };
            p.Receive = new ReceivePipeline(p.Store, p.Keys, p.Paths, options);
            await p.Receive.StartAsync();
            p.Handler = new ConditionalHandler(p.Receive);
            p.Send = new SendPipeline(p.Store, p.Keys, p.Api, p.Paths, options);
            p.Chats = new ChatService(p.Api, p.Store, p.Keys, p.Session, p.Receive);
            _peers.Add(p);
            return p;
        }

        public RealtimeClient Realtime(Peer p) => p.Realtime = new RealtimeClient(Uri, p.Session, p.Handler,
            new RealtimeOptions { RetryDelays = new[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200) } });

        public async ValueTask DisposeAsync()
        {
            foreach (var p in _peers) await p.DisposeAsync();
            await App.StopAsync();
            await App.DisposeAsync();
            for (int i = 0; i < 5; i++)
            {
                try { if (Directory.Exists(Root)) Directory.Delete(Root, true); return; }
                catch { await Task.Delay(100); }
            }
        }
    }

    private static async Task<bool> Until(Func<bool> cond, int ms = 15000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > end) return false; await Task.Delay(20); }
        return true;
    }

    private static async Task<Guid> ChatAsync(Peer alice, Peer bob)
    {
        await alice.Api.AddContactAsync(bob.Login); await bob.Api.AddContactAsync(alice.Login);
        var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.Twofish, CipherMode.CBC, PaddingMode.PKCS7);
        await bob.Chats.PollOnceAsync();
        await bob.Chats.AcceptAsync(made.Value.ChatId);
        await alice.Chats.PollOnceAsync();
        await alice.Chats.ConnectAsync(made.Value.ChatId);
        await bob.Chats.ConnectAsync(made.Value.ChatId);
        return made.Value.ChatId;
    }

    private static async Task<LocalMessage> SendText(Peer from, Guid chat, string text)
    {
        var prep = await from.Send.PrepareTextAsync(chat, text);
        var res = await from.Send.SendAsync(prep.Message);
        Guid id = prep.Message.MessageId;
        prep.Message.Dispose();
        return res.IsOk ? await from.Store.GetMessageAsync(id) : null;
    }

    private static async Task<LocalMessage> WaitReceived(Peer to, Guid messageId, int ms = 20000)
    {
        await Until(() => { var m = to.Store.GetMessageAsync(messageId).GetAwaiter().GetResult(); return m != null && m.Status != MessageStatus.Receiving && m.Status != MessageStatus.Decrypting; }, ms);
        return await to.Store.GetMessageAsync(messageId);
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
                check("signalr checks section '" + name + "' threw " + text, false);
            }
        }

        await Guard("connect and full circle", () => CircleChecks(check));
        await Guard("offline then online", () => OfflineChecks(check));
        await Guard("redelivery", () => RedeliveryChecks(check));
        await Guard("reconnect and session end", () => ReconnectChecks(check));
        await Guard("bad token", () => BadTokenChecks(check));
    }

    // ------------------------------------------------------------------
    private static async Task CircleChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await env.PeerAsync("alice"); var bob = await env.PeerAsync("bob");
        Guid chat = await ChatAsync(alice, bob);

        var rt = env.Realtime(bob);
        var states = new List<RealtimeState>();
        rt.StateChanged += (_, s) => { lock (states) states.Add(s); };
        rt.Start();
        check("signalr: the client reaches the 'connected' state", await Until(() => rt.State == RealtimeState.Connected));
        check("signalr: the server sees the user connected and subscribed to the chat", await Until(() => env.Delivery.IsConnected(bob.Id) && env.Delivery.IsSubscribed(bob.Id, chat)));

        string text = "Привет через SignalR! 😀 " + new string('ж', 3000);
        var sent = await SendText(alice, chat, text);
        check("signalr: the sender's message is accepted by the server", sent != null && sent.Status == MessageStatus.Sent);
        var got = await WaitReceived(bob, sent.MessageId);
        check("signalr: the receiver gets and decrypts the same text", got != null && got.Status == MessageStatus.Received && got.Text == text);
        check("signalr: the server stopped waiting for acknowledgements", await Until(() => env.Delivery.PendingCount == 0));
        check("signalr: the client acknowledged every fragment it got", rt.Ingress.Acknowledged >= 1 && rt.Ingress.AckFailures == 0 && rt.Ingress.Retried == 0);

        // файл из многих фрагментов
        byte[] data = new byte[300_000]; new Random(1).NextBytes(data);
        string src = Path.Combine(env.Root, "big.bin"); Directory.CreateDirectory(env.Root); File.WriteAllBytes(src, data);
        var prep = await alice.Send.PrepareFileAsync(chat, src);
        var res = await alice.Send.SendAsync(prep.Message);
        var fg = await WaitReceived(bob, prep.Message.MessageId, 40000);
        bool intact = fg != null && fg.Status == MessageStatus.Received && fg.RelativePath != null && File.ReadAllBytes(bob.Paths.ToAbsolute(fg.RelativePath)).AsSpan().SequenceEqual(data);
        check("signalr: a file of many fragments arrives byte-for-byte", res.IsOk && prep.Message.FragmentCount >= 15 && intact);
        prep.Message.Dispose();

        // много сообщений подряд
        var ids = new List<Guid>();
        for (int i = 0; i < 25; i++) ids.Add((await SendText(alice, chat, "сообщение " + i)).MessageId);
        var all = new List<LocalMessage>();
        foreach (var id in ids) all.Add(await WaitReceived(bob, id));
        check("signalr: 25 messages in a row all arrive, each exactly once", all.All(m => m != null && m.Status == MessageStatus.Received) && (await bob.Store.GetMessagesAsync(chat)).Count == 27);

        // и в обратную сторону
        var rtA = env.Realtime(alice); rtA.Start();
        await Until(() => rtA.State == RealtimeState.Connected);
        var back = await SendText(bob, chat, "ответ Боба");
        var backGot = await WaitReceived(alice, back.MessageId);
        check("signalr: the other direction works too", backGot != null && backGot.Status == MessageStatus.Received && backGot.Text == "ответ Боба");

        lock (states) check("signalr: the state went 'connecting' then 'connected'", states.Count >= 2 && states[0] == RealtimeState.Connecting && states.Contains(RealtimeState.Connected));
        await rt.StopAsync();
        check("signalr: stopping disconnects", rt.State == RealtimeState.Disconnected && await Until(() => !env.Delivery.IsConnected(bob.Id)));
    }



    private static async Task OfflineChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await env.PeerAsync("alice"); var bob = await env.PeerAsync("bob");
        Guid chat = await ChatAsync(alice, bob);

        var sent = await SendText(alice, chat, "написано, пока Боб не в сети");
        await Task.Delay(500);
        check("signalr: while the receiver is offline nothing arrives", await bob.Store.GetMessageAsync(sent.MessageId) == null);

        var rt = env.Realtime(bob); rt.Start();
        var got = await WaitReceived(bob, sent.MessageId);
        check("signalr: when he connects, the waiting message is delivered", got != null && got.Status == MessageStatus.Received && got.Text == "написано, пока Боб не в сети");

        // отключился от чата (флаг), а соединение живо: доставка стоит
        await bob.Chats.DisconnectAsync(chat);
        var second = await SendText(alice, chat, "пока Боб отключён от чата");
        await Task.Delay(700);
        check("signalr: while the user is disconnected from the chat nothing is pushed", await bob.Store.GetMessageAsync(second.MessageId) == null);
        await bob.Chats.ConnectAsync(chat);
        var got2 = await WaitReceived(bob, second.MessageId);
        check("signalr: after connecting to the chat again it arrives", got2 != null && got2.Status == MessageStatus.Received);
    }



    private static async Task RedeliveryChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await env.PeerAsync("alice"); var bob = await env.PeerAsync("bob");
        Guid chat = await ChatAsync(alice, bob);

        // Боб «не смог записать» первый приход каждого фрагмента: подтверждения нет, сервер присылает снова
        bob.Handler.RefuseOnce = _ => true;
        var rt = env.Realtime(bob); rt.Start();
        await Until(() => rt.State == RealtimeState.Connected);

        string text = new string('р', 70_000);
        var sent = await SendText(alice, chat, text);
        var got = await WaitReceived(bob, sent.MessageId, 40000);
        check("signalr: fragments that were not acknowledged are delivered again and the message completes", got != null && got.Status == MessageStatus.Received && got.Text == text);
        check("signalr: the client saw the same fragments more than once", rt.Ingress.Retried >= 1 && bob.Handler.Calls > rt.Ingress.Acknowledged);
        check("signalr: the receiver has the message exactly once", (await bob.Store.GetMessagesAsync(chat)).Count(m => m.MessageId == sent.MessageId) == 1);
        check("signalr: in the end the server has nothing pending", await Until(() => env.Delivery.PendingCount == 0));
    }



    private static async Task ReconnectChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await env.PeerAsync("alice"); var bob = await env.PeerAsync("bob");
        Guid chat = await ChatAsync(alice, bob);

        var rt = env.Realtime(bob);
        var states = new List<RealtimeState>();
        rt.StateChanged += (_, s) => { lock (states) states.Add(s); };
        rt.Start();
        await Until(() => rt.State == RealtimeState.Connected);

        await rt.ReconnectAsync();
        check("signalr: after a forced drop the client connects again by itself", await Until(() => rt.State == RealtimeState.Connected && env.Delivery.IsConnected(bob.Id)));
        lock (states) check("signalr: and it went through a disconnected state in between", states.Count(s => s == RealtimeState.Connected) >= 2);

        var sent = await SendText(alice, chat, "после переподключения");
        var got = await WaitReceived(bob, sent.MessageId);
        check("signalr: a message sent after the reconnect is delivered", got != null && got.Status == MessageStatus.Received && got.Text == "после переподключения");

        // конец сеанса закрывает соединение
        await bob.Api.LogoutAsync();
        check("signalr: when the session ends the client disconnects", await Until(() => rt.State == RealtimeState.Disconnected));
        check("signalr: and the server no longer sees him", await Until(() => !env.Delivery.IsConnected(bob.Id)));
        await Task.Delay(500);
        check("signalr: and it does not try to reconnect with a dead session", rt.State == RealtimeState.Disconnected);
    }



    private static async Task BadTokenChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var bob = await env.PeerAsync("bob");
        var fake = new AppSession();
        fake.Start(new AuthResponse(Guid.NewGuid(), "ghost", "not-a-real-token", DateTime.UtcNow.AddHours(1)));
        await using var rt = new RealtimeClient(env.Uri, fake, bob.Handler, new RealtimeOptions { RetryDelays = new[] { TimeSpan.FromMilliseconds(100) } });
        rt.Start();
        await Task.Delay(1500);
        check("signalr: a wrong token never gets a connection and does not crash the client", rt.State != RealtimeState.Connected && !env.Delivery.IsConnected(Guid.Empty));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rt.StopAsync();
        check("signalr: and it can be stopped quickly", sw.ElapsedMilliseconds < 5000 && rt.State == RealtimeState.Disconnected);
    }
}
