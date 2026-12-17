// Проверки на НАСТОЯЩЕМ RabbitMQ. Без брокера они пропускаются (код не падает и не считается проваленным).
//
// Запуск:
//   docker run -d --name rmq -p 5672:5672 -p 15672:15672 rabbitmq:4-management
//   set RABBITMQ_TEST=1                (PowerShell: $env:RABBITMQ_TEST = "1")
//   dotnet run --project MyCryptoProject.SelfTest
// Необязательно: RABBITMQ_HOST, RABBITMQ_PORT, RABBITMQ_USER, RABBITMQ_PASS (по умолчанию localhost:5672, guest/guest).
//
// В Program.cs: await FragmentChecks.RunRabbitAsync(Check);
//
// Часть проверок повторяет проверки брокера в памяти (там же договор), поэтому один и тот же договор доказан на двух реализациях.
// Пакет RabbitMQ.Client приходит в SelfTest транзитивно через ссылку на проект Server.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Contacts;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.InMemory;
using MyCryptoProject.Server.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

public static partial class FragmentChecks
{
    public static async Task RunRabbitAsync(Action<string, bool> check)
    {
        if (Environment.GetEnvironmentVariable("RABBITMQ_TEST") != "1")
        {
            Console.WriteLine("RabbitMQ checks skipped (set RABBITMQ_TEST=1 and start RabbitMQ to run them).");
            return;
        }

        async Task Guard(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) { check("rabbitmq checks section '" + name + "' threw " + Describe(ex), false); }
        }

