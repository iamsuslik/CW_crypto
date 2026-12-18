using System.Net;
using System.Net.Http.Json;
using System.Numerics;
using System.Text;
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
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.Entities;
using MyCryptoProject.Server.Data.InMemory;
using MyCryptoProject.Server.Services;

public static class ChatChecks
{
    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    private sealed class Env
    {
        public FakeTime Time = new();
        public InMemoryUserStore Users = new();
        public InMemoryContactStore Contacts = new();
        public InMemoryChatStore Chats = new();
        public ContactService ContactSvc;
        public ChatService Chat;

        public Env(ChatOptions options = null)
        {
            var o = Options.Create(options ?? new ChatOptions());
            ContactSvc = new ContactService(Contacts, Users, Time, o);
            Chat = new ChatService(Chats, Contacts, Users, Time, o);
        }

        public async Task<Guid> AddUser(string login)
        {
            var u = new User { Id = Guid.NewGuid(), Login = login, LoginKey = login.ToLowerInvariant(), PasswordHash = "x", CreatedAtUtc = Time.GetUtcNow().UtcDateTime };
            if (!await Users.TryAddAsync(u)) throw new InvalidOperationException("duplicate test user " + login);
            return u.Id;
        }

        public Task Befriend(Guid owner, Guid contact)
            => Contacts.TryAddAsync(new Contact { OwnerId = owner, ContactUserId = contact, CreatedAtUtc = Time.GetUtcNow().UtcDateTime });

        /// <summary>Создаёт двух пользователей, у первого второй в контактах.</summary>
        public async Task<(Guid a, Guid b)> Pair(string a, string b)
        {
            Guid ia = await AddUser(a), ib = await AddUser(b);
            await Befriend(ia, ib);
            return (ia, ib);
        }
    }

    // Набор готовых пар DH: создание пары это возведение в степень по модулю 2048-битного числа, лишний раз не тратим время
    private static readonly Lazy<DiffieHellman[]> PoolLazy = new(() =>
        Enumerable.Range(0, 24).Select(_ => new DiffieHellman(DhGroup.Modp2048)).ToArray());
    private static DiffieHellman Dh(int i) => PoolLazy.Value[i % PoolLazy.Value.Length];

    private static byte[] Fixed(BigInteger v)
    {
        byte[] b = v.ToByteArray(isUnsigned: true, isBigEndian: true);
        var r = new byte[DhGroup.Modp2048.ByteLength];
        Buffer.BlockCopy(b, 0, r, r.Length - b.Length, b.Length);
        return r;
    }

    private static CreateChatRequest Req(string peer, DiffieHellman dh, string alg = "RC6", string mode = "CBC",
        string pad = "PKCS7", string group = "modp2048")
        => new(peer, alg, mode, pad, group, dh?.GetPublicKeyBytes());

    private static bool Same(byte[] a, byte[] b) => a != null && b != null && a.AsSpan().SequenceEqual(b);

    public static async Task RunAsync(Action<string, bool> check)
    {
        async Task Guard(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) { check($"chat checks section '{name}' threw {ex.GetType().Name}: {ex.Message}", false); }
        }

