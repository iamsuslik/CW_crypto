using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.InMemory;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

public static class ClientChatChecks
{
    private const int FastIterations = 1000;

    // Помощники

    private enum Fault { None, FailBefore, FailAfter }


    private sealed class FaultHandler : DelegatingHandler
    {
        public Func<HttpRequestMessage, Fault> Decide = _ => Fault.None;
        public Func<HttpRequestMessage, HttpResponseMessage, Task<HttpResponseMessage>> Rewrite;
        public int Requests;

        public FaultHandler(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Fault f = Decide(request);
            if (f == Fault.FailBefore) throw new HttpRequestException("тест: связи нет");
            var response = await base.SendAsync(request, ct);
            if (f == Fault.FailAfter) { response.Dispose(); throw new HttpRequestException("тест: ответ потерян"); }
            if (Rewrite != null) response = await Rewrite(request, response);
            return response;
        }
    }

    /// <summary>Хранилище-обёртка: может отказать на добавлении чата (диск).</summary>
    private sealed class FlakyStore : ILocalStore
    {
        public readonly InMemoryLocalStore Inner = new();
        public volatile bool FailAddChat;
        public Task InitializeAsync(CancellationToken ct = default) => Inner.InitializeAsync(ct);
        public Task<byte[]> GetMetaAsync(string name, CancellationToken ct = default) => Inner.GetMetaAsync(name, ct);
        public Task SetMetaAsync(string name, byte[] value, CancellationToken ct = default) => Inner.SetMetaAsync(name, value, ct);
        public Task<bool> AddChatAsync(LocalChat chat, CancellationToken ct = default) =>
            FailAddChat ? throw new IOException("тест: диск не отвечает") : Inner.AddChatAsync(chat, ct);
        public Task<LocalChat> GetChatAsync(Guid chatId, CancellationToken ct = default) => Inner.GetChatAsync(chatId, ct);
        public Task<IReadOnlyList<LocalChat>> GetChatsAsync(CancellationToken ct = default) => Inner.GetChatsAsync(ct);
        public Task<bool> ActivateChatAsync(Guid chatId, byte[] keyBlob, byte[] peerPublicKey, CancellationToken ct = default) => Inner.ActivateChatAsync(chatId, keyBlob, peerPublicKey, ct);
        public Task<int> CloseChatAsync(Guid chatId, DateTime closedAtUtc, string reason, CancellationToken ct = default) => Inner.CloseChatAsync(chatId, closedAtUtc, reason, ct);
        public Task<bool> DeleteChatAsync(Guid chatId, CancellationToken ct = default) => Inner.DeleteChatAsync(chatId, ct);
        public Task<bool> AddMessageAsync(LocalMessage message, CancellationToken ct = default) => Inner.AddMessageAsync(message, ct);
        public Task<LocalMessage> GetMessageAsync(Guid messageId, CancellationToken ct = default) => Inner.GetMessageAsync(messageId, ct);
        public Task<IReadOnlyList<LocalMessage>> GetMessagesAsync(Guid chatId, CancellationToken ct = default) => Inner.GetMessagesAsync(chatId, ct);
        public Task<IReadOnlyList<LocalMessage>> GetMessagesByStatusAsync(IReadOnlyCollection<MessageStatus> statuses, CancellationToken ct = default) => Inner.GetMessagesByStatusAsync(statuses, ct);
        public Task<bool> UpdateMessageAsync(LocalMessage message, CancellationToken ct = default) => Inner.UpdateMessageAsync(message, ct);
        public Task<int> MarkMessagesAsync(IReadOnlyCollection<MessageStatus> from, MessageStatus to, string error, CancellationToken ct = default) => Inner.MarkMessagesAsync(from, to, error, ct);
    }

    private sealed class User : IAsyncDisposable
    {
        public string Login;
        public Guid Id;
        public AppSession Session = new();
        public FaultHandler Net;
        public ApiClient Api;
        public FlakyStore Store = new();
        public KeyStore Keys;
        public UserDataPaths Paths;
        public ReceivePipeline Receive;
        public ChatService Chats;
        public readonly List<ChatInfo> Invitations = new();
        public readonly List<Guid> Activated = new();
        public readonly List<(Guid Id, string Reason)> Closed = new();
        public int ChatsChangedCount;
        private string _root;

        public static async Task<User> CreateAsync(Uri server, string login, string root, TimeSpan? poll = null)
        {
            var u = new User { Login = login, _root = root };
            u.Net = new FaultHandler(new HttpClientHandler { UseProxy = false });
            u.Api = new ApiClient(new HttpClient(u.Net) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(20) }, u.Session);
            var reg = await u.Api.RegisterAsync(login, "password123");
            u.Id = reg.Value.UserId;
            await u.Api.LoginAsync(login, "password123");
            u.Keys = await KeyStore.OpenAsync(u.Store, login + "-pass", FastIterations);
            u.Paths = new UserDataPaths(Path.Combine(root, login), u.Id);
            u.Paths.EnsureCreated();
            u.Receive = new ReceivePipeline(u.Store, u.Keys, u.Paths);
            u.Chats = new ChatService(u.Api, u.Store, u.Keys, u.Session, u.Receive, new ChatServiceOptions { PollInterval = poll ?? TimeSpan.FromMilliseconds(30) });
            u.Chats.InvitationReceived += (_, e) => { lock (u.Invitations) u.Invitations.Add(e.Invitation); };
            u.Chats.ChatActivated += (_, e) => { lock (u.Activated) u.Activated.Add(e.ChatId); };
            u.Chats.ChatClosed += (_, e) => { lock (u.Closed) u.Closed.Add((e.ChatId, e.Reason)); };
            u.Chats.ChatsChanged += (_, _) => Interlocked.Increment(ref u.ChatsChangedCount);
            return u;
        }

