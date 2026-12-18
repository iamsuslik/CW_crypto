using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Contacts;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;
using MyCryptoProject.Core.Messaging;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.Abstractions;
using MyCryptoProject.Server.Data.Entities;
using MyCryptoProject.Server.Data.InMemory;
using MyCryptoProject.Server.Messaging;
using MyCryptoProject.Server.Services;
using AppPad = MyCryptoProject.Core.Enums.PaddingMode;

public static partial class FragmentChecks
{
    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    private static readonly byte[] DhKey = new DiffieHellman(DhGroup.Modp2048).GetPublicKeyBytes();   // допустимое открытое значение

    private static bool Same(byte[] a, byte[] b) => a != null && b != null && a.AsSpan().SequenceEqual(b);

    private static byte[] Rnd(int n, int seed)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 4000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    private static async Task<bool> Never(Func<bool> condition, int ms = 200)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return false;
            await Task.Delay(10);
        }
        return !condition();
    }

    private static FragmentEnvelope Env(Guid chat, Guid sender, int index, int total, byte[] payload, Guid? message = null)
        => new(chat, message ?? Guid.NewGuid(), sender, index, total, 1, Array.Empty<byte>(), Array.Empty<byte>(), payload);

    private static BrokerOptions Fast(Action<BrokerOptions> tweak = null)
    {
        var o = new BrokerOptions { RedeliveryDelayMs = 10 };
        tweak?.Invoke(o);
        return o;
    }


    private static string Describe(Exception ex)
    {
        string text = ex.GetType().Name + ": " + ex.Message;
        for (Exception inner = ex.InnerException; inner != null; inner = inner.InnerException)
            text += " | inner " + inner.GetType().Name + ": " + inner.Message;
        return text;
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        async Task Guard(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) { check("fragment checks section '" + name + "' threw " + Describe(ex), false); }
        }

        await Guard("broker", () => BrokerChecks(check));
        await Guard("options", () => OptionsChecks(check));
        await Guard("service", () => ServiceChecks(check));
        await Guard("delivery", () => DeliveryChecks(check));
        await Guard("http and hub", () => HttpHubChecks(check));
    }

    private static async Task BrokerChecks(Action<string, bool> check)
    {
        Guid chat = Guid.NewGuid(), alice = Guid.NewGuid(), bob = Guid.NewGuid();

        // публикация и очереди
        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            check("fragment broker: publish into a missing queue -> QueueMissing", b.Publish(Env(chat, alice, 0, 1, new byte[10]), bob) == PublishResult.QueueMissing);
            b.EnsureChatQueues(chat, new[] { alice, bob });
            check("fragment broker: both queues created", b.QueueExists(chat, alice) && b.QueueExists(chat, bob));
            check("fragment broker: publish -> Accepted", b.Publish(Env(chat, alice, 0, 1, new byte[10]), bob) == PublishResult.Accepted);
            check("fragment broker: message lies in the recipient's queue only", b.ReadyCount(chat, bob) == 1 && b.ReadyCount(chat, alice) == 0);
            b.EnsureChatQueues(chat, new[] { alice, bob });
            check("fragment broker: repeated EnsureChatQueues keeps the content", b.ReadyCount(chat, bob) == 1);

            Guid otherChat = Guid.NewGuid();
            b.EnsureChatQueues(otherChat, new[] { alice, bob });
            check("fragment broker: queues of different chats are separate", b.ReadyCount(otherChat, bob) == 0);

            b.DeleteChatQueues(chat, new[] { alice, bob });
            check("fragment broker: delete removes queues with their content", !b.QueueExists(chat, bob) && b.ReadyCount(chat, bob) == -1);
            check("fragment broker: after delete publish -> QueueMissing", b.Publish(Env(chat, alice, 0, 1, new byte[10]), bob) == PublishResult.QueueMissing);
            b.DeleteChatQueues(chat, new[] { alice, bob });
            check("fragment broker: deleting twice is harmless", true);
            check("fragment broker: other chat unaffected by delete", b.QueueExists(otherChat, bob));
        }

        // потребление  подтверждение, порядок, повторная выдача
        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            var seen = new ConcurrentQueue<int>();
            for (int i = 0; i < 5; i++) b.Publish(Env(chat, alice, i, 5, new byte[4]), bob);

            using var sub = b.Subscribe(chat, bob, (f, ct) => { seen.Enqueue(f.Index); return Task.FromResult(true); }, CancellationToken.None);
            await Eventually(() => seen.Count == 5);
            check("fragment broker: delivered in publishing order", seen.SequenceEqual(new[] { 0, 1, 2, 3, 4 }));
            check("fragment broker: acknowledged messages are removed", await Eventually(() => b.ReadyCount(chat, bob) == 0));
            await Never(() => seen.Count > 5, 100);
            check("fragment broker: nothing is delivered twice after the acknowledgement", seen.Count == 5);

            b.Publish(Env(chat, alice, 7, 8, new byte[4]), bob);
            check("fragment broker: live subscriber gets a later message", await Eventually(() => seen.Count == 6 && seen.Last() == 7));
        }

        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            var seen = new ConcurrentQueue<int>();
            int attempts0 = 0;
            for (int i = 0; i < 3; i++) b.Publish(Env(chat, alice, i, 3, new byte[4]), bob);

            using var sub = b.Subscribe(chat, bob, (f, ct) =>
            {
                seen.Enqueue(f.Index);
                if (f.Index == 0 && Interlocked.Increment(ref attempts0) <= 2) return Task.FromResult(false);   // два отказа подряд
                return Task.FromResult(true);
            }, CancellationToken.None);

            check("fragment broker: refused delivery is repeated and order is kept",
                await Eventually(() => seen.Count == 5) && seen.SequenceEqual(new[] { 0, 0, 0, 1, 2 }));
            check("fragment broker: everything is removed in the end", await Eventually(() => b.ReadyCount(chat, bob) == 0));
        }

        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            int calls = 0;
            b.Publish(Env(chat, alice, 0, 1, new byte[4]), bob);
            using var sub = b.Subscribe(chat, bob, (f, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1) throw new IOException("client vanished");
                return Task.FromResult(true);
            }, CancellationToken.None);
            check("fragment broker: exception in the consumer means 'not delivered' (repeat, no loss)",
                await Eventually(() => calls == 2) && await Eventually(() => b.ReadyCount(chat, bob) == 0));
        }

        // отключение потребителя возвращает неподтверждённое в очередь
        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            b.Publish(Env(chat, alice, 3, 4, new byte[4]), bob);
            int started = 0;
            var sub = b.Subscribe(chat, bob, async (f, ct) =>
            {
                Interlocked.Increment(ref started);
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                return false;
            }, CancellationToken.None);
            await Eventually(() => started == 1);
            check("fragment broker: message in flight is not in the ready list", b.ReadyCount(chat, bob) == 0);
            sub.Dispose();
            check("fragment broker: unsubscribing returns the unacknowledged message", await Eventually(() => b.ReadyCount(chat, bob) == 1));

            var got = new ConcurrentQueue<int>();
            using var sub2 = b.Subscribe(chat, bob, (f, ct) => { got.Enqueue(f.Index); return Task.FromResult(true); }, CancellationToken.None);
            check("fragment broker: a new subscriber receives the returned message", await Eventually(() => got.Count == 1 && got.TryPeek(out int first) && first == 3));
        }

        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            b.Publish(Env(chat, alice, 0, 1, new byte[4]), bob);
            var release = new TaskCompletionSource<bool>();
            int started = 0;
            var sub = b.Subscribe(chat, bob, async (f, ct) => { Interlocked.Increment(ref started); return await release.Task; }, CancellationToken.None);
            await Eventually(() => started == 1);
            sub.Dispose();
            release.SetResult(true);
            check("fragment broker: an acknowledgement after disconnecting does not delete the message", await Eventually(() => b.ReadyCount(chat, bob) == 1));
        }

        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            for (int i = 0; i < 6; i++) b.Publish(Env(chat, alice, i, 6, new byte[4]), bob);
            int running = 0, maxRunning = 0, done = 0;
            using var sub = b.Subscribe(chat, bob, async (f, ct) =>
            {
                int now = Interlocked.Increment(ref running);
                lock (b) maxRunning = Math.Max(maxRunning, now);
                await Task.Delay(15);
                Interlocked.Decrement(ref running);
                Interlocked.Increment(ref done);
                return true;
            }, CancellationToken.None);
            await Eventually(() => Volatile.Read(ref done) == 6);
            check("fragment broker: one queue is served strictly one message at a time", maxRunning == 1);
        }

        // удаление очереди останавливает потребителя
        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            int calls = 0;
            using var sub = b.Subscribe(chat, bob, (f, ct) => { Interlocked.Increment(ref calls); return Task.FromResult(true); }, CancellationToken.None);
            b.DeleteChatQueues(chat, new[] { bob });
            b.EnsureChatQueues(chat, new[] { bob });
            b.Publish(Env(chat, alice, 0, 1, new byte[4]), bob);
            check("fragment broker: a consumer of a deleted queue is stopped", await Never(() => Volatile.Read(ref calls) > 0, 150) && b.ReadyCount(chat, bob) == 1);
        }

        // предел размера очереди и срок жизни
        using (var b = new InMemoryFragmentBroker(Options.Create(Fast(o => o.MaxQueueBytes = 1024))))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            check("fragment broker: first message fits", b.Publish(Env(chat, alice, 0, 3, new byte[600]), bob) == PublishResult.Accepted);
            check("fragment broker: message that exceeds the limit -> QueueFull", b.Publish(Env(chat, alice, 1, 3, new byte[600]), bob) == PublishResult.QueueFull);
            check("fragment broker: a smaller message still fits", b.Publish(Env(chat, alice, 2, 3, new byte[400]), bob) == PublishResult.Accepted);
            check("fragment broker: exactly the limit is allowed, one byte more is not",
                b.Publish(Env(chat, alice, 2, 3, new byte[24]), bob) == PublishResult.Accepted
                && b.Publish(Env(chat, alice, 2, 3, new byte[1]), bob) == PublishResult.QueueFull);

            var got = new ConcurrentQueue<int>();
            using var sub = b.Subscribe(chat, bob, (f, ct) => { got.Enqueue(f.Index); return Task.FromResult(true); }, CancellationToken.None);
            await Eventually(() => b.ReadyCount(chat, bob) == 0);
            check("fragment broker: after the recipient reads, the queue accepts again", b.Publish(Env(chat, alice, 1, 3, new byte[600]), bob) == PublishResult.Accepted);
        }

        var time = new FakeTime();
        using (var b = new InMemoryFragmentBroker(Options.Create(Fast(o => o.MessageTtlMs = 60_000)), time))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            b.Publish(Env(chat, alice, 0, 2, new byte[4]), bob);
            time.Advance(TimeSpan.FromSeconds(40));
            b.Publish(Env(chat, alice, 1, 2, new byte[4]), bob);
            check("fragment broker: nothing expired yet", b.ReadyCount(chat, bob) == 2);
            time.Advance(TimeSpan.FromSeconds(30));
            check("fragment broker: only the old message has expired", b.ReadyCount(chat, bob) == 1);
            time.Advance(TimeSpan.FromSeconds(60));
            check("fragment broker: the second message expires too", b.ReadyCount(chat, bob) == 0);
        }

        // параллельная публикация
        using (var b = new InMemoryFragmentBroker(Options.Create(Fast())))
        {
            b.EnsureChatQueues(chat, new[] { bob });
            int ok = 0;
            await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
            {
                for (int i = 0; i < 100; i++)
                    if (b.Publish(Env(chat, alice, i, 100, new byte[8]), bob) == PublishResult.Accepted) Interlocked.Increment(ref ok);
            })));
            var count = new ConcurrentBag<int>();
            using var sub = b.Subscribe(chat, bob, (f, ct) => { count.Add(f.Index); return Task.FromResult(true); }, CancellationToken.None);
            check("fragment broker: 800 concurrent publishes are all accepted and all delivered once",
                ok == 800 && await Eventually(() => count.Count == 800, 10000));
        }
    }

    private static async Task OptionsChecks(Action<string, bool> check)
    {
        check("fragment options: defaults are valid", new FragmentOptions().IsValid(out _) && new BrokerOptions().IsValid(out _));
        check("fragment options: defaults match the assignment (256 KiB, 2048 fragments = 512 MiB)",
            new FragmentOptions().MaxPayloadBytes == 262144 && new FragmentOptions().MaxFragmentsPerMessage == 2048);
        check("fragment options: body limit leaves room for base64", new FragmentOptions().MaxRequestBodyBytes > 262144 * 4 / 3);
        check("fragment options: hub send buffer holds a whole base64 fragment", new FragmentOptions().HubSendBufferBytes > 262144 * 4 / 3);
        foreach (var bad in new Action<FragmentOptions>[] { o => o.MaxPayloadBytes = 0, o => o.MaxFragmentsPerMessage = 0, o => o.AckTimeoutMs = 1 })
        {
            var o = new FragmentOptions();
            bad(o);
            check("fragment options: invalid value rejected", !o.IsValid(out string e) && !string.IsNullOrEmpty(e));
        }
        foreach (var bad in new Action<BrokerOptions>[] { o => o.Provider = "Kafka", o => o.MaxQueueBytes = 1, o => o.PrefetchCount = 0, o => o.MessageTtlMs = 1 })
        {
            var o = new BrokerOptions();
            bad(o);
            check("broker options: invalid value rejected", !o.IsValid(out string e) && !string.IsNullOrEmpty(e));
        }
        check("broker options: provider name is case-insensitive", new BrokerOptions { Provider = "inmemory" }.IsValid(out _));

        // неверные секции не дают серверу запуститься
        foreach (var (key, value) in new[] { ("Fragments:MaxPayloadBytes", "0"), ("Broker:Provider", "Kafka") })
        {
            bool refused = false;
            try
            {
                var bad = ServerHost.Build(Array.Empty<string>(), b =>
                {
                    b.WebHost.UseUrls("http://127.0.0.1:0");
                    b.Logging.ClearProviders();
                    b.Configuration[key] = value;
                    b.Services.AddInMemoryPersistence();
                });
                await bad.StartAsync();
                await bad.StopAsync();
            }
            catch (OptionsValidationException) { refused = true; }
            check($"fragment options: server refuses to start with {key} = {value}", refused);
        }
    }

    // FragmentService правила приёма
    private sealed class ScriptedBroker : IFragmentBroker
    {
        public readonly Queue<PublishResult> Results = new();
        public bool Throw;
        public int Publishes, Ensures;
        public void EnsureChatQueues(Guid chatId, IEnumerable<Guid> participantIds) => Ensures++;
        public void DeleteChatQueues(Guid chatId, IEnumerable<Guid> participantIds) { }
        public PublishResult Publish(FragmentEnvelope fragment, Guid recipientId)
        {
            Publishes++;
            if (Throw) throw new IOException("broker is down");
            return Results.Count > 0 ? Results.Dequeue() : PublishResult.Accepted;
        }
        public IDisposable Subscribe(Guid chatId, Guid recipientId, Func<FragmentEnvelope, CancellationToken, Task<bool>> deliver, CancellationToken ct)
            => new NoopDisposable();
        private sealed class NoopDisposable : IDisposable { public void Dispose() { } }
    }

    private sealed class SvcEnv
    {
        public readonly FakeTime Time = new();
        public readonly InMemoryUserStore Users = new();
        public readonly InMemoryContactStore Contacts = new();
        public readonly InMemoryChatStore Chats = new();
        public readonly IFragmentBroker Broker;
        public readonly ChatService Chat;
        public readonly FragmentService Frag;

        public SvcEnv(IFragmentBroker broker = null, FragmentOptions options = null)
        {
            Broker = broker ?? new InMemoryFragmentBroker(Options.Create(Fast()), Time);
            Chat = new ChatService(Chats, Contacts, Users, Time, Options.Create(new ChatOptions()),
                new IChatLifecycleObserver[] { new ChatQueueObserver(Broker) });
            Frag = new FragmentService(Chats, Broker, Options.Create(options ?? new FragmentOptions()));
        }

        public async Task<Guid> AddUser(string login)
        {
            var u = new User { Id = Guid.NewGuid(), Login = login, LoginKey = login.ToLowerInvariant(), PasswordHash = "x", CreatedAtUtc = Time.GetUtcNow().UtcDateTime };
            if (!await Users.TryAddAsync(u)) throw new InvalidOperationException("duplicate test user " + login);
            return u.Id;
        }

        public async Task<ChatInfo> NewChat(Guid initiator, Guid peer, string peerLogin, string alg = "Twofish", string mode = "CBC", string padding = "PKCS7", bool accept = true)
        {
            await Contacts.TryAddAsync(new Contact { OwnerId = initiator, ContactUserId = peer, CreatedAtUtc = Time.GetUtcNow().UtcDateTime });
            var created = await Chat.CreateAsync(initiator, new CreateChatRequest(peerLogin, alg, mode, padding, "modp2048", DhKey));
            if (!created.IsOk) throw new InvalidOperationException("create: " + created.Message);
            if (!accept) return created.Value;
            var accepted = await Chat.AcceptAsync(peer, created.Value.ChatId, DhKey);
            if (!accepted.IsOk) throw new InvalidOperationException("accept: " + accepted.Message);
            return accepted.Value;
        }
    }

    private static SendFragmentRequest Req(int index = 0, int total = 1, byte[] payload = null, byte[] iv = null, byte[] delta = null, byte version = 1, Guid? message = null)
        => new(message ?? Guid.NewGuid(), index, total, version, iv ?? new byte[16], delta ?? Array.Empty<byte>(), payload ?? new byte[100]);

    private static async Task ServiceChecks(Action<string, bool> check)
    {
        var e = new SvcEnv();
        Guid alice = await e.AddUser("Alice"), bob = await e.AddUser("Bob"), carol = await e.AddUser("Carol");
        ChatInfo chat = await e.NewChat(alice, bob, "Bob");
        var mem = (InMemoryFragmentBroker)e.Broker;

        check("fragment service: accepting the invitation creates both queues", mem.QueueExists(chat.ChatId, alice) && mem.QueueExists(chat.ChatId, bob));

        var msg = Guid.NewGuid();
        byte[] payload = Rnd(300, 1);
        var ok = await e.Frag.SendAsync(alice, chat.ChatId, Req(2, 5, payload, message: msg));
        check("fragment service: valid fragment is accepted and echoes its identity",
            ok.IsOk && ok.Value.ChatId == chat.ChatId && ok.Value.MessageId == msg && ok.Value.Index == 2);
        check("fragment service: it lies in the OTHER participant's queue", mem.ReadyCount(chat.ChatId, bob) == 1 && mem.ReadyCount(chat.ChatId, alice) == 0);

        // что именно попало в очередь
        FragmentEnvelope got = null;
        using (var sub = mem.Subscribe(chat.ChatId, bob, (f, ct) => { got = f; return Task.FromResult(true); }, CancellationToken.None))
            await Eventually(() => got != null);
        check("fragment service: envelope carries the SESSION user as the sender (not anything from the request)", got != null && got.SenderId == alice);
        check("fragment service: envelope carries chat, message, index, total, payload",
            got != null && got.ChatId == chat.ChatId && got.MessageId == msg && got.Index == 2 && got.Total == 5 && Same(got.Payload, payload));

        // обратное направление
        var back = await e.Frag.SendAsync(bob, chat.ChatId, Req());
        check("fragment service: the second participant can send too, into the first one's queue", back.IsOk && mem.ReadyCount(chat.ChatId, alice) == 1);

        // доступ
        check("fragment service: a stranger gets NotFound", (await e.Frag.SendAsync(carol, chat.ChatId, Req())).Status == OpStatus.NotFound);
        check("fragment service: unknown chat gets NotFound (same answer as for a stranger)", (await e.Frag.SendAsync(alice, Guid.NewGuid(), Req())).Status == OpStatus.NotFound);
        check("fragment service: stranger's attempt put nothing into the queues", mem.ReadyCount(chat.ChatId, bob) == 0 && mem.ReadyCount(chat.ChatId, alice) == 1);

        ChatInfo pending = await e.NewChat(alice, carol, "Carol", accept: false);
        check("fragment service: pending chat -> Conflict", (await e.Frag.SendAsync(alice, pending.ChatId, Req())).Status == OpStatus.Conflict);
        check("fragment service: pending chat has no queues", !mem.QueueExists(pending.ChatId, carol));

        // проверка формы
        async Task<OpStatus> StatusOf(SendFragmentRequest r, Guid? chatId = null, Guid? user = null)
            => (await e.Frag.SendAsync(user ?? alice, chatId ?? chat.ChatId, r)).Status;

        check("fragment service: null request -> InvalidInput", await StatusOf(null) == OpStatus.InvalidInput);
        check("fragment service: empty MessageId -> InvalidInput", await StatusOf(Req(message: Guid.Empty)) == OpStatus.InvalidInput);
        check("fragment service: Total = 0 -> InvalidInput", await StatusOf(Req(0, 0)) == OpStatus.InvalidInput);
        check("fragment service: Total above the limit -> InvalidInput", await StatusOf(Req(0, 2049)) == OpStatus.InvalidInput);
        check("fragment service: Total at the limit is fine", await StatusOf(Req(0, 2048)) == OpStatus.Ok);
        check("fragment service: negative index -> InvalidInput", await StatusOf(Req(-1, 3)) == OpStatus.InvalidInput);
        check("fragment service: Index = Total -> InvalidInput", await StatusOf(Req(3, 3)) == OpStatus.InvalidInput);
        check("fragment service: Index = Total - 1 is fine", await StatusOf(Req(2, 3)) == OpStatus.Ok);
        check("fragment service: null payload -> InvalidInput", await StatusOf(new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, null)) == OpStatus.InvalidInput);
        check("fragment service: empty payload -> InvalidInput", await StatusOf(Req(payload: Array.Empty<byte>())) == OpStatus.InvalidInput);
        check("fragment service: payload of exactly 256 KiB is fine", await StatusOf(Req(payload: new byte[262144])) == OpStatus.Ok);
        check("fragment service: payload of 256 KiB + 1 -> InvalidInput", await StatusOf(Req(payload: new byte[262145])) == OpStatus.InvalidInput);
        check("fragment service: absurdly long IV -> InvalidInput", await StatusOf(Req(iv: new byte[65])) == OpStatus.InvalidInput);

        // метаданные против режима чата (ключа сервер не знает, но режим знает)
        check("fragment service: CBC chat, 16-byte IV -> ok", await StatusOf(Req(iv: new byte[16])) == OpStatus.Ok);
        check("fragment service: CBC chat, 8-byte IV -> InvalidInput", await StatusOf(Req(iv: new byte[8])) == OpStatus.InvalidInput);
        check("fragment service: CBC chat, no IV -> InvalidInput", await StatusOf(new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, null, null, new byte[10])) == OpStatus.InvalidInput);
        check("fragment service: CBC chat with a delta -> InvalidInput", await StatusOf(Req(delta: new byte[16])) == OpStatus.InvalidInput);
        check("fragment service: unsupported format version -> InvalidInput", await StatusOf(Req(version: 2)) == OpStatus.InvalidInput);
        check("fragment service: version 0 -> InvalidInput", await StatusOf(Req(version: 0)) == OpStatus.InvalidInput);

        var ecb = await e.NewChat(alice, carol, "Carol", mode: "ECB");
        // contact и чат с Carol - второй чат с тем же человеком допустим
        check("fragment service: ECB chat, empty IV -> ok", await StatusOf(Req(iv: Array.Empty<byte>()), ecb.ChatId) == OpStatus.Ok);
        check("fragment service: ECB chat with an IV -> InvalidInput", await StatusOf(Req(iv: new byte[16]), ecb.ChatId) == OpStatus.InvalidInput);

        var rd = await e.NewChat(bob, carol, "Carol", alg: "RC6", mode: "RandomDelta");
        check("fragment service: RandomDelta chat, IV and delta -> ok", await StatusOf(Req(iv: new byte[16], delta: new byte[16]), rd.ChatId, bob) == OpStatus.Ok);
        check("fragment service: RandomDelta chat without delta -> InvalidInput", await StatusOf(Req(iv: new byte[16]), rd.ChatId, bob) == OpStatus.InvalidInput);

        // закрытие чата
        var closed = await e.Chat.CloseAsync(alice, chat.ChatId);
        check("fragment service: closing the chat deletes both queues with their content",
            closed.IsOk && !mem.QueueExists(chat.ChatId, alice) && !mem.QueueExists(chat.ChatId, bob));
        check("fragment service: closed chat -> Conflict", await StatusOf(Req()) == OpStatus.Conflict);
        check("fragment service: closing twice is still fine", (await e.Chat.CloseAsync(alice, chat.ChatId)).IsOk);

        var rejected = await e.NewChat(bob, alice, "Alice", accept: false);
        check("fragment service: rejecting an invitation does not touch the broker", (await e.Chat.RejectAsync(alice, rejected.ChatId)).IsOk && !mem.QueueExists(rejected.ChatId, alice));

        // сбои брокера
        var sb = new ScriptedBroker();
        var env2 = new SvcEnv(sb);
        Guid a2 = await env2.AddUser("Anna"), b2 = await env2.AddUser("Boris");
        ChatInfo c2 = await env2.NewChat(a2, b2, "Boris");
        check("fragment service: observer asked the broker to create queues on accept", sb.Ensures == 1);

        sb.Results.Enqueue(PublishResult.QueueFull);
        var full = await env2.Frag.SendAsync(a2, c2.ChatId, Req());
        check("fragment service: QueueFull -> LimitReached (sender must wait)", full.Status == OpStatus.LimitReached);

        sb.Results.Enqueue(PublishResult.Timeout);
        check("fragment service: confirm timeout -> Unavailable", (await env2.Frag.SendAsync(a2, c2.ChatId, Req())).Status == OpStatus.Unavailable);

        int publishesBefore = sb.Publishes, ensuresBefore = sb.Ensures;
        sb.Results.Enqueue(PublishResult.QueueMissing);
        var healed = await env2.Frag.SendAsync(a2, c2.ChatId, Req());
        check("fragment service: missing queue is re-created and the publish repeated once",
            healed.IsOk && sb.Publishes == publishesBefore + 2 && sb.Ensures == ensuresBefore + 1);

        publishesBefore = sb.Publishes;
        sb.Results.Enqueue(PublishResult.QueueMissing);
        sb.Results.Enqueue(PublishResult.QueueMissing);
        var still = await env2.Frag.SendAsync(a2, c2.ChatId, Req());
        check("fragment service: queue still missing after one retry -> Unavailable (no endless loop)",
            still.Status == OpStatus.Unavailable && sb.Publishes == publishesBefore + 2);

        sb.Throw = true;
        var down = await env2.Frag.SendAsync(a2, c2.ChatId, Req());
        check("fragment service: broker exception -> Unavailable, not a crash", down.Status == OpStatus.Unavailable);
        check("fragment service: error message does not leak the exception text", down.Message != null && !down.Message.Contains("broker is down"));
        sb.Throw = false;

        // сбой подписчика не отменяет операцию над чатом
        var faulty = new FaultyObserver();
        var chatWithFaulty = new ChatService(env2.Chats, env2.Contacts, env2.Users, env2.Time, Options.Create(new ChatOptions()),
            new IChatLifecycleObserver[] { faulty, new ChatQueueObserver(sb) });
        Guid a3 = await env2.AddUser("Alex"), b3 = await env2.AddUser("Bella");
        await env2.Contacts.TryAddAsync(new Contact { OwnerId = a3, ContactUserId = b3, CreatedAtUtc = env2.Time.GetUtcNow().UtcDateTime });
        var cr = await chatWithFaulty.CreateAsync(a3, new CreateChatRequest("Bella", "RC6", "CBC", "PKCS7", "modp2048", DhKey));
        int ensuresBeforeFaulty = sb.Ensures;
        var ac = await chatWithFaulty.AcceptAsync(b3, cr.Value.ChatId, DhKey);
        check("fragment service: a failing observer does not break Accept", ac.IsOk && ac.Value.State == ChatStates.Active);
        check("fragment service: the other observers still run after a failing one", faulty.Calls == 1 && sb.Ensures == ensuresBeforeFaulty + 1);
    }

    private sealed class FaultyObserver : IChatLifecycleObserver
    {
        public int Calls;
        public Task OnChatActivatedAsync(ChatInfo chat, CancellationToken ct) { Calls++; throw new InvalidOperationException("observer failed"); }
        public Task OnChatClosedAsync(ChatInfo chat, CancellationToken ct) => Task.CompletedTask;
        public Task OnParticipantConnectionChangedAsync(ChatInfo chat, Guid userId, bool connected, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakePusher : IFragmentPusher
    {
        public readonly ConcurrentQueue<(string Conn, FragmentPush Push)> Sent = new();
        public volatile bool Fail;
        public Func<string, FragmentPush, Task> OnPush;

        public Task PushAsync(string connectionId, FragmentPush push, CancellationToken ct)
        {
            if (Fail) throw new IOException("push failed");
            Sent.Enqueue((connectionId, push));
            return OnPush?.Invoke(connectionId, push) ?? Task.CompletedTask;
        }

        public List<FragmentPush> To(string conn) => Sent.Where(s => s.Conn == conn).Select(s => s.Push).ToList();
        public int Count(string conn) => Sent.Count(s => s.Conn == conn);
    }

    private sealed class DelEnv : IAsyncDisposable
    {
        public readonly WebApplication App;
        public readonly FakePusher Pusher = new();
        public readonly FragmentDeliveryService Delivery;
        public readonly InMemoryFragmentBroker Broker;
        public readonly IServiceScopeFactory Scopes;
        public readonly IUserStore Users;
        public readonly IContactStore Contacts;

        public DelEnv(int ackTimeoutMs = 400)
        {
            App = ServerHost.Build(Array.Empty<string>(), b =>
            {
                b.Logging.ClearProviders();
                b.Configuration["Fragments:AckTimeoutMs"] = ackTimeoutMs.ToString();
                b.Configuration["Broker:RedeliveryDelayMs"] = "20";
                b.Services.AddInMemoryPersistence();
                b.Services.AddSingleton<IFragmentPusher>(Pusher);
            });
            Delivery = App.Services.GetRequiredService<FragmentDeliveryService>();
            Broker = (InMemoryFragmentBroker)App.Services.GetRequiredService<IFragmentBroker>();
            Scopes = App.Services.GetRequiredService<IServiceScopeFactory>();
            Users = App.Services.GetRequiredService<IUserStore>();
            Contacts = App.Services.GetRequiredService<IContactStore>();
        }

        public async Task<Guid> AddUser(string login)
        {
            var u = new User { Id = Guid.NewGuid(), Login = login, LoginKey = login.ToLowerInvariant(), PasswordHash = "x", CreatedAtUtc = DateTime.UtcNow };
            if (!await Users.TryAddAsync(u)) throw new InvalidOperationException("duplicate " + login);
            return u.Id;
        }

        public async Task<T> WithChat<T>(Func<ChatService, FragmentService, Task<T>> body)
        {
            using var scope = Scopes.CreateScope();
            return await body(scope.ServiceProvider.GetRequiredService<ChatService>(), scope.ServiceProvider.GetRequiredService<FragmentService>());
        }

        public async Task<ChatInfo> ActiveChat(Guid a, string aLogin, Guid b, string bLogin, bool connectB = false)
        {
            await Contacts.TryAddAsync(new Contact { OwnerId = a, ContactUserId = b, CreatedAtUtc = DateTime.UtcNow });
            ChatInfo info = await WithChat(async (chat, _) =>
            {
                var created = await chat.CreateAsync(a, new CreateChatRequest(bLogin, "Twofish", "CBC", "PKCS7", "modp2048", DhKey));
                var accepted = await chat.AcceptAsync(b, created.Value.ChatId, DhKey);
                if (connectB) await chat.ConnectAsync(b, created.Value.ChatId);
                return accepted.Value;
            });
            return info;
        }

        public Task<OpResult<ChatInfo>> Connect(Guid user, Guid chat) => WithChat((c, _) => c.ConnectAsync(user, chat));
        public Task<OpResult<ChatInfo>> Disconnect(Guid user, Guid chat) => WithChat((c, _) => c.DisconnectAsync(user, chat));
        public Task<OpResult<ChatInfo>> Close(Guid user, Guid chat) => WithChat((c, _) => c.CloseAsync(user, chat));

        public Task<OpResult<FragmentAccepted>> Send(Guid from, Guid chat, int index, int total, Guid? message = null, byte[] payload = null)
            => WithChat((_, f) => f.SendAsync(from, chat, Req(index, total, payload ?? new byte[] { (byte)index, 1, 2, 3 }, message: message)));

        public async ValueTask DisposeAsync()
        {
            try { await App.DisposeAsync(); } catch { }
        }
    }

    private static async Task DeliveryChecks(Action<string, bool> check)
    {
        await using var e = new DelEnv();
        Guid alice = await e.AddUser("Alice"), bob = await e.AddUser("Bob"), carol = await e.AddUser("Carol");
        ChatInfo chat = await e.ActiveChat(alice, "Alice", bob, "Bob");
        int aborts1 = 0, aborts2 = 0, aborts3 = 0;

        // Боб в сети, но к чату не «подключён» - фрагмент ждёт в очереди
        await e.Delivery.AttachAsync(bob, Guid.NewGuid(), "c1", () => aborts1++, CancellationToken.None);
        check("delivery: user is online", e.Delivery.IsConnected(bob));
        check("delivery: not subscribed while not connected to the chat", !e.Delivery.IsSubscribed(bob, chat.ChatId));

        var m1 = Guid.NewGuid();
        check("delivery: sender gets 202-style success even though the recipient is not listening", (await e.Send(alice, chat.ChatId, 0, 1, m1)).IsOk);
        check("delivery: fragment waits in the queue, nothing is pushed", await Never(() => e.Pusher.Count("c1") > 0, 200) && e.Broker.ReadyCount(chat.ChatId, bob) == 1);

        // подключился к чату - ожидающий фрагмент доставляется
        check("delivery: Connect to the chat succeeds", (await e.Connect(bob, chat.ChatId)).IsOk);
        check("delivery: Connect starts the subscription", e.Delivery.IsSubscribed(bob, chat.ChatId));
        check("delivery: the waiting fragment is pushed", await Eventually(() => e.Pusher.Count("c1") == 1));
        FragmentPush p1 = e.Pusher.To("c1").FirstOrDefault();
        check("delivery: push carries the fragment's identity and sender",
            p1 != null && p1.ChatId == chat.ChatId && p1.MessageId == m1 && p1.SenderId == alice && p1.Index == 0 && p1.Total == 1 && p1.DeliveryId != Guid.Empty);
        check("delivery: push carries the public cipher parameters (version, IV)", p1 != null && p1.Version == 1 && p1.Iv.Length == 16);
        check("delivery: before the acknowledgement the delivery is pending and the queue is empty", e.Delivery.PendingCount == 1 && e.Broker.ReadyCount(chat.ChatId, bob) == 0);

        check("delivery: acknowledgement from ANOTHER connection is refused", !e.Delivery.Acknowledge("evil", p1.DeliveryId));
        check("delivery: acknowledgement with an unknown id is refused", !e.Delivery.Acknowledge("c1", Guid.NewGuid()));
        check("delivery: still pending after the refused acknowledgements", e.Delivery.PendingCount == 1);
        check("delivery: acknowledgement from the right connection is accepted", e.Delivery.Acknowledge("c1", p1.DeliveryId));
        check("delivery: a second acknowledgement of the same delivery is refused", await Eventually(() => e.Delivery.PendingCount == 0) && !e.Delivery.Acknowledge("c1", p1.DeliveryId));
        check("delivery: acknowledged fragment is gone and never pushed again", await Never(() => e.Pusher.Count("c1") > 1, 300) && e.Broker.ReadyCount(chat.ChatId, bob) == 0);

        // нет подтверждения - тот же фрагмент приходит снова с новым номером доставки
        var m2 = Guid.NewGuid();
        await e.Send(alice, chat.ChatId, 0, 1, m2);
        check("delivery: without an acknowledgement the fragment comes again after the timeout", await Eventually(() => e.Pusher.To("c1").Count(p => p.MessageId == m2) >= 2, 3000));
        var again = e.Pusher.To("c1").Where(p => p.MessageId == m2).ToList();
        check("delivery: the repeat is the same fragment with a NEW delivery id", again[0].Index == again[1].Index && again[0].DeliveryId != again[1].DeliveryId);
        check("delivery: a late acknowledgement of the first attempt is refused", !e.Delivery.Acknowledge("c1", again[0].DeliveryId));
        check("delivery: the acknowledgement of the current attempt is accepted", e.Delivery.Acknowledge("c1", again.Last().DeliveryId));
        check("delivery: after it the queue stays empty", await Never(() => e.Pusher.To("c1").Count(p => p.MessageId == m2) > again.Count + 1, 300) && await Eventually(() => e.Broker.ReadyCount(chat.ChatId, bob) == 0));

        // порядок
        e.Pusher.OnPush = (c, p) => { _ = Task.Run(() => e.Delivery.Acknowledge(c, p.DeliveryId)); return Task.CompletedTask; };   // подтверждает сразу
        var m3 = Guid.NewGuid();
        int before = e.Pusher.Count("c1");
        for (int i = 0; i < 5; i++) await e.Send(alice, chat.ChatId, i, 5, m3);
        check("delivery: five fragments arrive and are all acknowledged", await Eventually(() => e.Pusher.To("c1").Count(p => p.MessageId == m3) == 5));
        check("delivery: they arrive in the order they were sent", e.Pusher.To("c1").Where(p => p.MessageId == m3).Select(p => p.Index).SequenceEqual(new[] { 0, 1, 2, 3, 4 }));
        check("delivery: nothing is left pending", await Eventually(() => e.Delivery.PendingCount == 0 && e.Broker.ReadyCount(chat.ChatId, bob) == 0));
        e.Pusher.OnPush = null;

        // обрыв подключения посреди доставки
        var m4 = Guid.NewGuid();
        await e.Send(alice, chat.ChatId, 0, 1, m4);
        await Eventually(() => e.Pusher.To("c1").Any(p => p.MessageId == m4));
        check("delivery: fragment is in flight", e.Delivery.PendingCount == 1);
        e.Delivery.Detach(bob, "c1");
        check("delivery: after the connection drops the subscription is gone", !e.Delivery.IsSubscribed(bob, chat.ChatId) && !e.Delivery.IsConnected(bob));
        check("delivery: the unacknowledged fragment returns to the queue", await Eventually(() => e.Broker.ReadyCount(chat.ChatId, bob) == 1 && e.Delivery.PendingCount == 0));
        check("delivery: the interrupted fragment is not pushed again to the dead connection", await Never(() => e.Pusher.To("c1").Count(p => p.MessageId == m4) > 1, 250));

        // Алиса пишет, пока Боба нет; он возвращается новым подключением: «подключён» к чату по базе данных, подписка восстанавливается сама
        var m5 = Guid.NewGuid();
        for (int i = 0; i < 3; i++) await e.Send(alice, chat.ChatId, i, 3, m5);
        e.Pusher.OnPush = (c, p) => { _ = Task.Run(() => e.Delivery.Acknowledge(c, p.DeliveryId)); return Task.CompletedTask; };
        await e.Delivery.AttachAsync(bob, Guid.NewGuid(), "c2", () => aborts2++, CancellationToken.None);
        check("delivery: reconnecting restores the subscription from the stored 'connected' flag", e.Delivery.IsSubscribed(bob, chat.ChatId));
        check("delivery: the backlog arrives (the interrupted fragment first, then the three new ones)",
            await Eventually(() => e.Pusher.Count("c2") == 4));
        var c2p = e.Pusher.To("c2");
        check("delivery: backlog order is preserved", c2p[0].MessageId == m4 && c2p.Skip(1).Select(p => p.Index).SequenceEqual(new[] { 0, 1, 2 }) && c2p.Skip(1).All(p => p.MessageId == m5));
        check("delivery: backlog is fully acknowledged", await Eventually(() => e.Broker.ReadyCount(chat.ChatId, bob) == 0 && e.Delivery.PendingCount == 0));

        // второе подключение вытесняет первое
        await e.Delivery.AttachAsync(bob, Guid.NewGuid(), "c3", () => aborts3++, CancellationToken.None);
        check("delivery: a new connection replaces the old one (the old one is aborted)", aborts2 == 1 && aborts3 == 0);
        check("delivery: subscription now belongs to the new connection", e.Delivery.IsSubscribed(bob, chat.ChatId));
        await e.Send(alice, chat.ChatId, 0, 1);
        check("delivery: pushes go only to the new connection", await Eventually(() => e.Pusher.Count("c3") == 1) && e.Pusher.Count("c2") == 4);
        // Подтверждение приходит чуть позже самой отправки
        check("delivery: the fragment pushed to the new connection is acknowledged and gone",
            await Eventually(() => e.Delivery.PendingCount == 0 && e.Broker.ReadyCount(chat.ChatId, bob) == 0));
        e.Delivery.Detach(bob, "c2");
        check("delivery: detaching the OLD connection id does not drop the new connection", e.Delivery.IsConnected(bob) && e.Delivery.IsSubscribed(bob, chat.ChatId));

        // отключение от чата и повторное подключение
        check("delivery: Disconnect from the chat succeeds", (await e.Disconnect(bob, chat.ChatId)).IsOk);
        check("delivery: Disconnect stops the subscription but not the connection", !e.Delivery.IsSubscribed(bob, chat.ChatId) && e.Delivery.IsConnected(bob));
        var m6 = Guid.NewGuid();
        await e.Send(alice, chat.ChatId, 0, 1, m6);
        check("delivery: while disconnected from the chat the fragment waits", await Never(() => e.Pusher.To("c3").Any(p => p.MessageId == m6), 250) && e.Broker.ReadyCount(chat.ChatId, bob) == 1);
        await e.Connect(bob, chat.ChatId);
        check("delivery: reconnecting to the chat delivers it", await Eventually(() => e.Pusher.To("c3").Any(p => p.MessageId == m6)));
        await Eventually(() => e.Broker.ReadyCount(chat.ChatId, bob) == 0 && e.Delivery.PendingCount == 0);

        // двусторонняя доставка
        await e.Delivery.AttachAsync(alice, Guid.NewGuid(), "a1", () => { }, CancellationToken.None);
        await e.Connect(alice, chat.ChatId);
        var m7 = Guid.NewGuid();
        await e.Send(bob, chat.ChatId, 0, 1, m7);
        await e.Send(alice, chat.ChatId, 0, 1, m7);
        check("delivery: both directions work at the same time (each gets only the other's fragment)",
            await Eventually(() => e.Pusher.To("a1").Any(p => p.MessageId == m7 && p.SenderId == bob) && e.Pusher.To("c3").Any(p => p.MessageId == m7 && p.SenderId == alice))
            && e.Pusher.To("a1").All(p => p.SenderId != alice) && e.Pusher.To("c3").All(p => p.SenderId != bob));

        // два чата одного пользователя независимы
        ChatInfo chat2 = await e.ActiveChat(carol, "Carol", bob, "Bob", connectB: true);
        check("delivery: connecting to a second chat creates a second subscription", e.Delivery.IsSubscribed(bob, chat2.ChatId) && e.Delivery.IsSubscribed(bob, chat.ChatId));
        var m8 = Guid.NewGuid();
        await e.Send(carol, chat2.ChatId, 0, 1, m8);
        check("delivery: a fragment of the second chat is delivered with its own chat id",
            await Eventually(() => e.Pusher.To("c3").Any(p => p.MessageId == m8 && p.ChatId == chat2.ChatId)));
        await e.Disconnect(bob, chat2.ChatId);
        check("delivery: leaving one chat keeps the other subscribed", !e.Delivery.IsSubscribed(bob, chat2.ChatId) && e.Delivery.IsSubscribed(bob, chat.ChatId));

        // закрытие чата
        var m9 = Guid.NewGuid();
        await e.Delivery.AttachAsync(bob, Guid.NewGuid(), "c4", () => { }, CancellationToken.None);   // вытесняет c3; подписки восстановятся
        check("delivery: after replacing the connection the chat subscription is restored", e.Delivery.IsSubscribed(bob, chat.ChatId));
        var closed = await e.Close(alice, chat.ChatId);
        check("delivery: Close succeeds", closed.IsOk && closed.Value.State == ChatStates.Closed);
        check("delivery: closing the chat stops delivery to both participants", !e.Delivery.IsSubscribed(bob, chat.ChatId) && !e.Delivery.IsSubscribed(alice, chat.ChatId));
        check("delivery: closing the chat deletes the queues", !e.Broker.QueueExists(chat.ChatId, bob) && !e.Broker.QueueExists(chat.ChatId, alice));
        check("delivery: sending into a closed chat is refused", (await e.Send(alice, chat.ChatId, 0, 1, m9)).Status == OpStatus.Conflict);
        check("delivery: the other chat is not affected", e.Broker.QueueExists(chat2.ChatId, bob));

        // закрытый чат не подписывается при новом подключении
        await e.Delivery.AttachAsync(bob, Guid.NewGuid(), "c5", () => { }, CancellationToken.None);
        check("delivery: a closed chat is not subscribed on a new connection", !e.Delivery.IsSubscribed(bob, chat.ChatId));
        check("delivery: a chat the user is disconnected from is not subscribed on a new connection", !e.Delivery.IsSubscribed(bob, chat2.ChatId));

        // выход из системы закрывает подключение
        var session = Guid.NewGuid();
        int abortedBySession = 0;
        Guid dave = await e.AddUser("Dave");
        await e.Delivery.AttachAsync(dave, session, "d1", () => abortedBySession++, CancellationToken.None);
        e.Delivery.DetachSession(Guid.NewGuid());
        check("delivery: logout of ANOTHER session leaves the connection alone", e.Delivery.IsConnected(dave) && abortedBySession == 0);
        e.Delivery.DetachSession(session);
        check("delivery: logout closes the connection of that session", !e.Delivery.IsConnected(dave) && abortedBySession == 1);

        // сбой отправки
        await using var f = new DelEnv();
        Guid x = await f.AddUser("Xena"), y = await f.AddUser("Yan");
        ChatInfo xy = await f.ActiveChat(x, "Xena", y, "Yan", connectB: true);
        f.Pusher.Fail = true;
        await f.Delivery.AttachAsync(y, Guid.NewGuid(), "y1", () => { }, CancellationToken.None);
        var my = Guid.NewGuid();
        await f.Send(x, xy.ChatId, 0, 1, my);
        check("delivery: while pushing fails nothing is recorded as sent", await Never(() => f.Pusher.Count("y1") > 0, 250));
        f.Pusher.OnPush = (c, p) => { _ = Task.Run(() => f.Delivery.Acknowledge(c, p.DeliveryId)); return Task.CompletedTask; };
        f.Pusher.Fail = false;
        check("delivery: once pushing works again the fragment is delivered", await Eventually(() => f.Pusher.To("y1").Any(p => p.MessageId == my), 3000));
        check("delivery: and removed from the queue", await Eventually(() => f.Broker.ReadyCount(xy.ChatId, y) == 0 && f.Delivery.PendingCount == 0));

        // подтверждение приходит одновременно с обрывом - фрагмент не пропадает
        var bigRace = new List<Guid>();
        await using var g = new DelEnv(ackTimeoutMs: 2000);
        Guid pia = await g.AddUser("Pia"), quentin = await g.AddUser("Quentin");
        ChatInfo pq = await g.ActiveChat(pia, "Pia", quentin, "Quentin", connectB: true);
        g.Pusher.OnPush = (c, push) => { _ = Task.Run(() => g.Delivery.Acknowledge(c, push.DeliveryId)); return Task.CompletedTask; };
        int connNo = 0;
        for (int i = 0; i < 20; i++) { var id = Guid.NewGuid(); bigRace.Add(id); await g.Send(pia, pq.ChatId, 0, 1, id); }
        // подключения то появляются, то пропадают
        for (int round = 0; round < 6; round++)
        {
            string conn = "q" + (++connNo);
            await g.Delivery.AttachAsync(quentin, Guid.NewGuid(), conn, () => { }, CancellationToken.None);
            await Task.Delay(15);
            g.Delivery.Detach(quentin, conn);
        }
        await g.Delivery.AttachAsync(quentin, Guid.NewGuid(), "qfinal", () => { }, CancellationToken.None);
        check("delivery: after repeated connect/disconnect every one of 20 fragments has been delivered at least once",
            await Eventually(() => bigRace.All(id => g.Pusher.Sent.Any(s => s.Push.MessageId == id)), 8000));
        check("delivery: and the queue ends up empty", await Eventually(() => g.Broker.ReadyCount(pq.ChatId, quentin) == 0 && g.Delivery.PendingCount == 0, 5000));
    }

    private sealed class RawHub : IAsyncDisposable
    {
        private const char Sep = '\u001e';
        private readonly ClientWebSocket _ws = new();
        private readonly Channel<FragmentPush> _pushes = Channel.CreateUnbounded<FragmentPush>();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _completions = new();
        private readonly TaskCompletionSource<string> _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
        private int _invocation;

        public Task Closed => _closed.Task;
        public int Received;

        public static async Task<RawHub> ConnectAsync(Uri http, string token)
        {
            var hub = new RawHub();
            if (token != null) hub._ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
            var ws = new UriBuilder(http) { Scheme = "ws", Path = FragmentHub.Path }.Uri;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await hub._ws.ConnectAsync(ws, cts.Token);
            _ = hub.LoopAsync();
            await hub.SendFrameAsync("{\"protocol\":\"json\",\"version\":1}");
            string answer = await hub._handshake.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (answer != "{}") throw new InvalidOperationException("handshake: " + answer);
            return hub;
        }

        private async Task SendFrameAsync(string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json + Sep);
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }

        private async Task LoopAsync()
        {
            var buffer = new byte[64 * 1024];
            var acc = new MemoryStream();
            try
            {
                while (_ws.State == WebSocketState.Open)
                {
                    var r = await _ws.ReceiveAsync(buffer, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    acc.Write(buffer, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    string text = Encoding.UTF8.GetString(acc.ToArray());
                    acc.SetLength(0);
                    foreach (string frame in text.Split(Sep, StringSplitOptions.RemoveEmptyEntries)) Handle(frame);
                }
            }
            catch { /* обрыв соединения: всё завершается */ }
            finally
            {
                _pushes.Writer.TryComplete();
                _handshake.TrySetResult("closed");
                foreach (var c in _completions.Values) c.TrySetResult("closed");
                _closed.TrySetResult();
            }
        }

        private void Handle(string frame)
        {
            if (!_handshake.Task.IsCompleted) { _handshake.TrySetResult(frame); return; }
            using var doc = JsonDocument.Parse(frame);
            int type = doc.RootElement.GetProperty("type").GetInt32();
            if (type == 1 && doc.RootElement.GetProperty("target").GetString() == FragmentHub.ReceiveFragment)
            {
                var push = doc.RootElement.GetProperty("arguments")[0].Deserialize<FragmentPush>(_json);
                Interlocked.Increment(ref Received);
                _pushes.Writer.TryWrite(push);
            }
            else if (type == 3)
            {
                string id = doc.RootElement.GetProperty("invocationId").GetString();
                if (_completions.TryRemove(id, out var tcs)) tcs.TrySetResult(frame);
            }
        }

        public async Task<FragmentPush> NextAsync(int timeoutMs = 5000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            try { return await _pushes.Reader.ReadAsync(cts.Token); }
            catch (OperationCanceledException) { return null; }
            catch (ChannelClosedException) { return null; }
        }

        // Вызов метода хаба AckFragment. true, если сервер ответил без ошибки
        public async Task<bool> AckAsync(Guid deliveryId)
        {
            string id = Interlocked.Increment(ref _invocation).ToString();
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _completions[id] = tcs;
            await SendFrameAsync(JsonSerializer.Serialize(new
            {
                type = 1, invocationId = id, target = FragmentHub.AckFragment, arguments = new[] { deliveryId.ToString() }
            }));
            string reply = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return reply != "closed" && !reply.Contains("\"error\"");
        }

        public async ValueTask DisposeAsync()
        {
            try { if (_ws.State == WebSocketState.Open) await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            try { await _closed.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _ws.Dispose();
        }
    }

    private static async Task HttpHubChecks(Action<string, bool> check)
    {
        var app = ServerHost.Build(Array.Empty<string>(), b =>
        {
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Configuration["Auth:PasswordIterations"] = "1000";
            b.Configuration["Fragments:AckTimeoutMs"] = "1500";
            b.Configuration["Broker:RedeliveryDelayMs"] = "20";
            b.Configuration["Broker:MaxQueueBytes"] = (3 * 262144 + 1000).ToString();
            b.Services.AddInMemoryPersistence();
        });
        await app.StartAsync();
        var broker = (InMemoryFragmentBroker)app.Services.GetRequiredService<IFragmentBroker>();
        var delivery = app.Services.GetRequiredService<FragmentDeliveryService>();
        try
        {
            var baseUri = new Uri(app.Urls.First());
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = baseUri };

            async Task<(Guid id, string token)> Join(string login)
            {
                await http.PostAsJsonAsync("/auth/register", new RegisterRequest(login, "password123"));
                var r = await (await http.PostAsJsonAsync("/auth/login", new LoginRequest(login, "password123"))).Content.ReadFromJsonAsync<AuthResponse>();
                return (r.UserId, r.Token);
            }

            async Task<HttpResponseMessage> Send(HttpMethod m, string url, string token, object body = null)
            {
                var rq = new HttpRequestMessage(m, url);
                if (token != null) rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                if (body != null) rq.Content = JsonContent.Create(body, body.GetType());
                return await http.SendAsync(rq);
            }

            var (aliceId, alice) = await Join("alice_f");
            var (bobId, bob) = await Join("bob_f");
            var (carolId, carol) = await Join("carol_f");

            await Send(HttpMethod.Post, "/contacts", alice, new AddContactRequest("bob_f"));
            await Send(HttpMethod.Post, $"/contacts/requests/{aliceId}/accept", bob);
            var created = await (await Send(HttpMethod.Post, "/chats", alice,
                new CreateChatRequest("bob_f", "Twofish", "CBC", "PKCS7", "modp2048", DhKey))).Content.ReadFromJsonAsync<ChatInfo>();
            string chatUrl = "/chats/" + created.ChatId;
            string fragUrl = chatUrl + "/fragments";

            // чат ещё не принят
            check("fragment http: fragment into a pending chat -> 409", (await Send(HttpMethod.Post, fragUrl, alice, Req())).StatusCode == HttpStatusCode.Conflict);
            check("fragment http: no token -> 401", (await Send(HttpMethod.Post, fragUrl, null, Req())).StatusCode == HttpStatusCode.Unauthorized);

            await Send(HttpMethod.Post, chatUrl + "/accept", bob, new AcceptChatRequest(DhKey));
            await Send(HttpMethod.Post, chatUrl + "/connect", alice);
            await Send(HttpMethod.Post, chatUrl + "/connect", bob);

            // защита хаба
            check("fragment hub: plain GET without a token -> 401", (await Send(HttpMethod.Get, FragmentHub.Path, null)).StatusCode == HttpStatusCode.Unauthorized);
            check("fragment hub: plain GET with a garbage token -> 401", (await Send(HttpMethod.Get, FragmentHub.Path, "garbage")).StatusCode == HttpStatusCode.Unauthorized);
            bool refusedNoToken = false, refusedBadToken = false;
            try { await RawHub.ConnectAsync(baseUri, null); } catch (WebSocketException) { refusedNoToken = true; }
            try { await RawHub.ConnectAsync(baseUri, "garbage"); } catch (WebSocketException) { refusedBadToken = true; }
            check("fragment hub: WebSocket without a token is refused", refusedNoToken);
            check("fragment hub: WebSocket with a garbage token is refused", refusedBadToken);
            check("fragment hub: refused connections left no trace", delivery.PendingCount == 0 && !delivery.IsConnected(aliceId));

            // приём по HTTP
            var meta = new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, Rnd(1000, 3));
            var accepted = await Send(HttpMethod.Post, fragUrl, alice, meta);
            var acceptedBody = await accepted.Content.ReadFromJsonAsync<FragmentAccepted>();
            check("fragment http: valid fragment -> 202 with FragmentAccepted",
                accepted.StatusCode == HttpStatusCode.Accepted && acceptedBody.MessageId == meta.MessageId && acceptedBody.ChatId == created.ChatId && acceptedBody.Index == 0);

            // Боб подключается - ожидающий фрагмент приходит сам
            await using var bobHub = await RawHub.ConnectAsync(baseUri, bob);
            check("fragment hub: authenticated WebSocket is accepted and registered", await Eventually(() => delivery.IsConnected(bobId)));   // OnConnectedAsync работает уже после рукопожатия
            check("fragment hub: Bob's chat is subscribed (he is 'connected' to it)", await Eventually(() => delivery.IsSubscribed(bobId, created.ChatId)));
            FragmentPush push = await bobHub.NextAsync();
            check("fragment hub: the waiting fragment is pushed through the real hub",
                push != null && push.MessageId == meta.MessageId && push.SenderId == aliceId && push.ChatId == created.ChatId && Same(push.Payload, meta.Payload) && push.Iv.Length == 16);
            check("fragment hub: acknowledgement through the hub is accepted", push != null && await bobHub.AckAsync(push.DeliveryId));
            check("fragment hub: acknowledged fragment leaves the broker", await Eventually(() => delivery.PendingCount == 0 && broker.ReadyCount(created.ChatId, bobId) == 0));
            check("fragment hub: nothing is pushed twice", await bobHub.NextAsync(400) == null);

            // без подтверждения фрагмент приходит снова
            var meta2 = new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, Rnd(50, 4));
            await Send(HttpMethod.Post, fragUrl, alice, meta2);
            FragmentPush first = await bobHub.NextAsync();
            FragmentPush second = await bobHub.NextAsync(4000);
            check("fragment hub: an unacknowledged fragment is pushed again after the timeout",
                first != null && second != null && first.MessageId == meta2.MessageId && second.MessageId == meta2.MessageId && first.DeliveryId != second.DeliveryId);
            check("fragment hub: acknowledging the stale delivery id does not remove the message", second != null && await bobHub.AckAsync(first.DeliveryId) && delivery.PendingCount == 1);
            check("fragment hub: acknowledging the current delivery id does", second != null && await bobHub.AckAsync(second.DeliveryId) && await Eventually(() => delivery.PendingCount == 0));
            check("fragment hub: a made-up delivery id is harmless", await bobHub.AckAsync(Guid.NewGuid()));

            // Боб уходит, Алиса пишет, Боб возвращается
            await bobHub.DisposeAsync();
            check("fragment hub: closing the socket detaches the user", await Eventually(() => !delivery.IsConnected(bobId)));
            var offline = Guid.NewGuid();
            for (int i = 0; i < 3; i++)
                await Send(HttpMethod.Post, fragUrl, alice, new SendFragmentRequest(offline, i, 3, 1, new byte[16], null, Rnd(40, 10 + i)));
            check("fragment hub: three fragments wait for the absent recipient", broker.ReadyCount(created.ChatId, bobId) == 3);

            await using var bobHub2 = await RawHub.ConnectAsync(baseUri, bob);
            var got = new List<FragmentPush>();
            for (int i = 0; i < 3; i++) { var p = await bobHub2.NextAsync(); if (p != null) { got.Add(p); await bobHub2.AckAsync(p.DeliveryId); } }
            check("fragment hub: after reconnecting all three arrive in order", got.Count == 3 && got.Select(p => p.Index).SequenceEqual(new[] { 0, 1, 2 }) && got.All(p => p.MessageId == offline));
            check("fragment hub: and the queue is empty", await Eventually(() => broker.ReadyCount(created.ChatId, bobId) == 0 && delivery.PendingCount == 0));

            // получил, но соединение оборвалось до подтверждения
            var half = new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, Rnd(60, 20));
            await Send(HttpMethod.Post, fragUrl, alice, half);
            FragmentPush unacked = await bobHub2.NextAsync();
            await bobHub2.DisposeAsync();
            await Eventually(() => !delivery.IsConnected(bobId));
            await using var bobHub3 = await RawHub.ConnectAsync(baseUri, bob);
            FragmentPush replay = await bobHub3.NextAsync();
            check("fragment hub: a fragment received but not acknowledged before a disconnect comes again",
                unacked != null && replay != null && replay.MessageId == half.MessageId && replay.DeliveryId != unacked.DeliveryId);
            if (replay != null) await bobHub3.AckAsync(replay.DeliveryId);

            // второе подключение того же пользователя вытесняет первое
            await using var bobHub4 = await RawHub.ConnectAsync(baseUri, bob);
            check("fragment hub: a second connection of the same user closes the first", await Task.WhenAny(bobHub3.Closed, Task.Delay(4000)) == bobHub3.Closed);
            var viaSecond = new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, Rnd(30, 21));
            await Send(HttpMethod.Post, fragUrl, alice, viaSecond);
            FragmentPush pushed4 = await bobHub4.NextAsync();
            check("fragment hub: the fragment goes to the newest connection", pushed4 != null && pushed4.MessageId == viaSecond.MessageId);
            if (pushed4 != null) await bobHub4.AckAsync(pushed4.DeliveryId);

            // защита приёма
            check("fragment http: a stranger -> 404", (await Send(HttpMethod.Post, fragUrl, carol, Req())).StatusCode == HttpStatusCode.NotFound);
            check("fragment http: unknown chat -> 404", (await Send(HttpMethod.Post, "/chats/" + Guid.NewGuid() + "/fragments", alice, Req())).StatusCode == HttpStatusCode.NotFound);
            var badMeta = await Send(HttpMethod.Post, fragUrl, alice, Req(iv: new byte[3]));
            check("fragment http: IV that does not fit the chat mode -> 400 invalid_input",
                badMeta.StatusCode == HttpStatusCode.BadRequest && (await badMeta.Content.ReadFromJsonAsync<ApiError>()).Code == "invalid_input");
            check("fragment http: payload over 256 KiB -> 400", (await Send(HttpMethod.Post, fragUrl, alice, Req(payload: new byte[262145]))).StatusCode == HttpStatusCode.BadRequest);
            // Сервер отвечает 413 сразу, не дочитывая тело
            bool cutOff;
            try { cutOff = (await Send(HttpMethod.Post, fragUrl, alice, Req(payload: new byte[600_000]))).StatusCode == HttpStatusCode.RequestEntityTooLarge; }
            catch (HttpRequestException) { cutOff = true; }
            check("fragment http: a body far above the fragment limit is cut off by the server (413 or connection reset)", cutOff);
            check("fragment http: malformed JSON -> 400", (await SendRaw(http, fragUrl, alice, "{ not json")).StatusCode == HttpStatusCode.BadRequest);
            check("fragment http: the session user is the sender: Carol cannot send 'as Alice'", broker.ReadyCount(created.ChatId, aliceId) == 0);

            // переполнение очереди (предел 3 x 256 КиБ + 1000 байт)
            await bobHub4.DisposeAsync();
            await Eventually(() => !delivery.IsConnected(bobId));
            int accepted256 = 0; HttpResponseMessage lastFull = null;
            for (int i = 0; i < 5; i++)
            {
                var r = await Send(HttpMethod.Post, fragUrl, alice, new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, new byte[262144]));
                if (r.StatusCode == HttpStatusCode.Accepted) accepted256++; else { lastFull = r; break; }
            }
            check("fragment http: a full queue accepts only what fits (three 256 KiB fragments)", accepted256 == 3);
            check("fragment http: the next one is refused with 409 limit_reached",
                lastFull != null && lastFull.StatusCode == HttpStatusCode.Conflict && (await lastFull.Content.ReadFromJsonAsync<ApiError>()).Code == "limit_reached");

            // освободить очередь: Боб забирает всё
            await using (var drain = await RawHub.ConnectAsync(baseUri, bob))
            {
                for (int i = 0; i < 3; i++) { var p = await drain.NextAsync(); if (p != null) await drain.AckAsync(p.DeliveryId); }
                check("fragment hub: full-size 256 KiB fragments pass through the real hub",
                    await Eventually(() => broker.ReadyCount(created.ChatId, bobId) == 0 && delivery.PendingCount == 0, 6000));
            }

            // сообщение: шифрование Core -> фрагменты -> сервер -> получатель -> сборка -> расшифровка
            byte[] key = Rnd(32, 99);
            byte[] content = Rnd(600_000, 7);
            var cp = CipherParams.Create(CipherMode.CBC, 16);
            var sendCtx = MessageCrypto.CreateContext(CipherAlgorithm.Twofish, key, CipherMode.CBC, AppPad.PKCS7, cp);
            string dir = Path.Combine(Path.GetTempPath(), "frag_e2e_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string cfile = Path.Combine(dir, "c.bin");
                using (var plain = MessageWriter.OpenContent(MessageKind.File, "report.pdf", "application/pdf", DateTimeOffset.UnixEpoch, new MemoryStream(content)))
                using (var fs = File.Create(cfile))
                    await sendCtx.EncryptAsync(plain, fs);
                long clen = new FileInfo(cfile).Length;
                var opt = new FragmentationOptions();
                var msgId = Guid.NewGuid();
                List<Fragment> frags;
                using (var cs = File.OpenRead(cfile)) frags = Fragmenter.Split(cs, clen, msgId, cp, opt).ToList();

                await using var rcv = await RawHub.ConnectAsync(baseUri, bob);
                bool allAccepted = true;
                foreach (Fragment fr in frags)
                {
                    var r = await Send(HttpMethod.Post, fragUrl, alice,
                        new SendFragmentRequest(fr.MessageId, fr.Index, fr.Total, fr.Params.Version, fr.Params.Iv, fr.Params.Delta, fr.Payload));
                    allAccepted &= r.StatusCode == HttpStatusCode.Accepted;
                    // получатель забирает по мере поступления (очередь вмещает только три полноразмерных фрагмента)
                }
                check($"fragment e2e: all {frags.Count} fragments of a real encrypted message were accepted", allAccepted && frags.Count >= 3);

                var asm = new FragmentAssembler(Path.Combine(dir, "asm"), opt);
                AssembledMessage whole = null;
                for (int i = 0; i < frags.Count; i++)
                {
                    FragmentPush pu = await rcv.NextAsync(8000);
                    if (pu == null) break;
                    await rcv.AckAsync(pu.DeliveryId);
                    var res = asm.Add(new Fragment(pu.MessageId, pu.Index, pu.Total, new CipherParams(pu.Version, pu.Iv, pu.Delta), pu.Payload));
                    if (res.Status == AddStatus.Complete) whole = res.Message;
                }
                check("fragment e2e: the receiver assembled the whole message from pushed fragments", whole != null);
                if (whole != null)
                {
                    var recvCtx = MessageCrypto.CreateContext(CipherAlgorithm.Twofish, key, CipherMode.CBC, AppPad.PKCS7, whole.Params);
                    byte[] plainBytes;
                    using (var inS = whole.OpenRead()) using (var outS = new MemoryStream())
                    { await recvCtx.DecryptAsync(inS, outS); plainBytes = outS.ToArray(); }
                    var opened = MessageReader.Open(new MemoryStream(plainBytes), 16, AppPad.PKCS7);
                    var ms = new MemoryStream(); opened.Content.CopyTo(ms);
                    check("fragment e2e: decrypted file is identical to the original", Same(ms.ToArray(), content) && opened.Header.FileName == "report.pdf");
                    whole.Dispose();
                }
                check("fragment e2e: the server holds nothing after delivery (queue empty, nothing pending)",
                    await Eventually(() => broker.ReadyCount(created.ChatId, bobId) == 0 && delivery.PendingCount == 0, 6000));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }

            // --- выход из системы закрывает подключение
            var (daveId, dave) = await Join("dave_f");
            await using (var daveHub = await RawHub.ConnectAsync(baseUri, dave))
            {
                check("fragment hub: a third user connects", await Eventually(() => delivery.IsConnected(daveId)));
                var lo = await Send(HttpMethod.Post, "/auth/logout", dave);
                check("fragment hub: logout -> 204", lo.StatusCode == HttpStatusCode.NoContent);
                check("fragment hub: logout closes that session's socket", await Task.WhenAny(daveHub.Closed, Task.Delay(4000)) == daveHub.Closed && !delivery.IsConnected(daveId));
            }

            // --- закрытие чата
            await using var bobLast = await RawHub.ConnectAsync(baseUri, bob);
            var closeResp = await Send(HttpMethod.Post, chatUrl + "/close", alice);
            check("fragment hub: closing the chat -> 200", closeResp.StatusCode == HttpStatusCode.OK);
            check("fragment hub: closing removes the subscription and the queues",
                await Eventually(() => !delivery.IsSubscribed(bobId, created.ChatId) && !broker.QueueExists(created.ChatId, bobId) && !broker.QueueExists(created.ChatId, aliceId)));
            check("fragment http: sending into the closed chat -> 409", (await Send(HttpMethod.Post, fragUrl, alice, Req())).StatusCode == HttpStatusCode.Conflict);
            check("fragment hub: nothing arrives after the chat is closed", await bobLast.NextAsync(300) == null);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }

        // --- брокер недоступен: 503, а не падение
        var broken = ServerHost.Build(Array.Empty<string>(), b =>
        {
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Configuration["Auth:PasswordIterations"] = "1000";
            b.Services.AddInMemoryPersistence();
            b.Services.AddSingleton<IFragmentBroker>(new ScriptedBroker { Throw = true });
        });
        await broken.StartAsync();
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(broken.Urls.First()) };
            async Task<string> Login(string l)
            {
                await http.PostAsJsonAsync("/auth/register", new RegisterRequest(l, "password123"));
                return (await (await http.PostAsJsonAsync("/auth/login", new LoginRequest(l, "password123"))).Content.ReadFromJsonAsync<AuthResponse>()).Token;
            }
            async Task<HttpResponseMessage> Post(string url, string token, object body = null)
            {
                var rq = new HttpRequestMessage(HttpMethod.Post, url);
                rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                if (body != null) rq.Content = JsonContent.Create(body, body.GetType());
                return await http.SendAsync(rq);
            }
            string ta = await Login("ann_b"), tb = await Login("ben_b");
            await Post("/contacts", ta, new AddContactRequest("ben_b"));
            await Post("/contacts", tb, new AddContactRequest("ann_b")); // встречная заявка = принятие
            var ch = await (await Post("/chats", ta, new CreateChatRequest("ben_b", "RC6", "CBC", "PKCS7", "modp2048", DhKey))).Content.ReadFromJsonAsync<ChatInfo>();
            var acc = await Post("/chats/" + ch.ChatId + "/accept", tb, new AcceptChatRequest(DhKey));
            check("fragment http: chat operations survive a dead broker (observer failure is logged, not fatal)", acc.StatusCode == HttpStatusCode.OK);
            var down = await Post("/chats/" + ch.ChatId + "/fragments", ta, Req());
            var downBody = await down.Content.ReadFromJsonAsync<ApiError>();
            check("fragment http: dead broker -> 503 unavailable", down.StatusCode == HttpStatusCode.ServiceUnavailable && downBody.Code == "unavailable");
        }
        finally { await broken.StopAsync(); await broken.DisposeAsync(); }
    }

    private static async Task<HttpResponseMessage> SendRaw(HttpClient http, string url, string token, string rawJson)
    {
        var rq = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(rawJson, Encoding.UTF8, "application/json") };
        rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return await http.SendAsync(rq);
    }
}