        await Guard("contacts", () => ContactChecks(check));
        await Guard("create", () => CreateChecks(check));
        await Guard("lifecycle", () => LifecycleChecks(check));
        await Guard("connect", () => ConnectChecks(check));
        await Guard("expiry", () => ExpiryChecks(check));
        await Guard("store contract", () => StoreChecks(check));
        await Guard("key agreement", () => KeyAgreementChecks(check));
        await Guard("concurrency", () => ConcurrencyChecks(check));
        await Guard("http", () => HttpChecks(check));
    }

    // ------------------------------------------------------------------
    // 1. Контакты
    // ------------------------------------------------------------------
    private static async Task ContactChecks(Action<string, bool> check)
    {
        var e = new Env(new ChatOptions { MaxContactsPerUser = 3 });
        Guid alice = await e.AddUser("Alice"), bob = await e.AddUser("Bob"), carol = await e.AddUser("Carol"), dave = await e.AddUser("Dave");

        // заявка: A -> B
        var r = await e.ContactSvc.AddAsync(alice, "  BOB ");
        check("chat contact: add by login sends a request (case-insensitive, trimmed)", r.IsOk && r.Value.UserId == bob && r.Value.Login == "Bob" && r.Value.Status == ContactStates.Pending);
        check("chat contact: duplicate request -> Conflict", (await e.ContactSvc.AddAsync(alice, "bob")).Status == OpStatus.Conflict);
        check("chat contact: self -> InvalidInput", (await e.ContactSvc.AddAsync(alice, "alice")).Status == OpStatus.InvalidInput);
        check("chat contact: unknown login -> NotFound", (await e.ContactSvc.AddAsync(alice, "nobody")).Status == OpStatus.NotFound);
        foreach (string bad in new[] { null, "", "   ", new string('a', 100) })
            check($"chat contact: bad input '{(bad == null ? "null" : bad.Length > 10 ? "long" : bad)}' -> InvalidInput",
                (await e.ContactSvc.AddAsync(alice, bad)).Status == OpStatus.InvalidInput);

        check("chat contact: a pending request is not a contact yet", (await e.ContactSvc.ListAsync(alice)).Count == 0 && (await e.ContactSvc.ListAsync(bob)).Count == 0);
        check("chat contact: a pending request does not allow a chat", !await e.Contacts.ExistsAsync(alice, bob));
        var reqA = await e.ContactSvc.ListRequestsAsync(alice);
        var reqB = await e.ContactSvc.ListRequestsAsync(bob);
        check("chat contact: the sender sees an outgoing request", reqA.Count == 1 && reqA[0].UserId == bob && !reqA[0].Incoming);
        check("chat contact: the receiver sees an incoming request", reqB.Count == 1 && reqB[0].UserId == alice && reqB[0].Incoming && reqB[0].Login == "Alice");
        check("chat contact: the sender cannot accept his own request", (await e.ContactSvc.AcceptAsync(alice, bob)).Status == OpStatus.NotFound);

        // принятие
        var acc = await e.ContactSvc.AcceptAsync(bob, alice);
        check("chat contact: accept -> Ok, accepted", acc.IsOk && acc.Value.UserId == alice && acc.Value.Status == ContactStates.Accepted);
        var list = await e.ContactSvc.ListAsync(alice);
        check("chat contact: list has the one contact", list.Count == 1 && list[0].UserId == bob && list[0].AddedAtUtc.Kind == DateTimeKind.Utc);
        check("chat contact: after accept the contact is mutual", (await e.ContactSvc.ListAsync(bob)).Count == 1 && await e.Contacts.ExistsAsync(alice, bob) && await e.Contacts.ExistsAsync(bob, alice));
        check("chat contact: no requests remain", (await e.ContactSvc.ListRequestsAsync(alice)).Count == 0 && (await e.ContactSvc.ListRequestsAsync(bob)).Count == 0);
        check("chat contact: accept twice -> NotFound", (await e.ContactSvc.AcceptAsync(bob, alice)).Status == OpStatus.NotFound);
        check("chat contact: adding an existing contact -> Conflict", (await e.ContactSvc.AddAsync(bob, "alice")).Status == OpStatus.Conflict);

        // отклонение
        check("chat contact: request to carol", (await e.ContactSvc.AddAsync(alice, "carol")).IsOk);
        check("chat contact: carol rejects -> Ok", (await e.ContactSvc.RejectAsync(carol, alice)).IsOk);
        check("chat contact: rejected request disappears and gives no contact",
            (await e.ContactSvc.ListRequestsAsync(alice)).Count == 0 && (await e.ContactSvc.ListAsync(carol)).Count == 0 && !await e.Contacts.ExistsAsync(alice, carol));
        check("chat contact: reject twice -> NotFound", (await e.ContactSvc.RejectAsync(carol, alice)).Status == OpStatus.NotFound);
        check("chat contact: after a rejection a new request can be sent", (await e.ContactSvc.AddAsync(alice, "carol")).IsOk);

        // встречная заявка = принятие
        var counter = await e.ContactSvc.AddAsync(carol, "alice");
        check("chat contact: a counter-request accepts the pending one", counter.IsOk && counter.Value.Status == ContactStates.Accepted
            && await e.Contacts.ExistsAsync(alice, carol) && await e.Contacts.ExistsAsync(carol, alice));

        // лимит (3): bob, carol + одна исходящая заявка
        Guid erin = await e.AddUser("Erin");
        check("chat contact: third entry ok (limit is 3)", (await e.ContactSvc.AddAsync(alice, "dave")).IsOk);
        check("chat contact: fourth -> LimitReached", (await e.ContactSvc.AddAsync(alice, "erin")).Status == OpStatus.LimitReached);
        check("chat contact: the refused one was not added", (await e.ContactSvc.ListRequestsAsync(alice)).Count == 1);

        // отзыв своей заявки и удаление контакта
        check("chat contact: withdraw own request -> Ok", (await e.ContactSvc.RemoveAsync(alice, dave)).IsOk);
        check("chat contact: dave no longer sees it", (await e.ContactSvc.ListRequestsAsync(dave)).Count == 0);
        check("chat contact: the receiver cannot reject a withdrawn request", (await e.ContactSvc.RejectAsync(dave, alice)).Status == OpStatus.NotFound);
        check("chat contact: remove ok", (await e.ContactSvc.RemoveAsync(alice, bob)).IsOk);
        check("chat contact: removal is mutual", (await e.ContactSvc.ListAsync(bob)).Count == 0 && !await e.Contacts.ExistsAsync(bob, alice));
        check("chat contact: remove twice -> NotFound", (await e.ContactSvc.RemoveAsync(alice, bob)).Status == OpStatus.NotFound);
        check("chat contact: the other side cannot remove it again -> NotFound", (await e.ContactSvc.RemoveAsync(bob, alice)).Status == OpStatus.NotFound);
        check("chat contact: remove unknown id -> NotFound", (await e.ContactSvc.RemoveAsync(alice, Guid.NewGuid())).Status == OpStatus.NotFound);
        check("chat contact: removing frees the limit slot", (await e.ContactSvc.AddAsync(alice, "erin")).IsOk);

        // лимит принимающей стороны
        var e3 = new Env(new ChatOptions { MaxContactsPerUser = 1 });
        Guid p1 = await e3.AddUser("P1"), p2 = await e3.AddUser("P2"), p3 = await e3.AddUser("P3");
        await e3.ContactSvc.AddAsync(p1, "p3");
        await e3.ContactSvc.AddAsync(p2, "p3");
        check("chat contact: the receiver's limit is checked on accept", (await e3.ContactSvc.AcceptAsync(p3, p1)).IsOk
            && (await e3.ContactSvc.AcceptAsync(p3, p2)).Status == OpStatus.LimitReached);

        // параллельное добавление одной пары: успех ровно у одного запроса
        var e2 = new Env();
        Guid x = await e2.AddUser("X"), y = await e2.AddUser("Y");
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => e2.ContactSvc.AddAsync(x, "y"))));
        check("chat contact: 20 parallel requests of one pair: exactly one succeeds", results.Count(z => z.IsOk) == 1 && results.Count(z => z.Status == OpStatus.Conflict) == 19);
    }

    // ------------------------------------------------------------------
    // 2. Создание чата и проверка входных данных
    // ------------------------------------------------------------------
    private static async Task CreateChecks(Action<string, bool> check)
    {
        var e = new Env(new ChatOptions { MaxOpenChatsPerUser = 1000 });
        var (alice, bob) = await e.Pair("Alice", "Bob");
        Guid carol = await e.AddUser("Carol");

        var ok = await e.Chat.CreateAsync(alice, Req("bob", Dh(0), "rc6", "cbc", "pkcs7", "MODP2048"));
        check("chat create: ok -> pending, names canonicalised",
            ok.IsOk && ok.Value.State == ChatStates.Pending && ok.Value.Algorithm == "RC6" && ok.Value.Mode == "CBC"
            && ok.Value.Padding == "PKCS7" && ok.Value.GroupId == "modp2048");
        check("chat create: stores A, no B, not connected, parties named",
            Same(ok.Value.InitiatorPublicKey, Dh(0).GetPublicKeyBytes()) && ok.Value.PeerPublicKey == null
            && !ok.Value.InitiatorConnected && !ok.Value.PeerConnected
            && ok.Value.InitiatorId == alice && ok.Value.InitiatorLogin == "Alice" && ok.Value.PeerId == bob && ok.Value.PeerLogin == "Bob"
            && ok.Value.ChatId != Guid.Empty && ok.Value.ClosedAtUtc == null && ok.Value.CreatedAtUtc.Kind == DateTimeKind.Utc);

        // все допустимые сочетания алгоритм x режим x набивка
        string[] algs = { "RC6", "Twofish" };
        string[] modes = Enum.GetNames<CipherMode>();
        string[] pads = Enum.GetNames<PaddingMode>();
        int accepted = 0, total = 0;
        foreach (var a in algs) foreach (var m in modes) foreach (var p in pads)
        {
            total++;
            var r = await e.Chat.CreateAsync(alice, Req("bob", Dh(1), a, m, p));
            if (r.IsOk && r.Value.Algorithm == a && r.Value.Mode == m && r.Value.Padding == p) accepted++;
        }
        check($"chat create: all {total} algorithm/mode/padding combinations accepted", accepted == total && total == 56);

        // отказы
        async Task<OpStatus> St(CreateChatRequest rq, Guid who) => (await e.Chat.CreateAsync(who, rq)).Status;
        check("chat create: null request -> InvalidInput", (await e.Chat.CreateAsync(alice, null)).Status == OpStatus.InvalidInput);
        check("chat create: unknown peer -> NotFound", await St(Req("ghost", Dh(0)), alice) == OpStatus.NotFound);
        check("chat create: self -> InvalidInput", await St(Req("alice", Dh(0)), alice) == OpStatus.InvalidInput);
        check("chat create: peer not in contacts -> Forbidden", await St(Req("carol", Dh(0)), alice) == OpStatus.Forbidden);
        check("chat create: contact is one-directional (bob has no alice in contacts) -> Forbidden", await St(Req("alice", Dh(0)), bob) == OpStatus.Forbidden);
        check("chat create: empty/blank/null login -> InvalidInput",
            await St(Req("", Dh(0)), alice) == OpStatus.InvalidInput && await St(Req("  ", Dh(0)), alice) == OpStatus.InvalidInput && await St(Req(null, Dh(0)), alice) == OpStatus.InvalidInput);

        foreach (string bad in new[] { "AES", "", null, "1", "RC6;", "rc 6" })
            check($"chat create: bad algorithm '{bad ?? "null"}' -> InvalidInput", await St(Req("bob", Dh(0), bad), alice) == OpStatus.InvalidInput);
        foreach (string bad in new[] { "XTS", "", null, "1", "CBC, CFB", "5" })
            check($"chat create: bad mode '{bad ?? "null"}' -> InvalidInput", await St(Req("bob", Dh(0), "RC6", bad), alice) == OpStatus.InvalidInput);
        foreach (string bad in new[] { "PKCS5", "", null, "0", "Zeros, PKCS7" })
            check($"chat create: bad padding '{bad ?? "null"}' -> InvalidInput", await St(Req("bob", Dh(0), "RC6", "CBC", bad), alice) == OpStatus.InvalidInput);
        foreach (string bad in new[] { "modp3072", "", null, "modp1024" })
            check($"chat create: bad group '{bad ?? "null"}' -> InvalidInput", await St(Req("bob", Dh(0), "RC6", "CBC", "PKCS7", bad), alice) == OpStatus.InvalidInput);

        // недопустимые открытые значения DH
        var g = DhGroup.Modp2048;
        BigInteger nonSubgroup = 3;
        while (BigInteger.ModPow(nonSubgroup, g.Q, g.P).IsOne) nonSubgroup++;
        var badKeys = new (string name, byte[] key)[]
        {
            ("null", null),
            ("empty", Array.Empty<byte>()),
            ("255 bytes", new byte[255]),
            ("257 bytes", new byte[257]),
            ("zero", Fixed(0)),
            ("one", Fixed(1)),
            ("p-1", Fixed(g.P - 1)),
            ("p", Fixed(g.P)),
            ("p+1", Fixed(g.P + 1)),
            ("not in the subgroup", Fixed(nonSubgroup)),
        };
        foreach (var (name, key) in badKeys)
            check($"chat create: bad public key ({name}) -> InvalidInput",
                (await e.Chat.CreateAsync(alice, new CreateChatRequest("bob", "RC6", "CBC", "PKCS7", "modp2048", key))).Status == OpStatus.InvalidInput);
        check("chat create: key g=2 is a valid public value", (await e.Chat.CreateAsync(alice, new CreateChatRequest("bob", "RC6", "CBC", "PKCS7", "modp2048", Fixed(2)))).IsOk);

        int before = (await e.Chat.ListAsync(alice)).Count;
        await St(Req("ghost", Dh(0)), alice);
        await St(Req("bob", Dh(0), "AES"), alice);
        check("chat create: rejected requests create nothing", (await e.Chat.ListAsync(alice)).Count == before);

        // клонирование: изменение массива после вызова не меняет сохранённое значение
        byte[] keyCopy = Dh(2).GetPublicKeyBytes();
        var created = await e.Chat.CreateAsync(alice, new CreateChatRequest("bob", "RC6", "CBC", "PKCS7", "modp2048", keyCopy));
        Array.Clear(keyCopy);
        check("chat create: stored A does not alias the caller's array", Same((await e.Chat.GetAsync(alice, created.Value.ChatId)).Value.InitiatorPublicKey, Dh(2).GetPublicKeyBytes()));

        // лимит открытых чатов
        var e2 = new Env(new ChatOptions { MaxOpenChatsPerUser = 3 });
        var (a2, b2) = await e2.Pair("A2", "B2");
        var c1 = await e2.Chat.CreateAsync(a2, Req("b2", Dh(0)));
        await e2.Chat.CreateAsync(a2, Req("b2", Dh(1)));
        await e2.Chat.CreateAsync(a2, Req("b2", Dh(2)));
        check("chat create: open-chat limit -> LimitReached", (await e2.Chat.CreateAsync(a2, Req("b2", Dh(3)))).Status == OpStatus.LimitReached);
        await e2.Chat.CloseAsync(a2, c1.Value.ChatId);
        check("chat create: closing a chat frees a slot", (await e2.Chat.CreateAsync(a2, Req("b2", Dh(3)))).IsOk);
        check("chat create: the limit also counts chats where the user is the invited party", (await e2.Chat.ListAsync(b2)).Count(c => c.State != ChatStates.Closed) == 3);
    }

    // ------------------------------------------------------------------
    // 3. Жизненный цикл, права доступа
    // ------------------------------------------------------------------
    private static async Task LifecycleChecks(Action<string, bool> check)
    {
        var e = new Env();
        var (alice, bob) = await e.Pair("Alice", "Bob");
        Guid carol = await e.AddUser("Carol");

        var created = await e.Chat.CreateAsync(alice, Req("bob", Dh(0), "Twofish", "CTR", "Zeros"));
        Guid id = created.Value.ChatId;

        // видимость
        var bobSees = await e.Chat.GetAsync(bob, id);
        check("chat life: invited user sees the invitation with A", bobSees.IsOk && bobSees.Value.State == ChatStates.Pending && Same(bobSees.Value.InitiatorPublicKey, Dh(0).GetPublicKeyBytes()));
        check("chat life: both lists contain the chat", (await e.Chat.ListAsync(alice)).Any(c => c.ChatId == id) && (await e.Chat.ListAsync(bob)).Any(c => c.ChatId == id));
        check("chat life: stranger's list is empty", (await e.Chat.ListAsync(carol)).Count == 0);

        // чужой и несуществующий неотличимы
        var strangerGet = await e.Chat.GetAsync(carol, id);
        var missingGet = await e.Chat.GetAsync(carol, Guid.NewGuid());
        check("chat life: stranger Get -> NotFound, same as a missing id", strangerGet.Status == OpStatus.NotFound && missingGet.Status == OpStatus.NotFound && strangerGet.Message == missingGet.Message);
        check("chat life: stranger Accept/Reject/Close/Connect/Disconnect -> NotFound",
            (await e.Chat.AcceptAsync(carol, id, Dh(5).GetPublicKeyBytes())).Status == OpStatus.NotFound
            && (await e.Chat.RejectAsync(carol, id)).Status == OpStatus.NotFound
            && (await e.Chat.CloseAsync(carol, id)).Status == OpStatus.NotFound
            && (await e.Chat.ConnectAsync(carol, id)).Status == OpStatus.NotFound
            && (await e.Chat.DisconnectAsync(carol, id)).Status == OpStatus.NotFound);
        check("chat life: stranger could not change anything", (await e.Chat.GetAsync(alice, id)).Value.State == ChatStates.Pending);

        // инициатор не может принять и отклонить
        check("chat life: initiator Accept -> Forbidden", (await e.Chat.AcceptAsync(alice, id, Dh(5).GetPublicKeyBytes())).Status == OpStatus.Forbidden);
        check("chat life: initiator Reject -> Forbidden", (await e.Chat.RejectAsync(alice, id)).Status == OpStatus.Forbidden);

        // плохое значение B не принимается и чат остаётся ожидающим
        check("chat life: Accept with null key -> InvalidInput", (await e.Chat.AcceptAsync(bob, id, null)).Status == OpStatus.InvalidInput);
        check("chat life: Accept with zero key -> InvalidInput", (await e.Chat.AcceptAsync(bob, id, Fixed(0))).Status == OpStatus.InvalidInput);
        check("chat life: Accept with short key -> InvalidInput", (await e.Chat.AcceptAsync(bob, id, new byte[10])).Status == OpStatus.InvalidInput);
        check("chat life: Accept with p-1 -> InvalidInput", (await e.Chat.AcceptAsync(bob, id, Fixed(DhGroup.Modp2048.P - 1))).Status == OpStatus.InvalidInput);
        check("chat life: bad Accepts left the chat pending", (await e.Chat.GetAsync(bob, id)).Value.State == ChatStates.Pending);

        // принятие
        var accepted = await e.Chat.AcceptAsync(bob, id, Dh(1).GetPublicKeyBytes());
        check("chat life: Accept ok -> active, B stored", accepted.IsOk && accepted.Value.State == ChatStates.Active && Same(accepted.Value.PeerPublicKey, Dh(1).GetPublicKeyBytes()));
        check("chat life: initiator now sees B", Same((await e.Chat.GetAsync(alice, id)).Value.PeerPublicKey, Dh(1).GetPublicKeyBytes()));
        var again = await e.Chat.AcceptAsync(bob, id, Dh(2).GetPublicKeyBytes());
        check("chat life: second Accept -> Conflict", again.Status == OpStatus.Conflict);
        check("chat life: second Accept did not replace B", Same((await e.Chat.GetAsync(alice, id)).Value.PeerPublicKey, Dh(1).GetPublicKeyBytes()));
        check("chat life: Reject after Accept -> Conflict", (await e.Chat.RejectAsync(bob, id)).Status == OpStatus.Conflict);

        // закрытие
        var closed = await e.Chat.CloseAsync(alice, id);
        check("chat life: Close -> closed, keys wiped, time set", closed.IsOk && closed.Value.State == ChatStates.Closed
            && closed.Value.InitiatorPublicKey == null && closed.Value.PeerPublicKey == null && closed.Value.ClosedAtUtc.HasValue);
        var raw = await e.Chats.FindByIdAsync(id);
        check("chat life: the stored record has no public keys after Close", raw.InitiatorPublicKey == null && raw.PeerPublicKey == null && raw.State == ChatState.Closed);
        check("chat life: the other party sees 'closed'", (await e.Chat.GetAsync(bob, id)).Value.State == ChatStates.Closed);
        check("chat life: Close is idempotent", (await e.Chat.CloseAsync(alice, id)).IsOk && (await e.Chat.CloseAsync(bob, id)).IsOk);
        check("chat life: Accept after Close -> Conflict", (await e.Chat.AcceptAsync(bob, id, Dh(3).GetPublicKeyBytes())).Status == OpStatus.Conflict);
        check("chat life: Connect after Close -> Conflict", (await e.Chat.ConnectAsync(bob, id)).Status == OpStatus.Conflict);

        // отклонение
        var c2 = (await e.Chat.CreateAsync(alice, Req("bob", Dh(4)))).Value.ChatId;
        var rejected = await e.Chat.RejectAsync(bob, c2);
        check("chat life: Reject -> closed, keys wiped", rejected.IsOk && rejected.Value.State == ChatStates.Closed && rejected.Value.InitiatorPublicKey == null);
        check("chat life: Reject twice -> Conflict", (await e.Chat.RejectAsync(bob, c2)).Status == OpStatus.Conflict);

        // отмена приглашения создателем
        var c3 = (await e.Chat.CreateAsync(alice, Req("bob", Dh(5)))).Value.ChatId;
        check("chat life: initiator cancels a pending invitation", (await e.Chat.CloseAsync(alice, c3)).Value.State == ChatStates.Closed);
        check("chat life: Accept of a cancelled invitation -> Conflict", (await e.Chat.AcceptAsync(bob, c3, Dh(6).GetPublicKeyBytes())).Status == OpStatus.Conflict);

        // закрыть может и приглашённый
        var c4 = (await e.Chat.CreateAsync(alice, Req("bob", Dh(7)))).Value.ChatId;
        await e.Chat.AcceptAsync(bob, c4, Dh(8).GetPublicKeyBytes());
        check("chat life: the invited party can close an active chat", (await e.Chat.CloseAsync(bob, c4)).Value.State == ChatStates.Closed);

        // удаление из контактов не трогает существующий чат, но закрывает создание новых
        var c5 = (await e.Chat.CreateAsync(alice, Req("bob", Dh(9)))).Value.ChatId;
        await e.Chat.AcceptAsync(bob, c5, Dh(10).GetPublicKeyBytes());
        await e.ContactSvc.RemoveAsync(alice, bob);
        check("chat life: removing a contact keeps the existing chat active", (await e.Chat.GetAsync(alice, c5)).Value.State == ChatStates.Active);
        check("chat life: ... but a new chat with them is forbidden", (await e.Chat.CreateAsync(alice, Req("bob", Dh(11)))).Status == OpStatus.Forbidden);
    }

    // ------------------------------------------------------------------
    // 4. Подключение и отключение
    // ------------------------------------------------------------------
    private static async Task ConnectChecks(Action<string, bool> check)
    {
        var e = new Env();
        var (alice, bob) = await e.Pair("Alice", "Bob");
        Guid carol = await e.AddUser("Carol");
        Guid id = (await e.Chat.CreateAsync(alice, Req("bob", Dh(0)))).Value.ChatId;

        check("chat conn: Connect to a pending chat -> Conflict", (await e.Chat.ConnectAsync(alice, id)).Status == OpStatus.Conflict);
        var dPending = await e.Chat.DisconnectAsync(alice, id);
        check("chat conn: Disconnect on a pending chat is a harmless no-op", dPending.IsOk && !dPending.Value.InitiatorConnected);

        await e.Chat.AcceptAsync(bob, id, Dh(1).GetPublicKeyBytes());

        var ca = await e.Chat.ConnectAsync(alice, id);
        check("chat conn: initiator connects (only their flag)", ca.IsOk && ca.Value.InitiatorConnected && !ca.Value.PeerConnected);
        var cb = await e.Chat.ConnectAsync(bob, id);
        check("chat conn: peer connects too", cb.IsOk && cb.Value.InitiatorConnected && cb.Value.PeerConnected);
        check("chat conn: Connect is idempotent", (await e.Chat.ConnectAsync(bob, id)).Value.PeerConnected);
        check("chat conn: stranger cannot connect", (await e.Chat.ConnectAsync(carol, id)).Status == OpStatus.NotFound);

        var da = await e.Chat.DisconnectAsync(alice, id);
        check("chat conn: one client disconnects, the chat stays active and the other stays connected",
            da.IsOk && !da.Value.InitiatorConnected && da.Value.PeerConnected && da.Value.State == ChatStates.Active);
        var db = await e.Chat.DisconnectAsync(bob, id);
        check("chat conn: both disconnected, the chat is still active", !db.Value.InitiatorConnected && !db.Value.PeerConnected && db.Value.State == ChatStates.Active);
        check("chat conn: reconnect after disconnect", (await e.Chat.ConnectAsync(alice, id)).Value.InitiatorConnected);
        check("chat conn: Disconnect twice is fine", (await e.Chat.DisconnectAsync(alice, id)).IsOk && (await e.Chat.DisconnectAsync(alice, id)).IsOk);

        await e.Chat.ConnectAsync(alice, id);
        await e.Chat.ConnectAsync(bob, id);
        var closed = await e.Chat.CloseAsync(alice, id);
        check("chat conn: Close resets both flags", closed.Value.State == ChatStates.Closed && !closed.Value.InitiatorConnected && !closed.Value.PeerConnected);
        check("chat conn: Disconnect on a closed chat is a no-op", (await e.Chat.DisconnectAsync(bob, id)).IsOk);
    }

    // ------------------------------------------------------------------
    // 5. Сроки: просроченные приглашения и хранение закрытых чатов
    // ------------------------------------------------------------------
    private static async Task ExpiryChecks(Action<string, bool> check)
    {
        var e = new Env(new ChatOptions { InviteLifetimeDays = 7, ClosedRetentionDays = 7 });
        var (alice, bob) = await e.Pair("Alice", "Bob");

        Guid pending = (await e.Chat.CreateAsync(alice, Req("bob", Dh(0)))).Value.ChatId;
        Guid active = (await e.Chat.CreateAsync(alice, Req("bob", Dh(1)))).Value.ChatId;
        await e.Chat.AcceptAsync(bob, active, Dh(2).GetPublicKeyBytes());

        e.Time.Advance(TimeSpan.FromDays(6) + TimeSpan.FromHours(23));
        check("chat expiry: an invitation younger than 7 days is still pending", (await e.Chat.GetAsync(bob, pending)).Value.State == ChatStates.Pending);

        e.Time.Advance(TimeSpan.FromHours(2));
        var expired = await e.Chat.GetAsync(bob, pending);
        check("chat expiry: after 7 days the invitation is closed and its key is wiped",
            expired.IsOk && expired.Value.State == ChatStates.Closed && expired.Value.InitiatorPublicKey == null);
        check("chat expiry: accepting an expired invitation -> Conflict", (await e.Chat.AcceptAsync(bob, pending, Dh(3).GetPublicKeyBytes())).Status == OpStatus.Conflict);
        check("chat expiry: an active chat never expires", (await e.Chat.GetAsync(alice, active)).Value.State == ChatStates.Active);

        e.Time.Advance(TimeSpan.FromDays(30));
        check("chat expiry: ... even after 30 more days", (await e.Chat.GetAsync(alice, active)).Value.State == ChatStates.Active);

        // закрытый чат остаётся виден 7 дней, затем исчезает
        Guid c = (await e.Chat.CreateAsync(alice, Req("bob", Dh(4)))).Value.ChatId;
        await e.Chat.CloseAsync(alice, c);
        e.Time.Advance(TimeSpan.FromDays(6));
        check("chat expiry: a closed chat is still listed after 6 days", (await e.Chat.ListAsync(bob)).Any(x => x.ChatId == c));
        e.Time.Advance(TimeSpan.FromDays(2));
        check("chat expiry: ... and removed after 8 days", !(await e.Chat.ListAsync(bob)).Any(x => x.ChatId == c) && (await e.Chat.GetAsync(bob, c)).Status == OpStatus.NotFound);
        check("chat expiry: the old closed invitation is removed too", (await e.Chat.GetAsync(bob, pending)).Status == OpStatus.NotFound);
        check("chat expiry: the active chat survives the cleanup", (await e.Chat.GetAsync(bob, active)).IsOk);
    }

    // ------------------------------------------------------------------
    // 5б. Контракт хранилища чатов, напрямую (без сервиса).
    // Сервис проверяет правила сам, но хранилище обязано защищать себя от гонки: пока сервис читал запись,
    // чат могли закрыть или принять. EF-версия должна вести себя ровно так же (там это условия в WHERE).
    // ------------------------------------------------------------------
    private static async Task StoreChecks(Action<string, bool> check)
    {
        var s = new InMemoryChatStore();
        DateTime now = new(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), stranger = Guid.NewGuid();

        Chat New(DateTime created) => new()
        {
            Id = Guid.NewGuid(), InitiatorId = a, PeerId = b, Algorithm = "RC6", Mode = "CBC", Padding = "PKCS7", GroupId = "modp2048",
            InitiatorPublicKey = Dh(0).GetPublicKeyBytes(), State = ChatState.Pending, CreatedAtUtc = created
        };

        var c = New(now);
        await s.AddAsync(c);
        check("chat store: AddAsync with a duplicate id throws", await ThrowsAsync(() => s.AddAsync(c)));

        // изоляция: изменение возвращённой копии не меняет хранилище
        var copy = await s.FindByIdAsync(c.Id);
        copy.State = ChatState.Closed; copy.InitiatorPublicKey[0] ^= 0xFF;
        var fresh = await s.FindByIdAsync(c.Id);
        check("chat store: returned records are copies", fresh.State == ChatState.Pending && Same(fresh.InitiatorPublicKey, Dh(0).GetPublicKeyBytes()));
        check("chat store: unknown id -> null", await s.FindByIdAsync(Guid.NewGuid()) == null);

        // TryAccept
        check("chat store: TryAccept by the wrong user -> false", !await s.TryAcceptAsync(c.Id, stranger, Dh(1).GetPublicKeyBytes()));
        check("chat store: TryAccept by the initiator -> false", !await s.TryAcceptAsync(c.Id, a, Dh(1).GetPublicKeyBytes()));
        check("chat store: TryAccept on an unknown chat -> false", !await s.TryAcceptAsync(Guid.NewGuid(), b, Dh(1).GetPublicKeyBytes()));
        check("chat store: TryAccept by the invited user -> true", await s.TryAcceptAsync(c.Id, b, Dh(1).GetPublicKeyBytes()));
        check("chat store: TryAccept twice -> false, B unchanged", !await s.TryAcceptAsync(c.Id, b, Dh(2).GetPublicKeyBytes())
            && Same((await s.FindByIdAsync(c.Id)).PeerPublicKey, Dh(1).GetPublicKeyBytes()));

        // TrySetConnected
        var p = New(now); await s.AddAsync(p);
        check("chat store: TrySetConnected on a pending chat -> false, flags untouched",
            !await s.TrySetConnectedAsync(p.Id, a, true) && !(await s.FindByIdAsync(p.Id)).InitiatorConnected);
        check("chat store: TrySetConnected by the initiator on an active chat -> true", await s.TrySetConnectedAsync(c.Id, a, true) && (await s.FindByIdAsync(c.Id)).InitiatorConnected);
        check("chat store: TrySetConnected by a stranger -> false", !await s.TrySetConnectedAsync(c.Id, stranger, true));
        check("chat store: TrySetConnected by the peer sets only the peer flag", await s.TrySetConnectedAsync(c.Id, b, true) && (await s.FindByIdAsync(c.Id)).PeerConnected);

        // TryClose
        check("chat store: TryClose(pendingOnly) on an active chat -> false, still active",
            !await s.TryCloseAsync(c.Id, now, pendingOnly: true) && (await s.FindByIdAsync(c.Id)).State == ChatState.Active);
        check("chat store: TryClose(pendingOnly) on a pending chat -> true", await s.TryCloseAsync(p.Id, now, pendingOnly: true));
        check("chat store: TryClose on an active chat -> true, keys wiped, flags reset, time set",
            await s.TryCloseAsync(c.Id, now.AddMinutes(5), pendingOnly: false)
            && await s.FindByIdAsync(c.Id) is { State: ChatState.Closed, InitiatorPublicKey: null, PeerPublicKey: null, InitiatorConnected: false, PeerConnected: false } z
            && z.ClosedAtUtc == now.AddMinutes(5));
        check("chat store: TryClose twice -> false", !await s.TryCloseAsync(c.Id, now, false));
        check("chat store: TryClose on an unknown chat -> false", !await s.TryCloseAsync(Guid.NewGuid(), now, false));
        check("chat store: TrySetConnected on a closed chat -> false", !await s.TrySetConnectedAsync(c.Id, a, true));

        // очистка
        var old = New(now.AddDays(-10)); var young = New(now.AddDays(-1)); var activeOld = New(now.AddDays(-10));
        await s.AddAsync(old); await s.AddAsync(young); await s.AddAsync(activeOld);
        await s.TryAcceptAsync(activeOld.Id, b, Dh(3).GetPublicKeyBytes());
        int closedN = await s.CloseStalePendingAsync(now.AddDays(-7), now);
        check("chat store: CloseStalePending closes only old pending chats", closedN == 1
            && (await s.FindByIdAsync(old.Id)).State == ChatState.Closed
            && (await s.FindByIdAsync(young.Id)).State == ChatState.Pending
            && (await s.FindByIdAsync(activeOld.Id)).State == ChatState.Active);

        int deleted = await s.DeleteClosedBeforeAsync(now.AddMinutes(1));
        // закрыты в момент now: p и old (удаляются, граница now+1 мин); c закрыт в now+5 мин (остаётся)
        check("chat store: DeleteClosedBefore removes only closed chats older than the cut-off",
            deleted == 2 && await s.FindByIdAsync(p.Id) == null && await s.FindByIdAsync(old.Id) == null && await s.FindByIdAsync(c.Id) != null);
        check("chat store: open chats survive DeleteClosedBefore", await s.FindByIdAsync(young.Id) != null && await s.FindByIdAsync(activeOld.Id) != null);
        check("chat store: CountOpenForUser counts only pending and active",
            await s.CountOpenForUserAsync(a) == 2 && await s.CountOpenForUserAsync(stranger) == 0);

        // хранилище контактов
        var cs = new InMemoryContactStore();
        var ct1 = new Contact { OwnerId = a, ContactUserId = b, CreatedAtUtc = now };
        check("chat store: contact add -> true, duplicate -> false", await cs.TryAddAsync(ct1) && !await cs.TryAddAsync(ct1));
        check("chat store: contact Exists is directional", await cs.ExistsAsync(a, b) && !await cs.ExistsAsync(b, a));
        check("chat store: contact Count/List", await cs.CountAsync(a) == 1 && (await cs.ListAsync(a)).Count == 1 && await cs.CountAsync(b) == 0);
        check("chat store: contact Remove -> true, then false", await cs.RemoveAsync(a, b) && !await cs.RemoveAsync(a, b));
    }

    private static async Task<bool> ThrowsAsync(Func<Task> action)
    {
        try { await action(); return false; }
        catch { return true; }
    }

    // ------------------------------------------------------------------
    // 6. Полный обмен ключами: у обоих получается один и тот же ключ, сервер его не знает
    // ------------------------------------------------------------------
    private static async Task KeyAgreementChecks(Action<string, bool> check)
    {
        var e = new Env();
        var (alice, bob) = await e.Pair("Alice", "Bob");

        foreach (CipherAlgorithm alg in new[] { CipherAlgorithm.RC6, CipherAlgorithm.Twofish })
        {
            string name = alg.ToString();
            var a = new DiffieHellman(DhGroup.Modp2048);   // секрет a живёт только у Алисы
            var b = new DiffieHellman(DhGroup.Modp2048);   // секрет b живёт только у Боба

            var created = (await e.Chat.CreateAsync(alice, new CreateChatRequest("bob", name, "CBC", "PKCS7", "modp2048", a.GetPublicKeyBytes()))).Value;

            // Боб получает A от сервера, считает свою сторону и отвечает значением B
            var invitation = (await e.Chat.GetAsync(bob, created.ChatId)).Value;
            byte[] zBob = b.ComputeSharedSecret(invitation.InitiatorPublicKey);
            await e.Chat.AcceptAsync(bob, created.ChatId, b.GetPublicKeyBytes());

            // Алиса получает B от сервера
            var active = (await e.Chat.GetAsync(alice, created.ChatId)).Value;
            byte[] zAlice = a.ComputeSharedSecret(active.PeerPublicKey);

            check($"chat dh {name}: both sides get the same shared secret through the server", Same(zAlice, zBob));

            byte[] keyA = ChatKeyDerivation.DeriveChatKey(zAlice, created.ChatId, alg);
            byte[] keyB = ChatKeyDerivation.DeriveChatKey(zBob, created.ChatId, alg);
            check($"chat dh {name}: both sides derive the same 32-byte chat key", Same(keyA, keyB) && keyA.Length == 32);

            string fpA = DiffieHellman.Fingerprint(a.GetPublicKeyBytes(), active.PeerPublicKey);
            string fpB = DiffieHellman.Fingerprint(invitation.InitiatorPublicKey, b.GetPublicKeyBytes());
            check($"chat dh {name}: fingerprints match on both sides", fpA == fpB && fpA.Length > 0);

            // сервер хранит только открытые значения: ни общий секрет, ни ключ в записи не встречаются
            var raw = await e.Chats.FindByIdAsync(created.ChatId);
            check($"chat dh {name}: the server record holds neither the secret nor the key",
                !Same(raw.InitiatorPublicKey, zAlice) && !Same(raw.PeerPublicKey, zAlice)
                && !Same(raw.InitiatorPublicKey, keyA) && !Same(raw.PeerPublicKey, keyA));
        }

        // подмена B «сервером»: Алиса получила бы другое значение и другой ключ, а отпечатки разошлись бы
        var a2 = new DiffieHellman(DhGroup.Modp2048);
        var b2 = new DiffieHellman(DhGroup.Modp2048);
        var evil = new DiffieHellman(DhGroup.Modp2048);
        byte[] zReal = b2.ComputeSharedSecret(a2.GetPublicKeyBytes());
        byte[] zForged = a2.ComputeSharedSecret(evil.GetPublicKeyBytes());
        string fpReal = DiffieHellman.Fingerprint(a2.GetPublicKeyBytes(), b2.GetPublicKeyBytes());
        string fpForged = DiffieHellman.Fingerprint(a2.GetPublicKeyBytes(), evil.GetPublicKeyBytes());
        check("chat dh: substitution of B changes the secret and the fingerprint (why the fingerprint check matters)", !Same(zReal, zForged) && fpReal != fpForged);

        // один и тот же секрет Z в разных чатах и для разных алгоритмов даёт разные ключи
        byte[] z = new byte[256]; z[0] = 1; z[255] = 7;
        Guid c1 = Guid.NewGuid(), c2 = Guid.NewGuid();
        check("chat dh: same secret, different chatId -> different keys", !Same(ChatKeyDerivation.DeriveChatKey(z, c1, CipherAlgorithm.RC6), ChatKeyDerivation.DeriveChatKey(z, c2, CipherAlgorithm.RC6)));
        check("chat dh: same secret and chatId, different algorithm -> different keys", !Same(ChatKeyDerivation.DeriveChatKey(z, c1, CipherAlgorithm.RC6), ChatKeyDerivation.DeriveChatKey(z, c1, CipherAlgorithm.Twofish)));
    }

    // ------------------------------------------------------------------
    // 7. Параллельные запросы
    // ------------------------------------------------------------------
    private static async Task ConcurrencyChecks(Action<string, bool> check)
    {
        var e = new Env();
        var (alice, bob) = await e.Pair("Alice", "Bob");

        // 20 одновременных «принять» с разными значениями: успех ровно у одного, и сохранено именно его значение
        Guid id = (await e.Chat.CreateAsync(alice, Req("bob", Dh(0)))).Value.ChatId;
        var attempts = await Task.WhenAll(Enumerable.Range(1, 20).Select(i =>
            Task.Run(async () => (i, await e.Chat.AcceptAsync(bob, id, Dh(i).GetPublicKeyBytes())))));
        var winners = attempts.Where(x => x.Item2.IsOk).ToList();
        check("chat race: 20 parallel Accepts: exactly one wins", winners.Count == 1 && attempts.Count(x => x.Item2.Status == OpStatus.Conflict) == 19);
        check("chat race: the stored B is the winner's B", winners.Count == 1 && Same((await e.Chat.GetAsync(alice, id)).Value.PeerPublicKey, Dh(winners[0].i).GetPublicKeyBytes()));

        // жёсткая гонка на уровне хранилища: несколько потоков стартуют одновременно (барьер), много раундов.
        // Условное обновление обязано быть атомарным: «принять» удаётся ровно одному из потоков.
        {
            var store = new InMemoryChatStore();
            Guid initiator = Guid.NewGuid(), invited = Guid.NewGuid();
            int wrongWinners = 0;
            for (int round = 0; round < 400; round++)
            {
                var chat = new Chat
                {
                    Id = Guid.NewGuid(), InitiatorId = initiator, PeerId = invited, Algorithm = "RC6", Mode = "CBC", Padding = "PKCS7",
                    GroupId = "modp2048", InitiatorPublicKey = new byte[] { 1 }, State = ChatState.Pending, CreatedAtUtc = DateTime.UtcNow
                };
                await store.AddAsync(chat);
                const int racers = 6;
                using var barrier = new Barrier(racers);
                int wins = 0;
                var threads = Enumerable.Range(0, racers).Select(i => new Thread(() =>
                {
                    barrier.SignalAndWait();
                    if (store.TryAcceptAsync(chat.Id, invited, new byte[] { (byte)(i + 1) }).GetAwaiter().GetResult())
                        Interlocked.Increment(ref wins);
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());
                if (wins != 1) wrongWinners++;
            }
            check("chat race: 400 rounds x 6 simultaneous threads: TryAccept succeeds for exactly one", wrongWinners == 0);
        }

        // Accept и Close одновременно: итог всегда согласован
        int bad = 0;
        for (int round = 0; round < 25; round++)
        {
            Guid c = (await e.Chat.CreateAsync(alice, Req("bob", Dh(round)))).Value.ChatId;
            await Task.WhenAll(
                Task.Run(() => e.Chat.AcceptAsync(bob, c, Dh(round + 1).GetPublicKeyBytes())),
                Task.Run(() => e.Chat.CloseAsync(alice, c)));
            var raw = await e.Chats.FindByIdAsync(c);
            bool consistent = raw.State switch
            {
                ChatState.Closed => raw.InitiatorPublicKey == null && raw.PeerPublicKey == null && raw.ClosedAtUtc.HasValue,
                ChatState.Active => raw.InitiatorPublicKey != null && raw.PeerPublicKey != null,
                _ => false
            };
            if (!consistent) bad++;
            await e.Chat.CloseAsync(alice, c);
        }
        check("chat race: 25 rounds of Accept vs Close always leave a consistent record", bad == 0);

        // много одновременных Close: все успешны, чат закрыт один раз
        Guid d = (await e.Chat.CreateAsync(alice, Req("bob", Dh(3)))).Value.ChatId;
        var closes = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => e.Chat.CloseAsync(i % 2 == 0 ? alice : bob, d))));
        check("chat race: 20 parallel Closes all report success", closes.All(x => x.IsOk && x.Value.State == ChatStates.Closed));

        // подключения с двух сторон одновременно
        Guid f = (await e.Chat.CreateAsync(alice, Req("bob", Dh(4)))).Value.ChatId;
        await e.Chat.AcceptAsync(bob, f, Dh(5).GetPublicKeyBytes());
        await Task.WhenAll(Task.Run(() => e.Chat.ConnectAsync(alice, f)), Task.Run(() => e.Chat.ConnectAsync(bob, f)));
        var both = (await e.Chat.GetAsync(alice, f)).Value;
        check("chat race: simultaneous Connect from both sides: both flags set", both.InitiatorConnected && both.PeerConnected);
    }

    // ------------------------------------------------------------------
    // 8. Сквозные проверки по HTTP на настоящем Kestrel
    // ------------------------------------------------------------------
    private static async Task HttpChecks(Action<string, bool> check)
    {
        var app = ServerHost.Build(Array.Empty<string>(), b =>
        {
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Configuration["Auth:PasswordIterations"] = "1000";
            b.Services.AddInMemoryPersistence();
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.First()) };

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

            var (aliceId, alice) = await Join("alice_h");
            var (bobId, bob) = await Join("bob_h");
            var (carolId, carol) = await Join("carol_h");

            // без токена всё закрыто
            foreach (var (m, url) in new[] { (HttpMethod.Get, "/contacts"), (HttpMethod.Post, "/contacts"), (HttpMethod.Get, "/chats"),
                         (HttpMethod.Post, "/chats"), (HttpMethod.Get, "/chats/" + Guid.NewGuid()), (HttpMethod.Post, "/chats/" + Guid.NewGuid() + "/close"),
                         (HttpMethod.Delete, "/contacts/" + Guid.NewGuid()) })
                check($"chat http: {m} {url.Substring(0, Math.Min(url.Length, 20))} without token -> 401", (await Send(m, url, null)).StatusCode == HttpStatusCode.Unauthorized);

            // контакты
            var add = await Send(HttpMethod.Post, "/contacts", alice, new AddContactRequest("BOB_h"));
            var addBody = await add.Content.ReadFromJsonAsync<ContactInfo>();
            check("chat http: add contact -> 201 + ContactInfo", add.StatusCode == HttpStatusCode.Created && addBody.UserId == bobId && addBody.Login == "bob_h");
            var dup = await Send(HttpMethod.Post, "/contacts", alice, new AddContactRequest("bob_h"));
            check("chat http: duplicate contact -> 409 conflict", dup.StatusCode == HttpStatusCode.Conflict && (await dup.Content.ReadFromJsonAsync<ApiError>()).Code == "conflict");
            var unknown = await Send(HttpMethod.Post, "/contacts", alice, new AddContactRequest("nobody_h"));
            check("chat http: unknown login -> 404 not_found", unknown.StatusCode == HttpStatusCode.NotFound && (await unknown.Content.ReadFromJsonAsync<ApiError>()).Code == "not_found");
            check("chat http: self as contact -> 400 invalid_input", (await Send(HttpMethod.Post, "/contacts", alice, new AddContactRequest("alice_h"))).StatusCode == HttpStatusCode.BadRequest);
            check("chat http: add contact sends a pending request", addBody.Status == ContactStates.Pending);
            var pendingList = await (await Send(HttpMethod.Get, "/contacts", alice)).Content.ReadFromJsonAsync<List<ContactInfo>>();
            check("chat http: a pending request is not in GET /contacts", pendingList.Count == 0);
            var bobRequests = await (await Send(HttpMethod.Get, "/contacts/requests", bob)).Content.ReadFromJsonAsync<List<ContactRequestInfo>>();
            check("chat http: GET /contacts/requests shows the incoming request", bobRequests.Count == 1 && bobRequests[0].UserId == aliceId && bobRequests[0].Incoming);
            check("chat http: accept a request that does not exist -> 404", (await Send(HttpMethod.Post, $"/contacts/requests/{carolId}/accept", bob)).StatusCode == HttpStatusCode.NotFound);
            var noChat = await Send(HttpMethod.Post, "/chats", alice, new CreateChatRequest("bob_h", "RC6", "CBC", "PKCS7", "modp2048", new DiffieHellman(DhGroup.Modp2048).GetPublicKeyBytes()));
            check("chat http: a chat with an unconfirmed contact is refused", !noChat.IsSuccessStatusCode);
            var accept = await Send(HttpMethod.Post, $"/contacts/requests/{aliceId}/accept", bob);
            check("chat http: accept -> 200 accepted", accept.StatusCode == HttpStatusCode.OK && (await accept.Content.ReadFromJsonAsync<ContactInfo>()).Status == ContactStates.Accepted);
            // отклонение: carol -> bob, bob отклоняет
            await Send(HttpMethod.Post, "/contacts", carol, new AddContactRequest("bob_h"));
            check("chat http: reject -> 204", (await Send(HttpMethod.Post, $"/contacts/requests/{carolId}/reject", bob)).StatusCode == HttpStatusCode.NoContent);
            check("chat http: reject again -> 404", (await Send(HttpMethod.Post, $"/contacts/requests/{carolId}/reject", bob)).StatusCode == HttpStatusCode.NotFound);
            var contacts = await (await Send(HttpMethod.Get, "/contacts", alice)).Content.ReadFromJsonAsync<List<ContactInfo>>();
            check("chat http: GET /contacts", contacts.Count == 1 && contacts[0].Login == "bob_h");

            // создание чата
            var a = new DiffieHellman(DhGroup.Modp2048);
            var b = new DiffieHellman(DhGroup.Modp2048);
            var create = await Send(HttpMethod.Post, "/chats", alice, new CreateChatRequest("bob_h", "Twofish", "RandomDelta", "Iso10126", "modp2048", a.GetPublicKeyBytes()));
            var chat = await create.Content.ReadFromJsonAsync<ChatInfo>();
            check("chat http: create -> 201, pending, A survives base64 round trip",
                create.StatusCode == HttpStatusCode.Created && chat.State == "pending" && Same(chat.InitiatorPublicKey, a.GetPublicKeyBytes())
                && chat.Algorithm == "Twofish" && chat.Mode == "RandomDelta" && chat.Padding == "Iso10126");
            string chatUrl = "/chats/" + chat.ChatId;

            // carol не в контактах у bob (её заявку он отклонил)
            var nonContact = await Send(HttpMethod.Post, "/chats", carol, new CreateChatRequest("bob_h", "RC6", "CBC", "PKCS7", "modp2048", b.GetPublicKeyBytes()));
            check("chat http: peer not in contacts -> 403 forbidden", nonContact.StatusCode == HttpStatusCode.Forbidden && (await nonContact.Content.ReadFromJsonAsync<ApiError>()).Code == "forbidden");
            var badAlg = await Send(HttpMethod.Post, "/chats", alice, new CreateChatRequest("bob_h", "AES", "CBC", "PKCS7", "modp2048", a.GetPublicKeyBytes()));
            check("chat http: unknown algorithm -> 400 invalid_input", badAlg.StatusCode == HttpStatusCode.BadRequest);
            var badKey = await Send(HttpMethod.Post, "/chats", alice, new CreateChatRequest("bob_h", "RC6", "CBC", "PKCS7", "modp2048", new byte[256]));
            check("chat http: all-zero public value -> 400 invalid_input", badKey.StatusCode == HttpStatusCode.BadRequest);

            // видимость
            var bobList = await (await Send(HttpMethod.Get, "/chats", bob)).Content.ReadFromJsonAsync<List<ChatInfo>>();
            check("chat http: invited user sees the invitation", bobList.Count == 1 && bobList[0].ChatId == chat.ChatId && Same(bobList[0].InitiatorPublicKey, a.GetPublicKeyBytes()));
            check("chat http: stranger's list is empty", (await (await Send(HttpMethod.Get, "/chats", carol)).Content.ReadFromJsonAsync<List<ChatInfo>>()).Count == 0);
            var strangerGet = await Send(HttpMethod.Get, chatUrl, carol);
            check("chat http: stranger GET /chats/{id} -> 404 not_found", strangerGet.StatusCode == HttpStatusCode.NotFound && (await strangerGet.Content.ReadFromJsonAsync<ApiError>()).Code == "not_found");
            check("chat http: stranger POST close -> 404", (await Send(HttpMethod.Post, chatUrl + "/close", carol)).StatusCode == HttpStatusCode.NotFound);
            check("chat http: initiator accept -> 403", (await Send(HttpMethod.Post, chatUrl + "/accept", alice, new AcceptChatRequest(b.GetPublicKeyBytes()))).StatusCode == HttpStatusCode.Forbidden);

            // принятие и согласование ключа
            byte[] zBob = b.ComputeSharedSecret(bobList[0].InitiatorPublicKey);
            check("chat http: accept with a bad value -> 400", (await Send(HttpMethod.Post, chatUrl + "/accept", bob, new AcceptChatRequest(new byte[256]))).StatusCode == HttpStatusCode.BadRequest);
            var acc = await Send(HttpMethod.Post, chatUrl + "/accept", bob, new AcceptChatRequest(b.GetPublicKeyBytes()));
            var accBody = await acc.Content.ReadFromJsonAsync<ChatInfo>();
            check("chat http: accept -> 200, active", acc.StatusCode == HttpStatusCode.OK && accBody.State == "active");
            check("chat http: second accept -> 409", (await Send(HttpMethod.Post, chatUrl + "/accept", bob, new AcceptChatRequest(b.GetPublicKeyBytes()))).StatusCode == HttpStatusCode.Conflict);

            var seen = await (await Send(HttpMethod.Get, chatUrl, alice)).Content.ReadFromJsonAsync<ChatInfo>();
            byte[] zAlice = a.ComputeSharedSecret(seen.PeerPublicKey);
            check("chat http: both sides compute the same key from what the server relayed",
                Same(ChatKeyDerivation.DeriveChatKey(zAlice, chat.ChatId, CipherAlgorithm.Twofish), ChatKeyDerivation.DeriveChatKey(zBob, chat.ChatId, CipherAlgorithm.Twofish)));

            // подключение и отключение
            var con = await (await Send(HttpMethod.Post, chatUrl + "/connect", alice)).Content.ReadFromJsonAsync<ChatInfo>();
            check("chat http: connect sets the flag", con.InitiatorConnected && !con.PeerConnected);
            var dis = await (await Send(HttpMethod.Post, chatUrl + "/disconnect", alice)).Content.ReadFromJsonAsync<ChatInfo>();
            check("chat http: disconnect clears the flag, the chat stays active", !dis.InitiatorConnected && dis.State == "active");
            check("chat http: stranger connect -> 404", (await Send(HttpMethod.Post, chatUrl + "/connect", carol)).StatusCode == HttpStatusCode.NotFound);

            // плохие запросы не роняют сервер
            var junk = await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/chats")
            {
                Headers = { { "Authorization", "Bearer " + alice } },
                Content = new StringContent("{not json", Encoding.UTF8, "application/json")
            });
            check("chat http: malformed JSON -> 400", junk.StatusCode == HttpStatusCode.BadRequest);
            var empty = await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/chats")
            {
                Headers = { { "Authorization", "Bearer " + alice } },
                Content = new StringContent("", Encoding.UTF8, "application/json")
            });
            check("chat http: empty body -> 4xx, not 500", (int)empty.StatusCode >= 400 && (int)empty.StatusCode < 500);
            check("chat http: a non-GUID id -> 404", (await Send(HttpMethod.Get, "/chats/not-a-guid", alice)).StatusCode == HttpStatusCode.NotFound);
            check("chat http: server is still alive", (await http.GetAsync("/health")).StatusCode == HttpStatusCode.OK);

            // закрытие
            var cl = await Send(HttpMethod.Post, chatUrl + "/close", alice);
            var clBody = await cl.Content.ReadFromJsonAsync<ChatInfo>();
            check("chat http: close -> 200, closed, keys gone", cl.StatusCode == HttpStatusCode.OK && clBody.State == "closed" && clBody.InitiatorPublicKey == null && clBody.PeerPublicKey == null);
            var bobSees = await (await Send(HttpMethod.Get, chatUrl, bob)).Content.ReadFromJsonAsync<ChatInfo>();
            check("chat http: the other party sees 'closed'", bobSees.State == "closed");
            check("chat http: connect to a closed chat -> 409", (await Send(HttpMethod.Post, chatUrl + "/connect", bob)).StatusCode == HttpStatusCode.Conflict);

            // удаление контакта
            check("chat http: DELETE contact -> 204", (await Send(HttpMethod.Delete, "/contacts/" + bobId, alice)).StatusCode == HttpStatusCode.NoContent);
            check("chat http: DELETE contact again -> 404", (await Send(HttpMethod.Delete, "/contacts/" + bobId, alice)).StatusCode == HttpStatusCode.NotFound);

            // ответы не содержат лишнего
            string raw = await (await Send(HttpMethod.Get, "/chats", alice)).Content.ReadAsStringAsync();
            check("chat http: responses carry no password/token fields", !raw.ToLower().Contains("password") && !raw.ToLower().Contains("token"));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        // некорректные настройки Chats: старт отклоняется сразу
        bool badConfig = false;
        try
        {
            var bad = ServerHost.Build(Array.Empty<string>(), b =>
            {
                b.WebHost.UseUrls("http://127.0.0.1:0");
                b.Logging.ClearProviders();
                b.Configuration["Auth:PasswordIterations"] = "1000";
                b.Configuration["Chats:InviteLifetimeDays"] = "0";
                b.Services.AddInMemoryPersistence();
            });
            try { await bad.StartAsync(); } finally { await bad.DisposeAsync(); }
        }
        catch (OptionsValidationException) { badConfig = true; }
        check("chat: startup rejects invalid Chats config (ValidateOnStart)", badConfig);
    }
}
