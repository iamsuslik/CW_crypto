// Проверки клиентской логики (MyCryptoProject.ClientLogic): результат запроса, сеанс, ApiClient.
// Запускаются из Program.cs: await ClientChecks.RunAsync(Check);
//
// Часть проверок идёт на подменённом HTTP-обработчике (точно известно, что «ответил сервер»: можно проверять
// редкие случаи: обрыв, таймаут, мусор в ответе), часть на настоящем серверном хосте в этом же процессе.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyCryptoProject.ClientLogic.Api;
using MyCryptoProject.Contracts;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Contracts.Fragments;
using MyCryptoProject.Core.KeyExchange;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.InMemory;

public static class ClientChecks
{
    // ------------------------------------------------------------------
    // Помощники
    // ------------------------------------------------------------------
    private sealed class ClientFakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    private static byte[] NewDhKey() => new DiffieHellman(DhGroup.Modp2048).GetPublicKeyBytes();

    private static AuthResponse Auth(string token = "tok-1", string login = "alice", DateTime? expires = null)
        => new(Guid.NewGuid(), login, token, expires ?? new DateTime(2030, 1, 1, 20, 0, 0, DateTimeKind.Utc));

    private sealed record Recorded(HttpMethod Method, string Path, string Body, string Auth);

    /// <summary>HTTP-обработчик, который записывает запросы и отвечает так, как скажет проверка.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public readonly List<Recorded> Requests = new();
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond =
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            lock (Requests)
                Requests.Add(new Recorded(request.Method, request.RequestUri.AbsolutePath, body, request.Headers.Authorization?.ToString()));
            return await Respond(request, ct);
        }

        public int Count { get { lock (Requests) return Requests.Count; } }
        public Recorded Last { get { lock (Requests) return Requests[^1]; } }
    }

    private static HttpResponseMessage JsonReply(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TextReply(HttpStatusCode status, string text)
        => new(status) { Content = new StringContent(text, Encoding.UTF8, "text/html") };

    private static (ApiClient Api, AppSession Session, ScriptedHandler Handler) Fake(ClientFakeTime time = null)
    {
        var handler = new ScriptedHandler();
        var session = new AppSession(time);
        var api = new ApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://test.local/") }, session);
        return (api, session, handler);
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
                check("client checks section '" + name + "' threw " + text, false);
            }
        }

        await Guard("result", () => ResultChecks(check));
        await Guard("session", () => SessionChecks(check));
        await Guard("api with scripted server", () => ScriptedApiChecks(check));
        await Guard("api with real server", () => RealServerChecks(check));
    }

    // ------------------------------------------------------------------
    // 1. Результат запроса
    // ------------------------------------------------------------------
    private static Task ResultChecks(Action<string, bool> check)
    {
        var ok = ApiResult<int>.Success(5);
        check("client result: success carries the value and no error", ok.IsOk && ok.Value == 5 && ok.Error == null);
        var fail = ApiResult<int>.Failure(new ApiFailure("conflict", "text", 409));
        check("client result: failure carries the error and no value", !fail.IsOk && fail.Error.Code == "conflict" && fail.Error.HttpStatus == 409 && fail.Value == 0);
        check("client result: non-generic success", ApiResult.Success().IsOk);
        check("client result: non-generic failure", !ApiResult.Failure(new ApiFailure("x", "y", 0)).IsOk);

        bool threw = false;
        try { ApiResult.Failure(null); } catch (ArgumentNullException) { threw = true; }
        check("client result: a failure without a description is refused", threw);

        check("client result: no connection is transient", new ApiFailure(ApiCodes.Network, "", 0).IsTransient);
        check("client result: timeout is transient", new ApiFailure(ApiCodes.Timeout, "", 0).IsTransient);
        check("client result: unavailable broker is transient", new ApiFailure("unavailable", "", 503).IsTransient);
        foreach (string code in new[] { "invalid_input", "not_found", "conflict", "limit_reached", "unauthorized", "invalid_credentials", "login_taken", "bad_response", "server_error" })
            check($"client result: '{code}' is not transient (repeating will not help)", !new ApiFailure(code, "", 400).IsTransient);
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // 2. Сеанс
    // ------------------------------------------------------------------
    private static async Task SessionChecks(Action<string, bool> check)
    {
        var time = new ClientFakeTime();
        var s = new AppSession(time);
        check("client session: not signed in at the start", !s.IsAuthenticated && s.Token == null && s.UserId == Guid.Empty && s.Login == null);

        var auth = Auth("secret-token", "alice");
        s.Start(auth);
        check("client session: Start stores token, user and login", s.IsAuthenticated && s.Token == "secret-token" && s.UserId == auth.UserId && s.Login == "alice");
        check("client session: expiry time is remembered", s.ExpiresAtUtc == auth.ExpiresAtUtc);

        time.Advance(TimeSpan.FromHours(7));
        check("client session: token is still given before expiry", s.Token == "secret-token");
        time.Advance(TimeSpan.FromHours(1));
        check("client session: after expiry the token is no longer given", s.Token == null && !s.IsAuthenticated);

        bool nullRefused = false, emptyRefused = false;
        try { s.Start(null); } catch (ArgumentNullException) { nullRefused = true; }
        try { s.Start(Auth(token: "")); } catch (ArgumentException) { emptyRefused = true; }
        check("client session: a missing response or an empty token is refused", nullRefused && emptyRefused);

        // завершение
        var s2 = new AppSession();
        var reasons = new List<SessionEndReason>();
        s2.Ended += (_, e) => reasons.Add(e.Reason);
        check("client session: ending a session that never started does nothing", !s2.End(SessionEndReason.LoggedOut) && reasons.Count == 0);
        s2.Start(Auth());
        check("client session: End reports that a session really ended", s2.End(SessionEndReason.Expired));
        check("client session: the event carries the reason", reasons.Count == 1 && reasons[0] == SessionEndReason.Expired);
        check("client session: after End nothing is kept", !s2.IsAuthenticated && s2.Token == null && s2.Login == null && s2.UserId == Guid.Empty);
        check("client session: a second End does not repeat the event", !s2.End(SessionEndReason.LoggedOut) && reasons.Count == 1);
        s2.Start(Auth("tok-2"));
        s2.End(SessionEndReason.LoggedOut);
        check("client session: a new session can end with its own event", reasons.Count == 2 && reasons[1] == SessionEndReason.LoggedOut);

        // повторный вход без выхода заменяет сеанс без события
        var s3 = new AppSession();
        int events = 0;
        s3.Ended += (_, _) => events++;
        s3.Start(Auth("first"));
        s3.Start(Auth("second"));
        check("client session: a second sign-in silently replaces the first", s3.Token == "second" && events == 0);

        // обработчик может обратиться к сеансу: блокировка при вызове события не держится
        var s4 = new AppSession();
        string seenToken = "unset";
        s4.Ended += (sender, _) => seenToken = ((AppSession)sender).Token;
        s4.Start(Auth());
        s4.End(SessionEndReason.Expired);
        check("client session: the handler can read the session (no deadlock, token already cleared)", seenToken == null);

        // одновременное завершение из разных потоков: событие ровно одно
        var s5 = new AppSession();
        int concurrentEvents = 0;
        s5.Ended += (_, _) => Interlocked.Increment(ref concurrentEvents);
        s5.Start(Auth());
        int winners = 0;
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            if (s5.End(SessionEndReason.Expired)) Interlocked.Increment(ref winners);
        })));
        check("client session: 16 threads ending at once give exactly one event", concurrentEvents == 1 && winners == 1);

        // читатели во время записи не видят «полусеанса»
        var s6 = new AppSession();
        bool torn = false;
        var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                s6.Start(Auth("t", "L"));
                s6.End(SessionEndReason.LoggedOut);
            }
        });
        var reader = Task.Run(() =>
        {
            for (int i = 0; i < 100000; i++)
            {
                string token = s6.Token;
                string login = s6.Login;
                // токен без логина или логин без токена бывает только между двумя чтениями; в одном чтении не должно быть мусора
                if (token != null && token != "t") torn = true;
                if (login != null && login != "L") torn = true;
            }
        });
        await reader;
        stop.Cancel();
        await writer;
        check("client session: concurrent reads never see garbage values", !torn);
    }

    // ------------------------------------------------------------------
    // 3. ApiClient на подменённом сервере
    // ------------------------------------------------------------------
    private static async Task ScriptedApiChecks(Action<string, bool> check)
    {
        // --- что уходит на сервер
        {
            var (api, session, h) = Fake();
            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.Created, "{\"userId\":\"" + Guid.NewGuid() + "\",\"login\":\"alice\"}"));
            var r = await api.RegisterAsync("alice", "password123");
            check("client api: register succeeds on 201 and returns the user", r.IsOk && r.Value.Login == "alice");
            check("client api: register is POST /auth/register", h.Last.Method == HttpMethod.Post && h.Last.Path == "/auth/register");
            using var doc = JsonDocument.Parse(h.Last.Body);
            check("client api: register body has camelCase 'login' and 'password'",
                doc.RootElement.GetProperty("login").GetString() == "alice" && doc.RootElement.GetProperty("password").GetString() == "password123");
            check("client api: register carries no Authorization header", h.Last.Auth == null);
            check("client api: register does not start a session", !session.IsAuthenticated);
        }
        {
            var (api, session, h) = Fake();
            var response = Auth("jwt-abc", "alice");
            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.OK, JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            var r = await api.LoginAsync("alice", "password123");
            check("client api: login succeeds and starts the session", r.IsOk && session.IsAuthenticated && session.Token == "jwt-abc" && session.Login == "alice");
            check("client api: login is POST /auth/login without Authorization", h.Last.Path == "/auth/login" && h.Last.Auth == null);
        }
        {
            var (api, session, h) = Fake();
            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.Unauthorized, "{\"code\":\"invalid_credentials\",\"message\":\"Неверный логин или пароль.\"}"));
            var r = await api.LoginAsync("alice", "wrong");
            check("client api: wrong password -> invalid_credentials with the server's text", !r.IsOk && r.Error.Code == "invalid_credentials" && r.Error.Message.Contains("Неверный") && r.Error.HttpStatus == 401);
            check("client api: failed login starts no session", !session.IsAuthenticated);
        }

        // --- запрос без токена не уходит в сеть
        {
            var (api, session, h) = Fake();
            var r = await api.GetChatsAsync();
            check("client api: a protected call without signing in -> 'unauthorized'", !r.IsOk && r.Error.Code == ApiCodes.Unauthorized && r.Error.HttpStatus == 0);
            check("client api: and no request was sent at all", h.Count == 0);
        }

        // --- токен в заголовке
        {
            var (api, session, h) = Fake();
            session.Start(Auth("my-token"));
            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.OK, "[]"));
            await api.GetContactsAsync();
            check("client api: a protected call carries 'Bearer <token>'", h.Last.Auth == "Bearer my-token");
            session.Start(Auth("other-token"));
            await api.GetContactsAsync();
            check("client api: after a new sign-in the NEW token is used", h.Last.Auth == "Bearer other-token");
        }

        // --- адреса и методы всех вызовов
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            Guid id = Guid.NewGuid(), user = Guid.NewGuid();
            h.Respond = (req, _) =>
            {
                string path = req.RequestUri.AbsolutePath;
                if (req.Method == HttpMethod.Delete) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                if (path == "/contacts" && req.Method == HttpMethod.Get || path == "/chats" && req.Method == HttpMethod.Get)
                    return Task.FromResult(JsonReply(HttpStatusCode.OK, "[]"));
                return Task.FromResult(JsonReply(HttpStatusCode.OK, "{}"));
            };

            var table = new (string Name, Func<Task<ApiResult>> Call, HttpMethod Method, string Path)[]
            {
                ("me", async () => await api.GetMeAsync(), HttpMethod.Get, "/auth/me"),
                ("contacts list", async () => await api.GetContactsAsync(), HttpMethod.Get, "/contacts"),
                ("contacts add", async () => await api.AddContactAsync("bob"), HttpMethod.Post, "/contacts"),
                ("contacts remove", async () => await api.RemoveContactAsync(user), HttpMethod.Delete, "/contacts/" + user),
                ("chats list", async () => await api.GetChatsAsync(), HttpMethod.Get, "/chats"),
                ("chat get", async () => await api.GetChatAsync(id), HttpMethod.Get, "/chats/" + id),
                ("chat create", async () => await api.CreateChatAsync(new CreateChatRequest("bob", "RC6", "CBC", "PKCS7", "modp2048", new byte[] { 1 })), HttpMethod.Post, "/chats"),
                ("chat accept", async () => await api.AcceptChatAsync(id, new byte[] { 1, 2 }), HttpMethod.Post, "/chats/" + id + "/accept"),
                ("chat reject", async () => await api.RejectChatAsync(id), HttpMethod.Post, "/chats/" + id + "/reject"),
                ("chat close", async () => await api.CloseChatAsync(id), HttpMethod.Post, "/chats/" + id + "/close"),
                ("chat connect", async () => await api.ConnectChatAsync(id), HttpMethod.Post, "/chats/" + id + "/connect"),
                ("chat disconnect", async () => await api.DisconnectChatAsync(id), HttpMethod.Post, "/chats/" + id + "/disconnect"),
                ("fragment", async () => await api.SendFragmentAsync(id, new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, null, null, new byte[] { 1 })), HttpMethod.Post, "/chats/" + id + "/fragments"),
            };
            foreach (var (name, call, method, path) in table)
            {
                var r = await call();
                check($"client api: {name} -> {method} {path}", r.IsOk && h.Last.Method == method && h.Last.Path == path && h.Last.Auth == "Bearer tok-1");
            }
        }

        // --- форма тела
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            byte[] key = { 1, 2, 3, 250 };
            await api.AcceptChatAsync(Guid.NewGuid(), key);
            using (var doc = JsonDocument.Parse(h.Last.Body))
                check("client api: accept sends the public key as base64 in 'publicKey'",
                    doc.RootElement.GetProperty("publicKey").GetString() == Convert.ToBase64String(key));

            Guid msg = Guid.NewGuid();
            await api.SendFragmentAsync(Guid.NewGuid(), new SendFragmentRequest(msg, 2, 5, 1, new byte[] { 9, 9 }, new byte[] { 7 }, new byte[] { 4, 5, 6 }));
            using (var doc = JsonDocument.Parse(h.Last.Body))
            {
                var root = doc.RootElement;
                check("client api: fragment body has the agreed camelCase fields",
                    root.GetProperty("messageId").GetGuid() == msg && root.GetProperty("index").GetInt32() == 2 && root.GetProperty("total").GetInt32() == 5
                    && root.GetProperty("version").GetInt32() == 1 && root.GetProperty("payload").GetString() == Convert.ToBase64String(new byte[] { 4, 5, 6 })
                    && root.GetProperty("iv").GetString() == Convert.ToBase64String(new byte[] { 9, 9 }) && root.GetProperty("delta").GetString() == Convert.ToBase64String(new byte[] { 7 }));
            }
        }

        // --- разбор ошибок сервера
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            foreach (var (status, code) in new[]
            {
                (HttpStatusCode.BadRequest, "invalid_input"), (HttpStatusCode.Forbidden, "forbidden"), (HttpStatusCode.NotFound, "not_found"),
                (HttpStatusCode.Conflict, "conflict"), (HttpStatusCode.Conflict, "limit_reached"), (HttpStatusCode.ServiceUnavailable, "unavailable"),
                (HttpStatusCode.TooManyRequests, "too_many_attempts"), (HttpStatusCode.InternalServerError, "server_error")
            })
            {
                h.Respond = (_, _) => Task.FromResult(JsonReply(status, "{\"code\":\"" + code + "\",\"message\":\"msg-" + code + "\"}"));
                var r = await api.GetChatsAsync();
                check($"client api: server error '{code}' ({(int)status}) is passed through with its text and status",
                    !r.IsOk && r.Error.Code == code && r.Error.Message == "msg-" + code && r.Error.HttpStatus == (int)status);
            }
            check("client api: none of these ended the session", session.IsAuthenticated);

            h.Respond = (_, _) => Task.FromResult(TextReply(HttpStatusCode.BadGateway, "<html>Bad gateway</html>"));
            var html = await api.GetChatsAsync();
            check("client api: an HTML error page -> code 'http_502' and a generic text", !html.IsOk && html.Error.Code == "http_502" && html.Error.Message.Contains("502"));

            h.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var empty = await api.GetChatsAsync();
            check("client api: an empty error body -> code 'http_500'", !empty.IsOk && empty.Error.Code == "http_500");

            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.Conflict, "{\"code\":\"\",\"message\":\"\"}"));
            var blank = await api.GetChatsAsync();
            check("client api: an error with a blank code falls back to 'http_409'", !blank.IsOk && blank.Error.Code == "http_409" && blank.Error.Message.Contains("409"));
        }

        // --- 401: когда сеанс заканчивается, а когда нет
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            var ended = new List<SessionEndReason>();
            session.Ended += (_, e) => ended.Add(e.Reason);
            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\",\"message\":\"Требуется вход в систему.\"}"));
            var r = await api.GetChatsAsync();
            check("client api: 'unauthorized' on a protected call is reported", !r.IsOk && r.Error.Code == "unauthorized" && r.Error.HttpStatus == 401);
            check("client api: and it ends the session with the reason 'Expired'", !session.IsAuthenticated && ended.Count == 1 && ended[0] == SessionEndReason.Expired);
            await api.GetChatsAsync();
            check("client api: further calls do not reach the server and do not repeat the event", h.Count == 1 && ended.Count == 1);
        }
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.Unauthorized, "{\"code\":\"invalid_credentials\",\"message\":\"x\"}"));
            await api.LoginAsync("a", "b");
            check("client api: 401 'invalid_credentials' on login (wrong password) does NOT end an existing session", session.IsAuthenticated);

            h.Respond = (_, _) => Task.FromResult(TextReply(HttpStatusCode.Unauthorized, "proxy says no"));
            var r = await api.GetChatsAsync();
            check("client api: a bare 401 without the server's code is not treated as session expiry", !r.IsOk && r.Error.Code == "http_401" && session.IsAuthenticated);
        }

        // --- сбои связи
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            h.Respond = (_, _) => throw new HttpRequestException("connection refused");
            var net = await api.GetChatsAsync();
            check("client api: connection failure -> 'network', no exception, status 0, transient",
                !net.IsOk && net.Error.Code == ApiCodes.Network && net.Error.HttpStatus == 0 && net.Error.IsTransient);

            h.Respond = (_, _) => throw new IOException("connection reset");
            var io = await api.GetChatsAsync();
            check("client api: a dropped connection (IOException) -> 'network'", !io.IsOk && io.Error.Code == ApiCodes.Network);

            h.Respond = (_, _) => throw new TaskCanceledException("HttpClient.Timeout elapsed");
            var to = await api.GetChatsAsync();
            check("client api: HttpClient timeout (not the caller's cancellation) -> 'timeout', transient", !to.IsOk && to.Error.Code == ApiCodes.Timeout && to.Error.IsTransient);

            check("client api: network failures do not end the session", session.IsAuthenticated);
        }
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            using var cts = new CancellationTokenSource();
            var started = new TaskCompletionSource();
            h.Respond = async (_, ct) => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return null; };
            var call = api.GetChatsAsync(cts.Token);
            await started.Task;
            cts.Cancel();
            bool cancelled = false;
            try { await call; } catch (OperationCanceledException) { cancelled = true; }
            check("client api: the caller's cancellation is thrown as OperationCanceledException (not turned into 'timeout')", cancelled);
            check("client api: cancellation does not end the session", session.IsAuthenticated);

            using var already = new CancellationTokenSource();
            already.Cancel();
            bool precancelled = false;
            try { await api.GetChatsAsync(already.Token); } catch (OperationCanceledException) { precancelled = true; }
            check("client api: an already cancelled token cancels immediately", precancelled);
        }

        // --- мусор в успешном ответе
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.OK, "{ not json"));
            var bad = await api.GetChatAsync(Guid.NewGuid());
            check("client api: a broken JSON in a success reply -> 'bad_response' (no crash)", !bad.IsOk && bad.Error.Code == ApiCodes.BadResponse && bad.Error.HttpStatus == 200);

            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.OK, "null"));
            var nul = await api.GetChatAsync(Guid.NewGuid());
            check("client api: a 'null' body where data is expected -> 'bad_response'", !nul.IsOk && nul.Error.Code == ApiCodes.BadResponse);

            h.Respond = (_, _) => Task.FromResult(JsonReply(HttpStatusCode.OK, "{\"chatId\":\"not-a-guid\"}"));
            var wrong = await api.GetChatAsync(Guid.NewGuid());
            check("client api: a field of the wrong type -> 'bad_response'", !wrong.IsOk && wrong.Error.Code == ApiCodes.BadResponse);

            h.Respond = (_, _) => Task.FromResult(TextReply(HttpStatusCode.OK, "<html>captive portal</html>"));
            var html = await api.GetChatAsync(Guid.NewGuid());
            check("client api: an HTML page instead of JSON in a success reply -> 'bad_response'", !html.IsOk && html.Error.Code == ApiCodes.BadResponse);

            h.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            var removed = await api.RemoveContactAsync(Guid.NewGuid());
            check("client api: 204 without a body is a success for calls with no data", removed.IsOk);
        }

        // --- выход
        {
            var (api, session, h) = Fake();
            session.Start(Auth("to-logout"));
            var ended = new List<SessionEndReason>();
            session.Ended += (_, e) => ended.Add(e.Reason);
            h.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            var r = await api.LogoutAsync();
            check("client api: logout -> POST /auth/logout with the token", r.IsOk && h.Last.Path == "/auth/logout" && h.Last.Auth == "Bearer to-logout");
            check("client api: logout ends the session with the reason 'LoggedOut'", !session.IsAuthenticated && ended.Count == 1 && ended[0] == SessionEndReason.LoggedOut);
        }
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            h.Respond = (_, _) => throw new HttpRequestException("down");
            var r = await api.LogoutAsync();
            check("client api: logout without a connection still signs the user out locally", !session.IsAuthenticated);
            check("client api: and tells that the server could not be reached", !r.IsOk && r.Error.Code == ApiCodes.Network);
        }
        {
            var (api, session, h) = Fake();
            var r = await api.LogoutAsync();
            check("client api: logout when nobody is signed in does not crash", !r.IsOk && r.Error.Code == ApiCodes.Unauthorized && h.Count == 0);
        }
        {
            var (api, session, h) = Fake();
            session.Start(Auth());
            using var cts = new CancellationTokenSource();
            h.Respond = async (_, ct) => { cts.Cancel(); ct.ThrowIfCancellationRequested(); await Task.Delay(10, ct); return null; };
            bool cancelled = false;
            try { await api.LogoutAsync(cts.Token); } catch (OperationCanceledException) { cancelled = true; }
            check("client api: even a cancelled logout signs the user out locally", cancelled && !session.IsAuthenticated);
        }

        // --- конструктор
        {
            bool a = false, b = false;
            try { new ApiClient(null, new AppSession()); } catch (ArgumentNullException) { a = true; }
            try { new ApiClient(new HttpClient(), null); } catch (ArgumentNullException) { b = true; }
            check("client api: the constructor refuses missing dependencies", a && b);
        }
    }

    // ------------------------------------------------------------------
    // 4. ApiClient на настоящем сервере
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
        try
        {
            var baseUri = new Uri(app.Urls.First());
            ApiClient NewClient(out AppSession session)
            {
                session = new AppSession();
                return new ApiClient(new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(20) }, session);
            }

            var alice = NewClient(out var aliceSession);
            var bob = NewClient(out var bobSession);
            var carol = NewClient(out var carolSession);

            // --- регистрация и вход
            var reg = await alice.RegisterAsync("alice_c", "password123");
            check("real server: registration succeeds", reg.IsOk && reg.Value.Login == "alice_c" && reg.Value.UserId != Guid.Empty);
            var dup = await alice.RegisterAsync("alice_c", "password123");
            check("real server: the same login again -> 'login_taken' (409)", !dup.IsOk && dup.Error.Code == "login_taken" && dup.Error.HttpStatus == 409);
            var dupCase = await alice.RegisterAsync("ALICE_C", "password123");
            check("real server: the login is unique regardless of letter case", !dupCase.IsOk && dupCase.Error.Code == "login_taken");
            var shortLogin = await alice.RegisterAsync("ab", "password123");
            check("real server: a too short login -> 'invalid_input' (400)", !shortLogin.IsOk && shortLogin.Error.Code == "invalid_input" && shortLogin.Error.HttpStatus == 400);
            var shortPw = await alice.RegisterAsync("someone_c", "123");
            check("real server: a too short password -> 'invalid_input'", !shortPw.IsOk && shortPw.Error.Code == "invalid_input");

            var wrong = await alice.LoginAsync("alice_c", "not-the-password");
            check("real server: a wrong password -> 'invalid_credentials' (401), no session", !wrong.IsOk && wrong.Error.Code == "invalid_credentials" && wrong.Error.HttpStatus == 401 && !aliceSession.IsAuthenticated);
            var unknown = await alice.LoginAsync("nobody_c", "password123");
            check("real server: an unknown user gets the same answer as a wrong password", !unknown.IsOk && unknown.Error.Code == "invalid_credentials" && unknown.Error.Message == wrong.Error.Message);

            var login = await alice.LoginAsync("alice_c", "password123");
            check("real server: login succeeds and the session knows the user", login.IsOk && aliceSession.IsAuthenticated && aliceSession.UserId == reg.Value.UserId && aliceSession.Login == "alice_c");
            check("real server: the token expires in the future", aliceSession.ExpiresAtUtc > DateTime.UtcNow);

            var me = await alice.GetMeAsync();
            check("real server: /auth/me returns the signed-in user", me.IsOk && me.Value.UserId == reg.Value.UserId);

            await bob.RegisterAsync("bob_c", "password123");
            await bob.LoginAsync("bob_c", "password123");
            await carol.RegisterAsync("carol_c", "password123");
            await carol.LoginAsync("carol_c", "password123");
            Guid bobId = bobSession.UserId;

            // --- контакты
            var noContacts = await alice.GetContactsAsync();
            check("real server: a new user has no contacts", noContacts.IsOk && noContacts.Value.Count == 0);
            var addUnknown = await alice.AddContactAsync("ghost_c");
            check("real server: adding an unknown login -> 'not_found'", !addUnknown.IsOk && addUnknown.Error.Code == "not_found");
            var addSelf = await alice.AddContactAsync("alice_c");
            check("real server: adding yourself is refused", !addSelf.IsOk);
            var add = await alice.AddContactAsync("bob_c");
            check("real server: adding a contact sends a request", add.IsOk && add.Value.UserId == bobId && add.Value.Login == "bob_c" && add.Value.Status == "pending");
            var bobReq = await bob.GetContactRequestsAsync();
            check("real server: bob sees the incoming request", bobReq.IsOk && bobReq.Value.Count == 1 && bobReq.Value[0].Incoming && bobReq.Value[0].Login == "alice_c");
            var acceptedReq = await bob.AcceptContactRequestAsync(bobReq.Value[0].UserId);
            check("real server: bob accepts it", acceptedReq.IsOk && acceptedReq.Value.Status == "accepted");
            var contacts = await alice.GetContactsAsync();
            check("real server: the contact is listed", contacts.IsOk && contacts.Value.Count == 1 && contacts.Value[0].UserId == bobId);
            var removed = await alice.RemoveContactAsync(bobId);
            check("real server: removing the contact succeeds", removed.IsOk);
            check("real server: and the list is empty again", (await alice.GetContactsAsync()).Value.Count == 0);
            await alice.AddContactAsync("bob_c");
            await bob.AddContactAsync("alice_c"); // встречная заявка = принятие

            // --- чат
            byte[] keyA = NewDhKey(), keyB = NewDhKey();
            var created = await alice.CreateChatAsync(new CreateChatRequest("bob_c", "Twofish", "CBC", "PKCS7", "modp2048", keyA));
            check("real server: creating a chat succeeds and it is pending", created.IsOk && created.Value.State == ChatStates.Pending && created.Value.PeerLogin == "bob_c");
            Guid chatId = created.Value.ChatId;
            check("real server: the initiator's public key is stored", created.IsOk && created.Value.InitiatorPublicKey.AsSpan().SequenceEqual(keyA));

            var badChat = await alice.CreateChatAsync(new CreateChatRequest("bob_c", "Blowfish", "CBC", "PKCS7", "modp2048", keyA));
            check("real server: an unknown algorithm -> 'invalid_input'", !badChat.IsOk && badChat.Error.Code == "invalid_input");

            var bobList = await bob.GetChatsAsync();
            check("real server: the invited user sees the pending chat in his list", bobList.IsOk && bobList.Value.Any(c => c.ChatId == chatId && c.State == ChatStates.Pending));
            var carolSees = await carol.GetChatAsync(chatId);
            check("real server: a stranger gets 'not_found' for someone else's chat", !carolSees.IsOk && carolSees.Error.Code == "not_found" && carolSees.Error.HttpStatus == 404);

            var early = await alice.SendFragmentAsync(chatId, new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, new byte[10]));
            check("real server: sending into a pending chat -> 'conflict'", !early.IsOk && early.Error.Code == "conflict");

            var byAlice = await alice.AcceptChatAsync(chatId, keyA);
            check("real server: the initiator cannot accept his own invitation", !byAlice.IsOk);
            var accepted = await bob.AcceptChatAsync(chatId, keyB);
            check("real server: the invited user accepts and the chat becomes active", accepted.IsOk && accepted.Value.State == ChatStates.Active);
            check("real server: both public keys are available to the initiator", (await alice.GetChatAsync(chatId)).Value.PeerPublicKey.AsSpan().SequenceEqual(keyB));

            // общий ключ получается одинаковым у обеих сторон по значениям, полученным через сервер
            var viewA = (await alice.GetChatAsync(chatId)).Value;
            var viewB = (await bob.GetChatAsync(chatId)).Value;
            check("real server: both sides see the same pair of public keys", viewA.InitiatorPublicKey.AsSpan().SequenceEqual(viewB.InitiatorPublicKey) && viewA.PeerPublicKey.AsSpan().SequenceEqual(viewB.PeerPublicKey));

            var conA = await alice.ConnectChatAsync(chatId);
            check("real server: connecting to the chat sets the flag", conA.IsOk && conA.Value.InitiatorConnected);
            var conB = await bob.ConnectChatAsync(chatId);
            check("real server: the second participant connects too", conB.IsOk && conB.Value.PeerConnected && conB.Value.InitiatorConnected);

            // --- фрагменты
            var msg = Guid.NewGuid();
            var sent = await alice.SendFragmentAsync(chatId, new SendFragmentRequest(msg, 0, 2, 1, new byte[16], null, new byte[] { 1, 2, 3 }));
            check("real server: a fragment is accepted (202) and echoes its identity", sent.IsOk && sent.Value.MessageId == msg && sent.Value.Index == 0 && sent.Value.ChatId == chatId);
            var empty = await alice.SendFragmentAsync(chatId, new SendFragmentRequest(msg, 1, 2, 1, new byte[16], null, Array.Empty<byte>()));
            check("real server: an empty fragment -> 'invalid_input'", !empty.IsOk && empty.Error.Code == "invalid_input");
            var badIv = await alice.SendFragmentAsync(chatId, new SendFragmentRequest(msg, 1, 2, 1, new byte[3], null, new byte[] { 1 }));
            check("real server: an IV that does not fit the chat's mode -> 'invalid_input'", !badIv.IsOk && badIv.Error.Code == "invalid_input");
            var stranger = await carol.SendFragmentAsync(chatId, new SendFragmentRequest(msg, 1, 2, 1, new byte[16], null, new byte[] { 1 }));
            check("real server: a stranger cannot send into the chat -> 'not_found'", !stranger.IsOk && stranger.Error.Code == "not_found");
            var big = await alice.SendFragmentAsync(chatId, new SendFragmentRequest(msg, 1, 2, 1, new byte[16], null, new byte[600_000]));
            check("real server: a huge body is refused without crashing the client (413 or a dropped connection)",
                !big.IsOk && (big.Error.HttpStatus == 413 || big.Error.Code == ApiCodes.Network || big.Error.Code == "http_413"));
            var fullSize = await alice.SendFragmentAsync(chatId, new SendFragmentRequest(msg, 1, 2, 1, new byte[16], null, new byte[262144]));
            check("real server: a full-size 256 KiB fragment is accepted", fullSize.IsOk);

            // --- закрытие
            var closed = await alice.CloseChatAsync(chatId);
            check("real server: closing the chat succeeds", closed.IsOk && closed.Value.State == ChatStates.Closed);
            var after = await bob.SendFragmentAsync(chatId, new SendFragmentRequest(Guid.NewGuid(), 0, 1, 1, new byte[16], null, new byte[] { 1 }));
            check("real server: sending into a closed chat -> 'conflict'", !after.IsOk && after.Error.Code == "conflict");

            // --- второе приглашение можно отклонить
            var second = await alice.CreateChatAsync(new CreateChatRequest("bob_c", "RC6", "ECB", "Zeros", "modp2048", NewDhKey()));
            var rejected = await bob.RejectChatAsync(second.Value.ChatId);
            check("real server: the invited user can reject an invitation", second.IsOk && rejected.IsOk && rejected.Value.State == ChatStates.Closed);

            // --- токен отозван на сервере: клиент замечает и завершает сеанс
            var dave = NewClient(out var daveSession);
            await dave.RegisterAsync("dave_c", "password123");
            await dave.LoginAsync("dave_c", "password123");
            var ended = new List<SessionEndReason>();
            daveSession.Ended += (_, e) => ended.Add(e.Reason);
            using (var raw = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = baseUri })
            {
                var rq = new HttpRequestMessage(HttpMethod.Post, "/auth/logout");
                rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + daveSession.Token);
                (await raw.SendAsync(rq)).Dispose();   // сеанс закрыт «с другого устройства»
            }
            check("real server: the token is still held locally before the next call", daveSession.IsAuthenticated);
            var revoked = await dave.GetMeAsync();
            check("real server: a revoked token -> 'unauthorized' (401)", !revoked.IsOk && revoked.Error.Code == "unauthorized" && revoked.Error.HttpStatus == 401);
            check("real server: and the client ends the session itself, once, as 'Expired'", !daveSession.IsAuthenticated && ended.Count == 1 && ended[0] == SessionEndReason.Expired);

            // --- обычный выход
            var out1 = await alice.LogoutAsync();
            check("real server: logout succeeds and the session is closed", out1.IsOk && !aliceSession.IsAuthenticated);
            var afterLogout = await alice.GetChatsAsync();
            check("real server: after logout protected calls are refused locally", !afterLogout.IsOk && afterLogout.Error.Code == "unauthorized");

            // --- повторный вход после выхода
            var relogin = await alice.LoginAsync("alice_c", "password123");
            check("real server: the user can sign in again after signing out", relogin.IsOk && aliceSession.IsAuthenticated);
            check("real server: the chat list after re-login still shows the closed chat", (await alice.GetChatsAsync()).Value.Any(c => c.ChatId == chatId));

            // --- защита от подбора пароля
            var eve = NewClient(out _);
            await eve.RegisterAsync("eve_c", "password123");
            var codes = new List<string>();
            for (int i = 0; i < 9; i++) codes.Add((await eve.LoginAsync("eve_c", "wrong-" + i)).Error.Code);
            check("real server: repeated wrong passwords end with 'too_many_attempts' (429)", codes.Contains("too_many_attempts"));
            var lockedOut = await eve.LoginAsync("eve_c", "password123");
            check("real server: even the right password is refused while locked out", !lockedOut.IsOk && lockedOut.Error.Code == "too_many_attempts" && lockedOut.Error.HttpStatus == 429);

            // --- отмена
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            bool oce = false;
            try { await alice.GetChatsAsync(cancelled.Token); } catch (OperationCanceledException) { oce = true; }
            check("real server: a cancelled call throws OperationCanceledException", oce);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }

        // --- сервера нет
        {
            var session = new AppSession();
            var api = new ApiClient(new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri("http://127.0.0.1:1/"), Timeout = TimeSpan.FromSeconds(5) }, session);
            var r = await api.LoginAsync("a", "b");
            check("no server: a refused connection -> 'network' instead of an exception", !r.IsOk && r.Error.Code == ApiCodes.Network && r.Error.IsTransient);
            check("no server: no session is started", !session.IsAuthenticated);
            session.Start(Auth());
            var after = await api.GetChatsAsync();
            check("no server: a protected call -> 'network' and the session is kept (the server may come back)", !after.IsOk && after.Error.Code == ApiCodes.Network && session.IsAuthenticated);
        }
    }
}