        public async ValueTask DisposeAsync()
        {
            Chats.Dispose();
            try { await Receive.DisposeAsync(); } catch { }
            Keys.Dispose();
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        public WebApplication App;
        public Uri Uri;
        public string Root = Path.Combine(Path.GetTempPath(), "mcp-chat-" + Guid.NewGuid().ToString("N"));
        private readonly List<User> _users = new();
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
                b.Services.AddInMemoryPersistence();
            });
            await e.App.StartAsync();
            e.Uri = new Uri(e.App.Urls.First());
            return e;
        }

        public async Task<User> UserAsync(string prefix, TimeSpan? poll = null)
        {
            var u = await User.CreateAsync(Uri, prefix + "_" + (++_n), Root, poll);
            _users.Add(u);
            return u;
        }

        public static async Task Befriend(User a, User b)
        {
            await a.Api.AddContactAsync(b.Login);
            await b.Api.AddContactAsync(a.Login);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var u in _users) await u.DisposeAsync();
            await App.StopAsync();
            await App.DisposeAsync();
            for (int i = 0; i < 5; i++)
            {
                try { if (Directory.Exists(Root)) Directory.Delete(Root, true); return; }
                catch { await Task.Delay(100); }
            }
        }
    }

    private static async Task<bool> Until(Func<bool> cond, int ms = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > end) return false; await Task.Delay(10); }
        return true;
    }

    private static int Count<T>(List<T> list) { lock (list) return list.Count; }

    private static bool SameBytes(byte[] a, byte[] b) => a != null && b != null && a.AsSpan().SequenceEqual(b);

    private static async Task<(bool Same, bool Real)> KeysEqual(User a, User b, Guid chatId)
    {
        byte[] ka = await a.Keys.LoadChatKeyAsync(chatId), kb = await b.Keys.LoadChatKeyAsync(chatId);
        bool real = ka != null && kb != null && ka.Length == 32 && ka.Any(x => x != 0);
        bool same = SameBytes(ka, kb);
        if (ka != null) Array.Clear(ka); if (kb != null) Array.Clear(kb);
        return (same, real);
    }

    private static async Task<LocalChat> Established(User alice, User bob, Action<string, bool> check, string tag,
        CipherAlgorithm alg = CipherAlgorithm.RC6, CipherMode mode = CipherMode.CBC, PaddingMode pad = PaddingMode.PKCS7)
    {
        var created = await alice.Chats.CreateChatAsync(bob.Login, alg, mode, pad);
        await bob.Chats.PollOnceAsync();
        var acc = await bob.Chats.AcceptAsync(created.Value.ChatId);
        await alice.Chats.PollOnceAsync();
        check($"{tag}: the chat is established on both sides", created.IsOk && acc.IsOk && (await alice.Store.GetChatAsync(created.Value.ChatId)).State == LocalChatState.Active);
        return created.Value;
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
                check("client chat checks section '" + name + "' threw " + text, false);
            }
        }

        await Guard("chat life cycle", () => LifeCycleChecks(check));
        await Guard("refusals", () => RefusalChecks(check));
        await Guard("faults", () => FaultChecks(check));
        await Guard("polling", () => PollingChecks(check));
        await Guard("fragment ingress", () => IngressChecks(check));
        await Guard("realtime client start-up", () => RealtimeStartChecks(check));
    }

    // 1. Жизненный цикл
    private static async Task LifeCycleChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob");
        await Env.Befriend(alice, bob);

        foreach (var alg in new[] { CipherAlgorithm.RC6, CipherAlgorithm.Twofish })
        {
            string tag = $"life[{alg}]";
            var created = await alice.Chats.CreateChatAsync(bob.Login, alg, CipherMode.CTR, PaddingMode.Iso10126);
            check($"{tag}: creating a chat succeeds", created.IsOk && created.Value.State == LocalChatState.Pending && created.Value.Role == LocalChatRole.Initiator);
            Guid id = created.Value.ChatId;
            var row = await alice.Store.GetChatAsync(id);
            check($"{tag}: the initiator row keeps parameters, the peer and a protected secret, no key yet",
                row.Algorithm == alg && row.Mode == CipherMode.CTR && row.Padding == PaddingMode.Iso10126 && row.PeerId == bob.Id && row.PeerLogin == bob.Login
                && row.SecretBlob != null && row.KeyBlob == null && row.MyPublicKey.Length == 256);
            check($"{tag}: the server shows a pending chat", (await alice.Api.GetChatAsync(id)).Value.State == ChatStates.Pending);
            check($"{tag}: the fingerprint is not available before the exchange is complete", await alice.Chats.GetFingerprintAsync(id) == null);

            var poll1 = await bob.Chats.PollOnceAsync();
            check($"{tag}: the invitee's poll finds the invitation", poll1.Succeeded && bob.Chats.Invitations.Any(i => i.ChatId == id && i.InitiatorLogin == alice.Login));
            int seen = Count(bob.Invitations);
            await bob.Chats.PollOnceAsync();
            check($"{tag}: the invitation event is raised once, not on every poll", Count(bob.Invitations) == seen && bob.Invitations.Count(i => i.ChatId == id) == 1);
            check($"{tag}: the invitee has no local row before accepting", await bob.Store.GetChatAsync(id) == null);

            var accepted = await bob.Chats.AcceptAsync(id);
            var brow = await bob.Store.GetChatAsync(id);
            check($"{tag}: accepting succeeds", accepted.IsOk);
            check($"{tag}: the invitee row is Active with a key and without any DH secret",
                brow.State == LocalChatState.Active && brow.Role == LocalChatRole.Invitee && brow.KeyBlob != null && brow.SecretBlob == null
                && brow.PeerId == alice.Id && brow.Algorithm == alg && brow.Mode == CipherMode.CTR && brow.Padding == PaddingMode.Iso10126);
            check($"{tag}: the invitation disappears from the list", !bob.Chats.Invitations.Any(i => i.ChatId == id));
            check($"{tag}: the server shows an active chat", (await bob.Api.GetChatAsync(id)).Value.State == ChatStates.Active);

            var arow = await alice.Store.GetChatAsync(id);
            check($"{tag}: before the initiator polls, he still waits", arow.State == LocalChatState.Pending);
            var poll2 = await alice.Chats.PollOnceAsync();
            arow = await alice.Store.GetChatAsync(id);
            check($"{tag}: the initiator's poll completes the exchange: Active, key stored, secret erased",
                poll2.Succeeded && poll2.Changes >= 1 && arow.State == LocalChatState.Active && arow.KeyBlob != null && arow.SecretBlob == null && SameBytes(arow.PeerPublicKey, brow.MyPublicKey));
            check($"{tag}: the 'activated' event is raised", Count(alice.Activated) >= 1 && alice.Activated.Contains(id));

            var (same, real) = await KeysEqual(alice, bob, id);
            check($"{tag}: both sides hold the same real 32-byte chat key", same && real);

            string fa = await alice.Chats.GetFingerprintAsync(id), fb = await bob.Chats.GetFingerprintAsync(id);
            check($"{tag}: both sides show the same fingerprint", !string.IsNullOrEmpty(fa) && fa == fb);

            int activated = Count(alice.Activated);
            await alice.Chats.PollOnceAsync();
            check($"{tag}: another poll changes nothing", Count(alice.Activated) == activated);

            var conA = await alice.Chats.ConnectAsync(id);
            var conB = await bob.Chats.ConnectAsync(id);
            var view = (await alice.Api.GetChatAsync(id)).Value;
            check($"{tag}: connecting sets both flags on the server", conA.IsOk && conB.IsOk && view.InitiatorConnected && view.PeerConnected);
            var disc = await bob.Chats.DisconnectAsync(id);
            check($"{tag}: disconnecting clears the flag", disc.IsOk && !(await alice.Api.GetChatAsync(id)).Value.PeerConnected);

            // закрывает инициатор
            Directory.CreateDirectory(Path.Combine(bob.Paths.IncomingDir(id), Guid.NewGuid().ToString("N")));
            var closed = await alice.Chats.CloseAsync(id);
            var acl = await alice.Store.GetChatAsync(id);
            check($"{tag}: closing succeeds and the local chat is Closed with the key erased", closed.IsOk && !closed.WillRetry && acl.State == LocalChatState.Closed && acl.KeyBlob == null && acl.SecretBlob == null);
            check($"{tag}: the server shows a closed chat", (await bob.Api.GetChatAsync(id)).Value.State == ChatStates.Closed);
            await bob.Chats.PollOnceAsync();
            var bcl = await bob.Store.GetChatAsync(id);
            check($"{tag}: the peer's poll closes the chat, erases the key and raises the event", bcl.State == LocalChatState.Closed && bcl.KeyBlob == null && bob.Closed.Any(c => c.Id == id));
            check($"{tag}: and half-received data of that chat is removed", !Directory.Exists(bob.Paths.IncomingDir(id)));
            var again = await alice.Chats.CloseAsync(id);
            check($"{tag}: closing an already closed chat is harmless", again.IsOk);
            var conClosed = await alice.Chats.ConnectAsync(id);
            check($"{tag}: a closed chat cannot be connected", !conClosed.IsOk && conClosed.ErrorCode == MessagingCodes.ChatNotActive);
        }

        // закрывает приглашённый
        var chat = await Established(alice, bob, check, "life[closed by invitee]");
        await bob.Chats.CloseAsync(chat.ChatId);
        await alice.Chats.PollOnceAsync();
        var a = await alice.Store.GetChatAsync(chat.ChatId);
        check("life: a chat closed by the invitee is closed for the initiator too, key erased", a.State == LocalChatState.Closed && a.KeyBlob == null && alice.Closed.Any(c => c.Id == chat.ChatId));

        // отклонение
        var inv = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        await bob.Chats.PollOnceAsync();
        var rej = await bob.Chats.RejectAsync(inv.Value.ChatId);
        check("life: rejecting succeeds and removes the invitation", rej.IsOk && !bob.Chats.Invitations.Any(i => i.ChatId == inv.Value.ChatId));
        await alice.Chats.PollOnceAsync();
        var ar = await alice.Store.GetChatAsync(inv.Value.ChatId);
        check("life: the initiator learns about the rejection: chat Closed, secret erased", ar.State == LocalChatState.Closed && ar.SecretBlob == null && alice.Closed.Any(c => c.Id == inv.Value.ChatId));

        // инициатор передумал до ответа
        var early = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.Twofish, CipherMode.CBC, PaddingMode.PKCS7);
        await bob.Chats.PollOnceAsync();
        await alice.Chats.CloseAsync(early.Value.ChatId);
        var late = await bob.Chats.AcceptAsync(early.Value.ChatId);
        check("life: accepting a withdrawn invitation fails cleanly and leaves nothing behind", !late.IsOk && await bob.Store.GetChatAsync(early.Value.ChatId) == null);
        await bob.Chats.PollOnceAsync();
        check("life: and the withdrawn invitation disappears from the list", !bob.Chats.Invitations.Any(i => i.ChatId == early.Value.ChatId));
    }

    // 2. Отказы
    private static async Task RefusalChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); var carol = await env.UserAsync("carol");
        await Env.Befriend(alice, bob);

        var empty = await alice.Chats.CreateChatAsync("  ", CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        check("refusals: an empty login is refused before any request", !empty.IsOk && empty.ErrorCode == ChatCodes.InvalidInput && alice.Net.Requests == 2 + 1);   // регистрация и вход, больше ничего
        var ghost = await alice.Chats.CreateChatAsync("nobody_here", CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        check("refusals: an unknown peer is refused by the server and nothing is stored", !ghost.IsOk && (await alice.Store.GetChatsAsync()).Count == 0);
        var self = await alice.Chats.CreateChatAsync(alice.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        check("refusals: a chat with yourself is refused", !self.IsOk && (await alice.Store.GetChatsAsync()).Count == 0);

        var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        var own = await alice.Chats.AcceptAsync(made.Value.ChatId);
        check("refusals: the initiator cannot accept his own invitation", !own.IsOk && own.ErrorCode == ChatCodes.NotInvitee && (await alice.Store.GetChatAsync(made.Value.ChatId)).State == LocalChatState.Pending);
        var stranger = await carol.Chats.AcceptAsync(made.Value.ChatId);
        check("refusals: a stranger cannot accept someone else's invitation", !stranger.IsOk && await carol.Store.GetChatAsync(made.Value.ChatId) == null);
        var strangerClose = await carol.Chats.CloseAsync(made.Value.ChatId);
        check("refusals: closing a chat that is not in the local base is refused", !strangerClose.IsOk && strangerClose.ErrorCode == ChatCodes.NotFound);
        var unknown = await bob.Chats.AcceptAsync(Guid.NewGuid());
        check("refusals: accepting an unknown chat is refused", !unknown.IsOk);
        var conPending = await alice.Chats.ConnectAsync(made.Value.ChatId);
        check("refusals: a pending chat cannot be connected", !conPending.IsOk && conPending.ErrorCode == MessagingCodes.ChatNotActive);
        var conUnknown = await alice.Chats.ConnectAsync(Guid.NewGuid());
        check("refusals: an unknown chat cannot be connected", !conUnknown.IsOk && conUnknown.ErrorCode == ChatCodes.NotFound);

        // дважды принять
        await bob.Chats.PollOnceAsync();
        var ok = await bob.Chats.AcceptAsync(made.Value.ChatId);
        var twice = await bob.Chats.AcceptAsync(made.Value.ChatId);
        check("refusals: accepting twice is refused and does not damage the first", ok.IsOk && !twice.IsOk && (await bob.Store.GetChatAsync(made.Value.ChatId)).State == LocalChatState.Active);

        // сеанс закончился
        var gone = await env.UserAsync("gone");
        gone.Session.End(SessionEndReason.LoggedOut);
        var noSession = await gone.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        var noPoll = await gone.Chats.PollOnceAsync();
        check("refusals: without a session creating a chat and polling are refused cleanly", !noSession.IsOk && noSession.ErrorCode == ApiCodes.Unauthorized && !noPoll.Succeeded);

        // параметры чата
        var options = false;
        try { new ChatServiceOptions { PollInterval = TimeSpan.Zero }.Validate(); } catch (InvalidOperationException) { options = true; }
        check("refusals: a zero polling interval is refused", options);
    }

    // 3. Сбои
    private static async Task FaultChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();

        // 3.1 сервер создал чат, а сохранить его у себя не удалось
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            alice.Store.FailAddChat = true;
            var r = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
            check("faults: a local save failure is reported as a local error", !r.IsOk && r.ErrorCode == ChatCodes.LocalError);
            await bob.Chats.PollOnceAsync();
            var list = (await bob.Api.GetChatsAsync()).Value;
            check("faults: the invitation that could not be stored is withdrawn on the server", list.All(c => c.State == ChatStates.Closed) && bob.Chats.Invitations.Count == 0);
            alice.Store.FailAddChat = false;
        }

        // 3.2 принятие: связь пропала ДО отправки B
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
            Guid id = made.Value.ChatId;
            await bob.Chats.PollOnceAsync();
            bob.Net.Decide = r => r.RequestUri.AbsolutePath.EndsWith("/accept") ? Fault.FailBefore : Fault.None;
            var acc = await bob.Chats.AcceptAsync(id);
            var row = await bob.Store.GetChatAsync(id);
            check("faults: accept without connection: the key stays, the result says it will retry", !acc.IsOk && acc.WillRetry && row != null && row.State == LocalChatState.Active && row.KeyBlob != null);
            check("faults: the server still sees a pending chat", (await alice.Api.GetChatAsync(id)).Value.State == ChatStates.Pending);
            bob.Net.Decide = _ => Fault.None;
            var poll = await bob.Chats.PollOnceAsync();
            check("faults: the next poll sends B again", poll.Succeeded && (await alice.Api.GetChatAsync(id)).Value.State == ChatStates.Active);
            await alice.Chats.PollOnceAsync();
            var (same, real) = await KeysEqual(alice, bob, id);
            check("faults: after the repair both sides have the same key", same && real);
        }

        // 3.3 принятие: сервер принял, а ответ потерялся
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.Twofish, CipherMode.CBC, PaddingMode.PKCS7);
            Guid id = made.Value.ChatId;
            await bob.Chats.PollOnceAsync();
            bob.Net.Decide = r => r.RequestUri.AbsolutePath.EndsWith("/accept") ? Fault.FailAfter : Fault.None;
            var acc = await bob.Chats.AcceptAsync(id);
            bob.Net.Decide = _ => Fault.None;
            check("faults: a lost accept response is treated as 'will retry', nothing is rolled back", !acc.IsOk && acc.WillRetry && (await bob.Store.GetChatAsync(id)).State == LocalChatState.Active);
            await bob.Chats.PollOnceAsync();
            await alice.Chats.PollOnceAsync();
            var (same, real) = await KeysEqual(alice, bob, id);
            check("faults: the chat works anyway and the keys match", same && real && (await alice.Api.GetChatAsync(id)).Value.State == ChatStates.Active);
        }

        // 3.3b принятие: сервер ясно отказал -> откат, ключ не нужен
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
            Guid id = made.Value.ChatId;
            await bob.Chats.PollOnceAsync();
            bob.Net.Rewrite = (req, resp) => Task.FromResult(req.RequestUri.AbsolutePath.EndsWith("/accept")
                ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"code\":\"conflict\",\"message\":\"приглашение не действует\"}", System.Text.Encoding.UTF8, "application/json") }
                : resp);
            var acc = await bob.Chats.AcceptAsync(id);
            bob.Net.Rewrite = null;
            check("faults: a definite refusal on accept rolls back: no local chat, no retry, invitation gone",
                !acc.IsOk && !acc.WillRetry && acc.ErrorCode == "conflict" && await bob.Store.GetChatAsync(id) == null && !bob.Chats.Invitations.Any(i => i.ChatId == id));
        }

        // 3.4 закрытие без связи
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var chat = await Established(alice, bob, check, "faults[close]");
            alice.Net.Decide = r => r.RequestUri.AbsolutePath.EndsWith("/close") ? Fault.FailBefore : Fault.None;
            var c = await alice.Chats.CloseAsync(chat.ChatId);
            var row = await alice.Store.GetChatAsync(chat.ChatId);
            check("faults: closing without connection still erases the key locally and says it will retry", c.WillRetry && row.State == LocalChatState.Closed && row.KeyBlob == null);
            check("faults: the server does not know yet", (await bob.Api.GetChatAsync(chat.ChatId)).Value.State == ChatStates.Active);
            alice.Net.Decide = _ => Fault.None;
            await alice.Chats.PollOnceAsync();
            check("faults: the next poll closes the chat on the server", (await bob.Api.GetChatAsync(chat.ChatId)).Value.State == ChatStates.Closed);
        }

        // 3.5 опрос без связи ничего не закрывает
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var chat = await Established(alice, bob, check, "faults[poll]");
            alice.Net.Decide = _ => Fault.FailBefore;
            var p1 = await alice.Chats.PollOnceAsync();
            alice.Net.Decide = r => Fault.None;
            check("faults: a failed poll reports the error and changes nothing", !p1.Succeeded && p1.ErrorCode == ApiCodes.Network && (await alice.Store.GetChatAsync(chat.ChatId)).State == LocalChatState.Active);
            alice.Net.Decide = r => r.Method == HttpMethod.Get ? Fault.FailAfter : Fault.None;
            var p2 = await alice.Chats.PollOnceAsync();
            alice.Net.Decide = _ => Fault.None;
            check("faults: a lost poll response does not close chats either", !p2.Succeeded && (await alice.Store.GetChatAsync(chat.ChatId)).State == LocalChatState.Active);
            // сервер отвечает мусором вместо списка
            alice.Net.Rewrite = (_, resp) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>не json</html>", System.Text.Encoding.UTF8, "text/html") });
            var p3 = await alice.Chats.PollOnceAsync();
            alice.Net.Rewrite = null;
            check("faults: an unreadable answer is an error, not 'no chats'", !p3.Succeeded && (await alice.Store.GetChatAsync(chat.ChatId)).State == LocalChatState.Active);
            var p4 = await alice.Chats.PollOnceAsync();
            check("faults: and everything is fine again when the connection is back", p4.Succeeded && (await alice.Store.GetChatAsync(chat.ChatId)).State == LocalChatState.Active);
        }

        // 3.6 чат пропал с сервера
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var chat = await Established(alice, bob, check, "faults[vanished]");
            alice.Net.Rewrite = async (req, resp) =>
            {
                if (req.Method != HttpMethod.Get || req.RequestUri.AbsolutePath != "/chats") return resp;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") };
            };
            await alice.Chats.PollOnceAsync();
            alice.Net.Rewrite = null;
            var row = await alice.Store.GetChatAsync(chat.ChatId);
            check("faults: a chat that is no longer in the server's list is closed locally (rule D4)", row.State == LocalChatState.Closed && row.KeyBlob == null);
        }

        // 3.7 недопустимое B от «собеседника»
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
            await bob.Chats.PollOnceAsync(); await bob.Chats.AcceptAsync(made.Value.ChatId);
            alice.Net.Rewrite = async (req, resp) =>
            {
                if (req.Method != HttpMethod.Get || req.RequestUri.AbsolutePath != "/chats") return resp;
                var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
                foreach (var c in node.AsArray()) { var bad = new byte[256]; bad[255] = 1; c["peerPublicKey"] = Convert.ToBase64String(bad); }   // B = 1: недопустимо
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
            };
            await alice.Chats.PollOnceAsync();
            alice.Net.Rewrite = null;
            var row = await alice.Store.GetChatAsync(made.Value.ChatId);
            check("faults: an invalid public value from the peer cancels the exchange: no key, secret erased, chat closed", row.State == LocalChatState.Closed && row.KeyBlob == null && row.SecretBlob == null);
            check("faults: the user is told why", alice.Closed.Any(c => c.Id == made.Value.ChatId && c.Reason.Contains("недопустим")));
            check("faults: the chat is closed on the server too", (await bob.Api.GetChatAsync(made.Value.ChatId)).Value.State == ChatStates.Closed);
        }

        // 3.8 сирота на сервере (создали, а у нас записи нет)
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var orphan = await alice.Api.CreateChatAsync(new CreateChatRequest(bob.Login, "RC6", "CBC", "PKCS7", ChatConstants.DhGroupModp2048, new byte[256].Select((_, i) => (byte)(i == 255 ? 2 : 0)).ToArray()));
            check("faults: a chat created behind the service's back is on the server", orphan.IsOk);
            await alice.Chats.PollOnceAsync();
            check("faults: the poll withdraws such an orphaned invitation", (await alice.Api.GetChatAsync(orphan.Value.ChatId)).Value.State == ChatStates.Closed);
        }

        // 3.9 перезапуск программы посередине обмена
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
            alice.Chats.Dispose();                                                                    // программа закрыта
            await bob.Chats.PollOnceAsync(); await bob.Chats.AcceptAsync(made.Value.ChatId);
            var alice2 = new ChatService(alice.Api, alice.Store, alice.Keys, alice.Session, alice.Receive, new ChatServiceOptions { PollInterval = TimeSpan.FromMilliseconds(30) });
            await alice2.PollOnceAsync();
            var row = await alice.Store.GetChatAsync(made.Value.ChatId);
            var (same, real) = await KeysEqual(alice, bob, made.Value.ChatId);
            check("faults: after a restart a new service finishes the exchange from the saved state", row.State == LocalChatState.Active && same && real);
            alice2.Dispose();
        }

        // 3.10 параллельные опросы
        {
            var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);
            var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
            await bob.Chats.PollOnceAsync(); await bob.Chats.AcceptAsync(made.Value.ChatId);
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => alice.Chats.PollOnceAsync()));
            var (same, real) = await KeysEqual(alice, bob, made.Value.ChatId);
            check("faults: eight polls at once do not fight over the exchange", results.All(r => r.Succeeded) && same && real && alice.Activated.Count(x => x == made.Value.ChatId) == 1);
        }
    }

    // 4. Фоновый опрос
    private static async Task PollingChecks(Action<string, bool> check)
    {
        await using var env = await Env.StartAsync();
        var alice = await env.UserAsync("alice"); var bob = await env.UserAsync("bob"); await Env.Befriend(alice, bob);

        alice.Chats.StartPolling(); alice.Chats.StartPolling();
        bob.Chats.StartPolling();
        var made = await alice.Chats.CreateChatAsync(bob.Login, CipherAlgorithm.RC6, CipherMode.CBC, PaddingMode.PKCS7);
        Guid id = made.Value.ChatId;
        check("polling: the invitation appears by itself", await Until(() => bob.Chats.Invitations.Any(i => i.ChatId == id)));
        await bob.Chats.AcceptAsync(id);
        check("polling: the initiator's chat becomes active by itself", await Until(() => Count(alice.Activated) > 0 && alice.Activated.Contains(id)));
        var (same, real) = await KeysEqual(alice, bob, id);
        check("polling: and the keys match", same && real);
        check("polling: the 'changed' event was raised for the list", alice.ChatsChangedCount > 0 && bob.ChatsChangedCount > 0);
        await bob.Chats.CloseAsync(id);
        check("polling: a chat closed by the peer is closed here by itself", await Until(() => alice.Closed.Any(c => c.Id == id)));

        int before = alice.Net.Requests;
        await alice.Chats.StopPollingAsync();
        await Task.Delay(150);
        int mid = alice.Net.Requests;
        await Task.Delay(150);
        check("polling: after stopping no more requests are made", alice.Net.Requests == mid && mid >= before);
        await alice.Chats.StopPollingAsync();
        check("polling: stopping twice is harmless", true);

        // конец сеанса останавливает опрос
        var carol = await env.UserAsync("carol");
        carol.Chats.StartPolling();
        await Task.Delay(120);
        carol.Session.End(SessionEndReason.Expired);
        await Task.Delay(200);
        int c1 = carol.Net.Requests;
        await Task.Delay(200);
        check("polling: when the session ends the polling stops", carol.Net.Requests == c1);

        // опрос переживает сбои
        var dave = await env.UserAsync("dave");
        dave.Net.Decide = _ => Fault.FailBefore;
        dave.Chats.StartPolling();
        await Task.Delay(250);
        int failing = dave.Net.Requests;
        dave.Net.Decide = _ => Fault.None;
        check("polling: it keeps trying while the server is unreachable", failing >= 3);
        await Task.Delay(250);
        check("polling: and carries on after the connection returns", dave.Net.Requests > failing);
        await dave.Chats.StopPollingAsync();
    }

    // 5. FragmentIngress
    private sealed class FakeHandler : IFragmentHandler
    {
        public readonly List<IncomingFragment> Seen = new();
        public Func<IncomingFragment, FragmentOutcome> Decide = _ => FragmentOutcome.Ack;
        public SemaphoreSlim Gate;     // если задан, обработка ждёт его
        public Task<FragmentOutcome> OnFragmentAsync(IncomingFragment f, CancellationToken ct = default) => Run(f, ct);
        private async Task<FragmentOutcome> Run(IncomingFragment f, CancellationToken ct)
        {
            if (Gate != null) await Gate.WaitAsync(ct);
            lock (Seen) Seen.Add(f);
            return Decide(f);
        }
    }

    private static FragmentPush Push(int index = 0, Guid? delivery = null) =>
        new(delivery ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), index, 5, 1, new byte[16], new byte[0], new byte[] { 1, 2, 3 });

    private static async Task IngressChecks(Action<string, bool> check)
    {
        // подтверждение и порядок
        {
            var h = new FakeHandler(); var acks = new List<Guid>();
            await using var ing = new FragmentIngress(h, (id, _) => { lock (acks) acks.Add(id); return Task.CompletedTask; });
            ing.Start();
            var pushes = Enumerable.Range(0, 20).Select(i => Push(i)).ToList();
            foreach (var p in pushes) ing.Enqueue(p);
            check("ingress: every fragment is acknowledged", await Until(() => Count(acks) == 20));
            check("ingress: in the order they arrived", acks.SequenceEqual(pushes.Select(p => p.DeliveryId)));
            check("ingress: counters add up", ing.Enqueued == 20 && ing.Processed == 20 && ing.Acknowledged == 20 && ing.Retried == 0 && ing.Dropped == 0);
            var first = h.Seen[0];
            check("ingress: the handler gets all the fields of the push", first.ChatId == pushes[0].ChatId && first.MessageId == pushes[0].MessageId && first.SenderId == pushes[0].SenderId
                && first.Index == 0 && first.Total == 5 && first.Version == 1 && first.Iv.Length == 16 && first.Payload.SequenceEqual(new byte[] { 1, 2, 3 }));
            ing.Start();
            check("ingress: starting twice is harmless", true);
        }
        // Retry: подтверждения нет
        {
            var h = new FakeHandler { Decide = f => f.Index % 2 == 0 ? FragmentOutcome.Ack : FragmentOutcome.Retry };
            var acks = new List<Guid>();
            await using var ing = new FragmentIngress(h, (id, _) => { lock (acks) acks.Add(id); return Task.CompletedTask; });
            ing.Start();
            var pushes = Enumerable.Range(0, 10).Select(i => Push(i)).ToList();
            foreach (var p in pushes) ing.Enqueue(p);
            await Until(() => ing.Processed == 10);
            check("ingress: a fragment the pipeline could not keep is NOT acknowledged, so the server resends it",
                Count(acks) == 5 && acks.All(a => pushes.First(p => p.DeliveryId == a).Index % 2 == 0) && ing.Retried == 5);
        }
        // исключение обработчика
        {
            var h = new FakeHandler { Decide = f => f.Index == 1 ? throw new InvalidOperationException("тест") : FragmentOutcome.Ack };
            var acks = new List<Guid>(); var errors = new List<Exception>();
            await using var ing = new FragmentIngress(h, (id, _) => { lock (acks) acks.Add(id); return Task.CompletedTask; }) { ErrorReported = e => { lock (errors) errors.Add(e); } };
            ing.Start();
            var pushes = Enumerable.Range(0, 4).Select(i => Push(i)).ToList();
            foreach (var p in pushes) ing.Enqueue(p);
            await Until(() => Count(acks) == 3);
            check("ingress: an exception in the handler does not stop the work and the fragment is not acknowledged",
                Count(acks) == 3 && !acks.Contains(pushes[1].DeliveryId) && ing.Errors == 1 && Count(errors) == 1);
        }
        // сбой подтверждения
        {
            var h = new FakeHandler(); int calls = 0;
            await using var ing = new FragmentIngress(h, (id, _) => { if (Interlocked.Increment(ref calls) == 2) throw new IOException("связь пропала"); return Task.CompletedTask; });
            ing.Start();
            for (int i = 0; i < 5; i++) ing.Enqueue(Push(i));
            await Until(() => ing.Processed == 5);
            await Task.Delay(50);
            check("ingress: a failed acknowledgement is counted and the next fragments still go through", ing.AckFailures == 1 && ing.Acknowledged == 4 && calls == 5);
        }
        // переполнение очереди
        {
            var h = new FakeHandler { Gate = new SemaphoreSlim(0) }; var acks = new List<Guid>();
            await using var ing = new FragmentIngress(h, (id, _) => { lock (acks) acks.Add(id); return Task.CompletedTask; }, capacity: 3);
            ing.Start();
            var accepted = new List<bool>();
            for (int i = 0; i < 10; i++) { accepted.Add(ing.Enqueue(Push(i))); await Task.Delay(5); }
            check("ingress: a full queue refuses new fragments instead of growing without limit", accepted.Count(a => a) <= 4 && accepted.Count(a => !a) >= 6 && ing.Dropped >= 6);
            h.Gate.Release(100);
            await Until(() => ing.Processed == ing.Enqueued);
            check("ingress: the refused fragments are never acknowledged (the server will resend them)", Count(acks) == (int)ing.Enqueued);
        }
        // остановка с ожидающей очередью
        {
            var h = new FakeHandler { Gate = new SemaphoreSlim(0) }; var acks = new List<Guid>();
            var ing = new FragmentIngress(h, (id, _) => { lock (acks) acks.Add(id); return Task.CompletedTask; });
            ing.Start();
            for (int i = 0; i < 5; i++) ing.Enqueue(Push(i));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await ing.DisposeAsync();
            check("ingress: stopping does not hang on a busy handler and acknowledges nothing", sw.ElapsedMilliseconds < 3000 && Count(acks) == 0);
            check("ingress: after stopping nothing is accepted", !ing.Enqueue(Push()));
            await ing.DisposeAsync();
            check("ingress: stopping twice is harmless", true);
        }
        {
            var h = new FakeHandler();
            await using var ing = new FragmentIngress(h, (_, _) => Task.CompletedTask);
            check("ingress: a null push is refused", !ing.Enqueue(null));
            bool a = false, b = false, c = false;
            try { new FragmentIngress(null, (_, _) => Task.CompletedTask); } catch (ArgumentNullException) { a = true; }
            try { new FragmentIngress(h, null); } catch (ArgumentNullException) { b = true; }
            try { new FragmentIngress(h, (_, _) => Task.CompletedTask, 0); } catch (ArgumentOutOfRangeException) { c = true; }
            check("ingress: the constructor refuses missing parts and a zero capacity", a && b && c);
        }
    }

    // 6. RealtimeClient
    private static async Task RealtimeStartChecks(Action<string, bool> check)
    {
        bool bad1 = false, bad2 = false, bad3 = false;
        try { new RealtimeOptions { RetryDelays = Array.Empty<TimeSpan>() }.Validate(); } catch (InvalidOperationException) { bad1 = true; }
        try { new RealtimeOptions { IngressCapacity = 0 }.Validate(); } catch (InvalidOperationException) { bad2 = true; }
        try { new RealtimeOptions { RetryDelays = new[] { TimeSpan.FromSeconds(-1) } }.Validate(); } catch (InvalidOperationException) { bad3 = true; }
        check("realtime: nonsense options are refused", bad1 && bad2 && bad3);

        var session = new AppSession(); var handler = new FakeHandler();
        bool n1 = false, n2 = false, n3 = false;
        try { new RealtimeClient(null, session, handler); } catch (ArgumentNullException) { n1 = true; }
        try { new RealtimeClient(new Uri("http://x/"), null, handler); } catch (ArgumentNullException) { n2 = true; }
        try { new RealtimeClient(new Uri("http://x/"), session, null); } catch (ArgumentNullException) { n3 = true; }
        check("realtime: the constructor refuses missing parts", n1 && n2 && n3);

        // без сеанса соединение не пытается подключиться и не падает
        await using (var client = new RealtimeClient(new Uri("http://127.0.0.1:1/"), session, handler))
        {
            var states = new List<RealtimeState>();
            client.StateChanged += (_, s) => { lock (states) states.Add(s); };
            check("realtime: the initial state is 'disconnected'", client.State == RealtimeState.Disconnected);
            client.Start(); client.Start();
            await Task.Delay(200);
            check("realtime: without a session it stays disconnected and does not crash", client.State == RealtimeState.Disconnected && Count(states) == 0);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await client.StopAsync();
            check("realtime: stopping is quick and leaves it disconnected", sw.ElapsedMilliseconds < 3000 && client.State == RealtimeState.Disconnected);
            await client.StopAsync();
            check("realtime: stopping twice is harmless", true);
        }
        {
            var s2 = new AppSession();
            var client = new RealtimeClient(new Uri("http://127.0.0.1:1/"), s2, handler);
            client.Start();
            await client.DisposeAsync(); await client.DisposeAsync();
            bool refused = false;
            try { client.Start(); } catch (ObjectDisposedException) { refused = true; }
            check("realtime: after disposal it cannot be started again", refused);
        }
    }
}