        await Guard("connection", () => RabbitReachable(check));
        await Guard("broker", () => RabbitBrokerChecks(check));
        await Guard("end to end", () => RabbitEndToEndChecks(check));
        await Guard("quorum queues", () => RabbitQuorumChecks(check));
    }

    // ------------------------------------------------------------------
    // Помощники
    // ------------------------------------------------------------------
    private static BrokerOptions RabbitOptions(Action<BrokerOptions> tweak = null) => Fast(o =>
    {
        o.Provider = "RabbitMq";
        o.HostName = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "localhost";
        if (int.TryParse(Environment.GetEnvironmentVariable("RABBITMQ_PORT"), out int port)) o.Port = port;
        o.UserName = Environment.GetEnvironmentVariable("RABBITMQ_USER") ?? "guest";
        o.Password = Environment.GetEnvironmentVariable("RABBITMQ_PASS") ?? "guest";
        tweak?.Invoke(o);
    });

    private static RabbitMqBroker NewRabbit(BrokerOptions o) => new(Options.Create(o), NullLogger<RabbitMqBroker>.Instance);

    /// <summary>
    /// Состояние очереди глазами самого брокера: (готовых сообщений, потребителей). (-1,-1), если очереди нет.
    /// Готовые = ещё не выданные и не ожидающие подтверждения (как ReadyCount у брокера в памяти).
    /// Пассивное объявление при отсутствии очереди закрывает канал, поэтому на каждый вызов берётся новое подключение.
    /// </summary>
    private static (int Ready, int Consumers) RabbitQueue(BrokerOptions o, Guid chat, Guid user)
    {
        var factory = new ConnectionFactory { HostName = o.HostName, Port = o.Port, UserName = o.UserName, Password = o.Password, VirtualHost = o.VirtualHost };
        using IConnection connection = factory.CreateConnection();
        using IModel channel = connection.CreateModel();
        try
        {
            QueueDeclareOk ok = channel.QueueDeclarePassive(RabbitMqBroker.QueueName(chat, user));
            return ((int)ok.MessageCount, (int)ok.ConsumerCount);
        }
        catch (OperationInterruptedException) { return (-1, -1); }
    }

    private static int Ready(BrokerOptions o, Guid chat, Guid user) => RabbitQueue(o, chat, user).Ready;

    private static Task RabbitReachable(Action<string, bool> check)
    {
        try
        {
            var o = RabbitOptions();
            var factory = new ConnectionFactory { HostName = o.HostName, Port = o.Port, UserName = o.UserName, Password = o.Password, VirtualHost = o.VirtualHost };
            using var c = factory.CreateConnection();
            check("rabbitmq: the broker is reachable with the configured credentials", c.IsOpen);
        }
        catch (Exception ex)
        {
            check("rabbitmq: the broker is reachable (" + ex.GetType().Name + ": " + ex.Message + ")", false);
            throw;   // остальные проверки без брокера бессмысленны
        }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // Реплицируемые очереди (quorum). На одном узле копия одна (QuorumReplicas = 1), но тип очереди, подтверждения,
    // повторная выдача и несовместимость типов проверяются те же, что в кластере из трёх узлов.
    // ------------------------------------------------------------------
    private static async Task RabbitQuorumChecks(Action<string, bool> check)
    {
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid(), chat = Guid.NewGuid();
        var o = RabbitOptions(x => { x.QueueType = "quorum"; x.QuorumReplicas = 1; });
        using (var b = NewRabbit(o))
        {
            b.EnsureChatQueues(chat, new[] { alice, bob });
            check("rabbitmq quorum: queues are created", Ready(o, chat, bob) == 0);
            var sent = new FragmentEnvelope(chat, Guid.NewGuid(), alice, 2, 5, 1, Rnd(16, 1), Rnd(16, 2), Rnd(65536, 3));
            check("rabbitmq quorum: publish -> Accepted (publisher confirm from a quorum queue)", b.Publish(sent, bob) == PublishResult.Accepted);
            check("rabbitmq quorum: the message is in the recipient's queue", await Eventually(() => Ready(o, chat, bob) == 1));

            int calls = 0; FragmentEnvelope got = null;
            using var sub = b.Subscribe(chat, bob, (f, ct) => { calls++; if (calls == 1) return Task.FromResult(false); got = f; return Task.FromResult(true); }, CancellationToken.None);
            check("rabbitmq quorum: without acknowledgement the fragment is delivered again", await Eventually(() => got != null && calls >= 2));
            check("rabbitmq quorum: the body survives redelivery byte for byte", got != null && Same(got.Payload, sent.Payload) && got.Index == 2 && got.Total == 5);
            check("rabbitmq quorum: after the acknowledgement nothing is left (no storage after handover)", await Eventually(() => Ready(o, chat, bob) == 0));
            sub.Dispose();
        }

        // Тип очереди после создания менять нельзя: брокер отвечает PRECONDITION_FAILED. Поэтому переход classic <-> quorum
        // делается на пустых (удалённых или истёкших) очередях, а не «на лету».
        bool refused = false;
        try
        {
            using var classic = NewRabbit(RabbitOptions());
            classic.EnsureChatQueues(chat, new[] { bob });
        }
        catch (OperationInterruptedException) { refused = true; }
        check("rabbitmq quorum: redeclaring the same queue as classic is refused by the broker", refused);

        using (var b = NewRabbit(o)) b.DeleteChatQueues(chat, new[] { alice, bob });
        check("rabbitmq quorum: queues are deleted", Ready(o, chat, bob) == -1);
    }

    // ------------------------------------------------------------------
    // Договор брокера на RabbitMQ
    // ------------------------------------------------------------------
    private static async Task RabbitBrokerChecks(Action<string, bool> check)
    {
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid();
        var used = new List<Guid>();
        Guid NewChat() { var id = Guid.NewGuid(); used.Add(id); return id; }
        var cleanup = RabbitOptions();

        // --- очереди и публикация
        {
            var o = RabbitOptions();
            using var b = NewRabbit(o);
            Guid chat = NewChat();

            check("rabbitmq: publish into a missing queue -> QueueMissing (basic.return from 'mandatory')",
                b.Publish(Env(chat, alice, 0, 1, new byte[10]), bob) == PublishResult.QueueMissing);
            check("rabbitmq: the channel is still usable after a returned message",
                b.Publish(Env(chat, alice, 0, 1, new byte[10]), bob) == PublishResult.QueueMissing);

            b.EnsureChatQueues(chat, new[] { alice, bob });
            check("rabbitmq: both queues exist after EnsureChatQueues", Ready(o, chat, alice) == 0 && Ready(o, chat, bob) == 0);
            check("rabbitmq: publish -> Accepted", b.Publish(Env(chat, alice, 0, 1, new byte[10]), bob) == PublishResult.Accepted);
            check("rabbitmq: the message is in the recipient's queue only",
                await Eventually(() => Ready(o, chat, bob) == 1) && Ready(o, chat, alice) == 0);
            b.EnsureChatQueues(chat, new[] { alice, bob });
            check("rabbitmq: repeated EnsureChatQueues is accepted by the broker and keeps the content (same arguments)", Ready(o, chat, bob) == 1);

            Guid other = NewChat();
            b.EnsureChatQueues(other, new[] { bob });
            b.DeleteChatQueues(chat, new[] { alice, bob });
            check("rabbitmq: delete removes the queues with their content", Ready(o, chat, bob) == -1 && Ready(o, chat, alice) == -1);
            check("rabbitmq: after delete publish -> QueueMissing", b.Publish(Env(chat, alice, 0, 1, new byte[10]), bob) == PublishResult.QueueMissing);
            b.DeleteChatQueues(chat, new[] { alice, bob });
            check("rabbitmq: deleting twice is harmless", true);
            check("rabbitmq: another chat's queue is untouched", Ready(o, other, bob) == 0);
        }

        // --- заголовки и тело доезжают без искажений (в том числе полноразмерный фрагмент 256 КиБ)
        {
            var o = RabbitOptions();
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            var sent = new FragmentEnvelope(chat, Guid.NewGuid(), alice, 3, 9, 1, Rnd(16, 1), Rnd(16, 2), Rnd(262144, 3));
            check("rabbitmq: a full-size 256 KiB fragment is accepted", b.Publish(sent, bob) == PublishResult.Accepted);

            FragmentEnvelope got = null;
            using var sub = b.Subscribe(chat, bob, (f, ct) => { got = f; return Task.FromResult(true); }, CancellationToken.None);
            await Eventually(() => got != null);
            check("rabbitmq: identifiers and positions survive the trip",
                got != null && got.ChatId == sent.ChatId && got.MessageId == sent.MessageId && got.SenderId == alice && got.Index == 3 && got.Total == 9);
            check("rabbitmq: version, IV and delta survive the trip", got != null && got.Version == 1 && Same(got.Iv, sent.Iv) && Same(got.Delta, sent.Delta));
            check("rabbitmq: the body is byte-for-byte identical", got != null && Same(got.Payload, sent.Payload));
            check("rabbitmq: after the acknowledgement nothing is left", await Eventually(() => Ready(o, chat, bob) == 0));
            sub.Dispose();   // иначе первый потребитель на той же очереди заберёт следующее сообщение себе

            var empty = new FragmentEnvelope(chat, Guid.NewGuid(), alice, 0, 1, 1, Array.Empty<byte>(), Array.Empty<byte>(), new byte[] { 1 });
            FragmentEnvelope got2 = null;
            using var sub2 = b.Subscribe(chat, bob, (f, ct) => { got2 = f; return Task.FromResult(true); }, CancellationToken.None);
            b.Publish(empty, bob);
            check("rabbitmq: empty IV and delta (ECB) arrive as empty arrays, not null", await Eventually(() => got2 != null) && got2.Iv != null && got2.Iv.Length == 0 && got2.Delta.Length == 0);
        }

        // --- порядок и подтверждение
        {
            var o = RabbitOptions(x => x.PrefetchCount = 1);
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            for (int i = 0; i < 5; i++) b.Publish(Env(chat, alice, i, 5, new byte[4]), bob);
            check("rabbitmq: five messages wait in the queue", await Eventually(() => Ready(o, chat, bob) == 5));
            var seen = new ConcurrentQueue<int>();
            using var sub = b.Subscribe(chat, bob, (f, ct) => { seen.Enqueue(f.Index); return Task.FromResult(true); }, CancellationToken.None);
            check("rabbitmq: delivered in publishing order", await Eventually(() => seen.Count == 5) && seen.SequenceEqual(new[] { 0, 1, 2, 3, 4 }));
            check("rabbitmq: acknowledged messages are removed from the broker", await Eventually(() => Ready(o, chat, bob) == 0));
            check("rabbitmq: the broker sees exactly one consumer", RabbitQueue(o, chat, bob).Consumers == 1);
            await Never(() => seen.Count > 5, 200);
            check("rabbitmq: nothing is delivered twice after the acknowledgement", seen.Count == 5);
        }

        // --- отказ и исключение: фрагмент возвращается, а не пропадает
        {
            var o = RabbitOptions(x => x.PrefetchCount = 1);
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            for (int i = 0; i < 3; i++) b.Publish(Env(chat, alice, i, 3, new byte[4]), bob);
            var seen = new ConcurrentQueue<int>();
            int attempts = 0;
            using var sub = b.Subscribe(chat, bob, (f, ct) =>
            {
                seen.Enqueue(f.Index);
                if (f.Index == 0 && Interlocked.Increment(ref attempts) <= 2) return Task.FromResult(false);
                return Task.FromResult(true);
            }, CancellationToken.None);
            check("rabbitmq: a refused delivery is repeated until accepted (prefetch 1 keeps the order)",
                await Eventually(() => seen.Count == 5, 8000) && seen.SequenceEqual(new[] { 0, 0, 0, 1, 2 }));
            check("rabbitmq: everything is removed at the end", await Eventually(() => Ready(o, chat, bob) == 0));
        }
        {
            var o = RabbitOptions(x => x.PrefetchCount = 4);
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            for (int i = 0; i < 5; i++) b.Publish(Env(chat, alice, i, 5, new byte[4]), bob);
            var ok = new ConcurrentBag<int>();
            int attempts = 0;
            using var sub = b.Subscribe(chat, bob, (f, ct) =>
            {
                if (f.Index == 0 && Interlocked.Increment(ref attempts) == 1) throw new IOException("client vanished");
                ok.Add(f.Index);
                return Task.FromResult(true);
            }, CancellationToken.None);
            // при prefetch > 1 брокер может выдать 1 и 2 раньше повторного 0: порядок после сбоя НЕ гарантирован, клиент собирает по Index
            check("rabbitmq: after an exception every fragment still arrives exactly once (order may differ with prefetch > 1)",
                await Eventually(() => ok.Count == 5, 8000) && ok.OrderBy(x => x).SequenceEqual(new[] { 0, 1, 2, 3, 4 }));
            check("rabbitmq: and the queue ends up empty", await Eventually(() => Ready(o, chat, bob) == 0));
        }

        // --- отключение потребителя возвращает неподтверждённое
        {
            var o = RabbitOptions();
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            b.Publish(Env(chat, alice, 3, 4, new byte[4]), bob);
            var release = new TaskCompletionSource<bool>();
            int started = 0;
            var sub = b.Subscribe(chat, bob, async (f, ct) => { Interlocked.Increment(ref started); return await release.Task; }, CancellationToken.None);
            await Eventually(() => started == 1);
            check("rabbitmq: a message in flight is not counted as ready", await Eventually(() => Ready(o, chat, bob) == 0));
            sub.Dispose();
            check("rabbitmq: closing the consumer's channel returns the unacknowledged message", await Eventually(() => Ready(o, chat, bob) == 1));
            release.SetResult(true);   // «подтверждение» приходит уже после закрытия канала
            await Never(() => Ready(o, chat, bob) != 1, 300);
            check("rabbitmq: a late acknowledgement after closing does not throw and does not delete the message", Ready(o, chat, bob) == 1);

            var got = new ConcurrentQueue<int>();
            using var sub2 = b.Subscribe(chat, bob, (f, ct) => { got.Enqueue(f.Index); return Task.FromResult(true); }, CancellationToken.None);
            check("rabbitmq: a new consumer receives the returned message", await Eventually(() => got.Count == 1 && got.TryPeek(out int v) && v == 3));
        }

        // --- подписка без предварительного объявления; удаление очереди под потребителем
        {
            var o = RabbitOptions();
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            int calls = 0;
            using var sub = b.Subscribe(chat, bob, (f, ct) => { Interlocked.Increment(ref calls); return Task.FromResult(true); }, CancellationToken.None);
            check("rabbitmq: Subscribe creates the missing queue", RabbitQueue(o, chat, bob).Ready == 0);
            check("rabbitmq: and a consumer is attached to it", await Eventually(() => RabbitQueue(o, chat, bob).Consumers == 1));
            b.DeleteChatQueues(chat, new[] { bob });
            check("rabbitmq: deleting a queue under a live consumer does not crash", Ready(o, chat, bob) == -1);
            check("rabbitmq: publishing there afterwards -> QueueMissing", b.Publish(Env(chat, alice, 0, 1, new byte[4]), bob) == PublishResult.QueueMissing && calls == 0);
        }

        // --- предел размера очереди (reject-publish)
        {
            var o = RabbitOptions(x => x.MaxQueueBytes = 4096);
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            var results = new List<PublishResult>();
            for (int i = 0; i < 10; i++) results.Add(b.Publish(Env(chat, alice, i, 10, new byte[3000]), bob));
            int firstFull = results.IndexOf(PublishResult.QueueFull);
            check("rabbitmq: the first message fits", results[0] == PublishResult.Accepted);
            check("rabbitmq: the queue refuses at some point with QueueFull (nack from reject-publish)", firstFull > 0);
            check("rabbitmq: refused messages were NOT stored (queue holds only what was accepted)",
                firstFull > 0 && await Eventually(() => Ready(o, chat, bob) == results.Count(r => r == PublishResult.Accepted)));
            var got = new ConcurrentQueue<int>();
            using var sub = b.Subscribe(chat, bob, (f, ct) => { got.Enqueue(f.Index); return Task.FromResult(true); }, CancellationToken.None);
            await Eventually(() => Ready(o, chat, bob) == 0 && got.Count > 0);
            check("rabbitmq: after the recipient reads, the queue accepts again", b.Publish(Env(chat, alice, 0, 1, new byte[3000]), bob) == PublishResult.Accepted);
        }

        // --- срок жизни сообщения
        {
            var o = RabbitOptions(x => x.MessageTtlMs = 1000);
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            b.Publish(Env(chat, alice, 0, 1, new byte[4]), bob);
            check("rabbitmq: a fresh message is present", Ready(o, chat, bob) == 1);
            check("rabbitmq: an unclaimed message expires by itself (x-message-ttl)", await Eventually(() => Ready(o, chat, bob) == 0, 8000));
        }

        // --- много сообщений
        {
            var o = RabbitOptions();
            using var b = NewRabbit(o);
            Guid chat = NewChat();
            b.EnsureChatQueues(chat, new[] { bob });
            int accepted = 0;
            for (int i = 0; i < 300; i++)
                if (b.Publish(Env(chat, alice, i, 300, new byte[1024]), bob) == PublishResult.Accepted) accepted++;
            var all = new ConcurrentDictionary<int, int>();
            using var sub = b.Subscribe(chat, bob, (f, ct) => { all.AddOrUpdate(f.Index, 1, (_, n) => n + 1); return Task.FromResult(true); }, CancellationToken.None);
            check("rabbitmq: 300 sequential publishes are all accepted and all delivered once",
                accepted == 300 && await Eventually(() => all.Count == 300, 15000) && all.Values.All(n => n == 1));
            check("rabbitmq: nothing remains", await Eventually(() => Ready(o, chat, bob) == 0));
        }

        // --- уборка (на случай, если какая-то проверка оборвалась раньше удаления)
        using (var b = NewRabbit(cleanup))
            foreach (Guid chat in used)
                try { b.DeleteChatQueues(chat, new[] { alice, bob }); } catch { }
    }

    // ------------------------------------------------------------------
    // Весь сервер на настоящем RabbitMQ: HTTP + хаб + брокер
    // ------------------------------------------------------------------
    private static async Task RabbitEndToEndChecks(Action<string, bool> check)
    {
        var o = RabbitOptions();
        var app = ServerHost.Build(Array.Empty<string>(), b =>
        {
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Configuration["Auth:PasswordIterations"] = "1000";
            b.Configuration["Fragments:AckTimeoutMs"] = "1500";
            b.Configuration["Broker:Provider"] = "RabbitMq";
            b.Configuration["Broker:HostName"] = o.HostName;
            b.Configuration["Broker:Port"] = o.Port.ToString();
            b.Configuration["Broker:UserName"] = o.UserName;
            b.Configuration["Broker:Password"] = o.Password;
            b.Configuration["Broker:RedeliveryDelayMs"] = "20";
            b.Services.AddInMemoryPersistence();
            b.Services.AddFragmentBroker(b.Configuration);   // как в Program.cs; без этого ServerHost подставит брокер в памяти
        });
        await app.StartAsync();
        try
        {
            check("rabbitmq e2e: the server really uses RabbitMqBroker", app.Services.GetRequiredService<IFragmentBroker>() is RabbitMqBroker);
            var delivery = app.Services.GetRequiredService<FragmentDeliveryService>();
            var baseUri = new Uri(app.Urls.First());
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = baseUri };

            string suffix = Guid.NewGuid().ToString("N").Substring(0, 6);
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

            string aliceName = "ra_" + suffix, bobName = "rb_" + suffix;
            var (aliceId, alice) = await Join(aliceName);
            var (bobId, bob) = await Join(bobName);
            await Send(HttpMethod.Post, "/contacts", alice, new AddContactRequest(bobName));
            var chat = await (await Send(HttpMethod.Post, "/chats", alice,
                new CreateChatRequest(bobName, "Twofish", "CBC", "PKCS7", "modp2048", DhKey))).Content.ReadFromJsonAsync<ChatInfo>();
            string chatUrl = "/chats/" + chat.ChatId;

            check("rabbitmq e2e: a pending chat has no queues yet", RabbitQueue(o, chat.ChatId, bobId).Ready == -1);
            await Send(HttpMethod.Post, chatUrl + "/accept", bob, new AcceptChatRequest(DhKey));
            check("rabbitmq e2e: accepting the invitation created both queues in RabbitMQ",
                RabbitQueue(o, chat.ChatId, aliceId).Ready == 0 && RabbitQueue(o, chat.ChatId, bobId).Ready == 0);
            await Send(HttpMethod.Post, chatUrl + "/connect", alice);
            await Send(HttpMethod.Post, chatUrl + "/connect", bob);

            // Боб не в сети: фрагменты ждут в RabbitMQ
            var message = Guid.NewGuid();
            var payloads = new[] { Rnd(5000, 41), Rnd(262144, 42), Rnd(77, 43) };
            for (int i = 0; i < 3; i++)
            {
                var r = await Send(HttpMethod.Post, chatUrl + "/fragments", alice, new SendFragmentRequest(message, i, 3, 1, new byte[16], null, payloads[i]));
                check($"rabbitmq e2e: fragment {i} accepted with 202", r.StatusCode == HttpStatusCode.Accepted);
            }
            check("rabbitmq e2e: three fragments wait in the recipient's queue", await Eventually(() => RabbitQueue(o, chat.ChatId, bobId).Ready == 3));
            check("rabbitmq e2e: the sender's own queue stays empty", RabbitQueue(o, chat.ChatId, aliceId).Ready == 0);

            // Боб подключается: фрагменты приходят по хабу и подтверждаются
            await using (var hub = await RawHub.ConnectAsync(baseUri, bob))
            {
                var got = new List<FragmentPush>();
                for (int i = 0; i < 3; i++)
                {
                    var p = await hub.NextAsync(8000);
                    if (p == null) break;
                    got.Add(p);
                    await hub.AckAsync(p.DeliveryId);
                }
                check("rabbitmq e2e: three fragments reach the client through RabbitMQ and SignalR", got.Count == 3);
                check("rabbitmq e2e: the content is intact", got.Count == 3 && got.OrderBy(p => p.Index).Select((p, i) => Same(p.Payload, payloads[i])).All(x => x));
                check("rabbitmq e2e: after the client's acknowledgements RabbitMQ holds nothing for Bob",
                    await Eventually(() => RabbitQueue(o, chat.ChatId, bobId) is (0, _) && delivery.PendingCount == 0, 8000));

                // получил, но не подтвердил и пропал
                await Send(HttpMethod.Post, chatUrl + "/fragments", alice, new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, Rnd(100, 44)));
                var unacked = await hub.NextAsync(8000);
                check("rabbitmq e2e: an extra fragment is pushed", unacked != null);
            }
            check("rabbitmq e2e: after the socket closes without an acknowledgement the fragment is back in the queue",
                await Eventually(() => RabbitQueue(o, chat.ChatId, bobId).Ready == 1, 8000));

            await using (var hub2 = await RawHub.ConnectAsync(baseUri, bob))
            {
                var again = await hub2.NextAsync(8000);
                check("rabbitmq e2e: the next connection receives it again", again != null);
                if (again != null) await hub2.AckAsync(again.DeliveryId);
                check("rabbitmq e2e: and now it is gone from RabbitMQ", await Eventually(() => RabbitQueue(o, chat.ChatId, bobId).Ready == 0, 8000));

                // Закрытие чата удаляет очереди в RabbitMQ
                var closed = await Send(HttpMethod.Post, chatUrl + "/close", alice);
                check("rabbitmq e2e: chat closed", closed.StatusCode == HttpStatusCode.OK);
                check("rabbitmq e2e: closing the chat deleted both queues in RabbitMQ",
                    await Eventually(() => RabbitQueue(o, chat.ChatId, bobId).Ready == -1 && RabbitQueue(o, chat.ChatId, aliceId).Ready == -1, 8000));
            }
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }
}
