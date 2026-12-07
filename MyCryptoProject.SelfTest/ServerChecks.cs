using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyCryptoProject.Contracts;
using MyCryptoProject.Contracts.Auth;
using MyCryptoProject.Server;
using MyCryptoProject.Server.Data.InMemory;
using MyCryptoProject.Server.Security;
using MyCryptoProject.Server.Services;

public static class ServerChecks
{
    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    private static AuthOptions FastOptions() => new() { PasswordIterations = 1000 };

    private sealed class Env
    {
        public FakeTime Time = new();
        public InMemoryUserStore Users = new();
        public InMemorySessionStore Sessions = new();
        public PasswordHasher Hasher;
        public LoginThrottle Throttle;
        public AuthService Auth;
        public AuthOptions Settings;

        public Env(AuthOptions options = null)
        {
            Settings = options ?? FastOptions();
            var o = Opt.Create(Settings);
            Hasher = new PasswordHasher(o);
            Throttle = new LoginThrottle(o, Time);
            Auth = new AuthService(Users, Sessions, Hasher, Throttle, Time, o);
        }
    }

    private static class Opt
    {
        public static IOptions<AuthOptions> Create(AuthOptions o) => Microsoft.Extensions.Options.Options.Create(o);
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        async Task Guard(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) { check($"server checks section '{name}' threw {ex.GetType().Name}: {ex.Message}", false); }
        }

        await Guard("passwords", () => { PasswordChecks(check); return Task.CompletedTask; });
        await Guard("service", () => ServiceChecks(check));
        await Guard("throttle", () => ThrottleChecks(check));
        await Guard("timing", () => TimingChecks(check));
        await Guard("concurrency", () => ConcurrencyChecks(check));
        await Guard("http", () => HttpChecks(check));
    }


    private static async Task TimingChecks(Action<string, bool> check)
    {
        var e = new Env(new AuthOptions { PasswordIterations = 150_000, MaxFailedLogins = 1000 });
        await e.Auth.RegisterAsync("timing_user", "correct-password");

        await e.Auth.LoginAsync("timing_user", "warmup");
        await e.Auth.LoginAsync("nobody_at_all", "warmup");

        double Median(Func<Task> act)
        {
            var times = new List<double>();
            for (int i = 0; i < 7; i++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                act().GetAwaiter().GetResult();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            return times[times.Count / 2];
        }

        double wrongPassword = Median(() => e.Auth.LoginAsync("timing_user", "wrong"));
        double unknownUser = Median(() => e.Auth.LoginAsync("nobody_at_all", "wrong"));
        check($"srv unknown user costs about the same as wrong password ({unknownUser:F0} ms vs {wrongPassword:F0} ms)",
            wrongPassword > 5 && unknownUser > wrongPassword * 0.5);
    }

    // Пароли и токены
    private static void PasswordChecks(Action<string, bool> check)
    {
        byte[] k1 = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes("password"), Encoding.UTF8.GetBytes("salt"), 1, HashAlgorithmName.SHA256, 32);
        check("srv pbkdf2 vector c=1", Convert.ToHexString(k1).ToLower() == "120fb6cffcf8b32c43e7225256c4f837a86548c92ccc35480805987cb70be17b");
        byte[] k2 = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes("password"), Encoding.UTF8.GetBytes("salt"), 4096, HashAlgorithmName.SHA256, 32);
        check("srv pbkdf2 vector c=4096", Convert.ToHexString(k2).ToLower() == "c5e478d59288c841aa530db6845c4c8d962893a001ce4e11a4963873aa98134a");

        var h = new PasswordHasher(Opt.Create(FastOptions()));
        string a = h.Hash("Пароль123!"), b = h.Hash("Пароль123!");
        check("srv hash verifies", h.Verify("Пароль123!", a));
        check("srv wrong password rejected", !h.Verify("Пароль123", a) && !h.Verify("", a) && !h.Verify(null, a));
        check("srv same password -> different hashes (salt)", a != b);
        string[] parts = a.Split('$');
        check("srv hash format", parts.Length == 4 && parts[0] == "pbkdf2-sha256" && parts[1] == "1000"
                                 && Convert.FromBase64String(parts[2]).Length == 16 && Convert.FromBase64String(parts[3]).Length == 32);
        check("srv hash does not contain password", !a.Contains("Пароль123"));
        check("srv garbage stored hash rejected",
            !h.Verify("x", "garbage") && !h.Verify("x", "a$b$c$d") && !h.Verify("x", "pbkdf2-sha256$abc$AA==$AA==")
            && !h.Verify("x", "pbkdf2-sha256$1000$!!!$!!!") && !h.Verify("x", "pbkdf2-sha256$0$AA==$AA==") && !h.Verify("x", null));
        check("srv dummy hash is valid hash but not for real passwords", h.DummyHash.StartsWith("pbkdf2-sha256$1000$") && !h.Verify("password", h.DummyHash));
        var h2 = new PasswordHasher(Opt.Create(new AuthOptions { PasswordIterations = 2000 }));
        check("srv old hash (1000 it.) still verifies under new settings (2000 it.)", h2.Verify("Пароль123!", a) && h2.Hash("x").Contains("$2000$"));

        var (t1, th1) = TokenService.Create();
        var (t2, _) = TokenService.Create();
        check("srv token 43 chars url-safe", t1.Length == 43 && !t1.Contains('+') && !t1.Contains('/') && !t1.Contains('='));
        check("srv tokens differ", t1 != t2);
        check("srv token hash is SHA-256 of token", th1.AsSpan().SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(t1))) && th1.Length == 32);
    }

    // AuthService: регистрация, вход, токены
    private static async Task ServiceChecks(Action<string, bool> check)
    {
        var e = new Env();
        var auth = e.Auth;

        // регистрация
        var r = await auth.RegisterAsync("Anna_1", "password123");
        check("srv register ok", r.IsOk && r.Value.Login == "Anna_1" && r.Value.UserId != Guid.Empty);
        var stored = await e.Users.FindByLoginKeyAsync("anna_1");
        check("srv stored password is a PBKDF2 hash, not the password",
            stored != null && stored.PasswordHash.StartsWith("pbkdf2-sha256$") && !stored.PasswordHash.Contains("password123"));
        check("srv register trims login", (await auth.RegisterAsync("  Boris  ", "password123")).Value?.Login == "Boris");

        var dup = await auth.RegisterAsync("anna_1", "otherpass999");
        check("srv duplicate login rejected (case-insensitive)", dup.Status == AuthStatus.LoginTaken);

        string[] badLogins = { null, "", "   ", "ab", new string('a', 33), "bad login", "a/b", "x;y", "name<script>" };
        foreach (var bl in badLogins)
            check($"srv invalid login rejected [{bl}]", (await auth.RegisterAsync(bl, "password123")).Status == AuthStatus.InvalidInput);
        foreach (var bp in new string[] { null, "", "short", new string('p', 129) })
            check($"srv invalid password rejected [{bp?.Length}]", (await auth.RegisterAsync("validlogin", bp)).Status == AuthStatus.InvalidInput);
        check("srv unicode login allowed", (await auth.RegisterAsync("Дарья-1", "password123")).IsOk);
        check("srv password may contain any characters", (await auth.RegisterAsync("symbols", "Pa$$ w0rd ;'\"<>é中")).IsOk);

        // вход
        var login = await auth.LoginAsync("ANNA_1", "password123");
        check("srv login ok (login case-insensitive)", login.IsOk && login.Value.Login == "Anna_1" && login.Value.Token.Length == 43);
        check("srv expiry = now + lifetime", login.Value.ExpiresAtUtc == e.Time.GetUtcNow().UtcDateTime.AddMinutes(e.Settings.TokenLifetimeMinutes));
        var session = await e.Sessions.FindByTokenHashAsync(TokenService.HashToken(login.Value.Token));
        check("srv session stores token HASH only", session != null && !Encoding.UTF8.GetString(session.TokenHash).Contains(login.Value.Token));

        var wrong = await auth.LoginAsync("anna_1", "wrongpassword");
        var unknown = await auth.LoginAsync("nobody_here", "password123");
        var weird = await auth.LoginAsync("bad login!", "password123");
        check("srv wrong password -> InvalidCredentials", wrong.Status == AuthStatus.InvalidCredentials);
        check("srv unknown user -> same status and same text as wrong password",
            unknown.Status == wrong.Status && unknown.Message == wrong.Message && weird.Status == wrong.Status && weird.Message == wrong.Message);
        check("srv null password / null login do not crash",
            (await auth.LoginAsync("anna_1", null)).Status == AuthStatus.InvalidCredentials
            && (await auth.LoginAsync(null, "x")).Status == AuthStatus.InvalidCredentials);

        // проверка токена
        var me = await auth.AuthenticateAsync(login.Value.Token);
        check("srv token authenticates", me != null && me.UserId == login.Value.UserId && me.Login == "Anna_1");
        check("srv garbage tokens rejected",
            await auth.AuthenticateAsync(null) == null && await auth.AuthenticateAsync("") == null
            && await auth.AuthenticateAsync("not-a-token") == null && await auth.AuthenticateAsync(new string('x', 500)) == null);

        // два входа = два независимых токена
        var login2 = await auth.LoginAsync("anna_1", "password123");
        check("srv two logins -> two different valid tokens",
            login2.Value.Token != login.Value.Token
            && await auth.AuthenticateAsync(login2.Value.Token) != null && await auth.AuthenticateAsync(login.Value.Token) != null);

        // выход
        await auth.LogoutAsync(me.SessionId);
        check("srv logout invalidates only that session",
            await auth.AuthenticateAsync(login.Value.Token) == null && await auth.AuthenticateAsync(login2.Value.Token) != null);

        // срок жизни 
        e.Time.Advance(TimeSpan.FromMinutes(e.Settings.TokenLifetimeMinutes - 1));
        check("srv token valid just before expiry", await auth.AuthenticateAsync(login2.Value.Token) != null);
        e.Time.Advance(TimeSpan.FromMinutes(2));
        check("srv token rejected after expiry", await auth.AuthenticateAsync(login2.Value.Token) == null);
        check("srv expired session removed on check", await e.Sessions.FindByTokenHashAsync(TokenService.HashToken(login2.Value.Token)) == null);

        // вход чистит просроченные сессии
        var oldLogin = await auth.LoginAsync("boris", "password123");
        e.Time.Advance(TimeSpan.FromMinutes(e.Settings.TokenLifetimeMinutes + 5));
        int before = e.Sessions.Count;
        await auth.LoginAsync("boris", "password123");
        check("srv login purges expired sessions", e.Sessions.Count == 1 && before >= 1 && await auth.AuthenticateAsync(oldLogin.Value.Token) == null);
    }

    // Защита от подбора
    private static async Task ThrottleChecks(Action<string, bool> check)
    {
        var e = new Env();
        await e.Auth.RegisterAsync("victim", "correct-password");
        await e.Auth.RegisterAsync("other", "other-password");

        for (int i = 0; i < 4; i++) await e.Auth.LoginAsync("victim", "bad");
        check("srv 4 failures: still allowed with correct password", (await e.Auth.LoginAsync("victim", "correct-password")).IsOk);

        for (int i = 0; i < 4; i++) await e.Auth.LoginAsync("victim", "bad");
        check("srv success resets failure counter", (await e.Auth.LoginAsync("victim", "correct-password")).IsOk);

        for (int i = 0; i < 5; i++) await e.Auth.LoginAsync("victim", "bad");
        var blocked = await e.Auth.LoginAsync("victim", "correct-password");
        check("srv 5 failures -> blocked even with the correct password", blocked.Status == AuthStatus.Throttled);
        check("srv block is per login (other user unaffected)", (await e.Auth.LoginAsync("other", "other-password")).IsOk);
        check("srv block is case-insensitive", (await e.Auth.LoginAsync("VICTIM", "correct-password")).Status == AuthStatus.Throttled);

        e.Time.Advance(TimeSpan.FromMinutes(e.Settings.LockoutMinutes - 1));
        check("srv still blocked before lockout ends", (await e.Auth.LoginAsync("victim", "correct-password")).Status == AuthStatus.Throttled);
        e.Time.Advance(TimeSpan.FromMinutes(2));
        check("srv unblocked after lockout", (await e.Auth.LoginAsync("victim", "correct-password")).IsOk);

        // неудачи вне окна не накапливаются
        for (int i = 0; i < 4; i++) await e.Auth.LoginAsync("victim", "bad");
        e.Time.Advance(TimeSpan.FromMinutes(e.Settings.FailedLoginWindowMinutes + 1));
        for (int i = 0; i < 4; i++) await e.Auth.LoginAsync("victim", "bad");
        check("srv failures outside the window do not add up", (await e.Auth.LoginAsync("victim", "correct-password")).IsOk);

        // блокировка работает и для несуществующих логинов
        for (int i = 0; i < 5; i++) await e.Auth.LoginAsync("ghost", "x");
        var ghost = await e.Auth.LoginAsync("ghost", "x");
        check("srv unknown login is throttled the same way", ghost.Status == AuthStatus.Throttled);
    }

    // Конкурентность
    private static async Task ConcurrencyChecks(Action<string, bool> check)
    {
        var e = new Env();
        var tasks = Enumerable.Range(0, 30)
            .Select(i => Task.Run(() => e.Auth.RegisterAsync("racer", "password" + i + "xx")))
            .ToArray();
        var results = await Task.WhenAll(tasks);
        check("srv 30 parallel registrations of one login: exactly one succeeds",
            results.Count(x => x.IsOk) == 1 && results.Count(x => x.Status == AuthStatus.LoginTaken) == 29);

        await e.Auth.RegisterAsync("parallel", "password123");
        var logins = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => e.Auth.LoginAsync("parallel", "password123"))));
        check("srv 20 parallel logins: all succeed with distinct tokens",
            logins.All(x => x.IsOk) && logins.Select(x => x.Value.Token).Distinct().Count() == 20);
    }

    // Сквозные проверки по HTTP 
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
            string address = app.Urls.First();
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(address) };

            var health = await http.GetAsync("/health");
            check("http /health 200", health.StatusCode == HttpStatusCode.OK);

            var reg = await http.PostAsJsonAsync("/auth/register", new RegisterRequest("Dasha", "password123"));
            var regBody = await reg.Content.ReadFromJsonAsync<UserInfo>();
            check("http register -> 201 + UserInfo", reg.StatusCode == HttpStatusCode.Created && regBody.Login == "Dasha");
            string regRaw = await (await http.PostAsJsonAsync("/auth/register", new RegisterRequest("Dasha2", "password123"))).Content.ReadAsStringAsync();
            check("http register response has no password/hash", !regRaw.Contains("password123") && !regRaw.ToLower().Contains("pbkdf2"));

            var dup = await http.PostAsJsonAsync("/auth/register", new RegisterRequest("dasha", "password123"));
            var dupErr = await dup.Content.ReadFromJsonAsync<ApiError>();
            check("http duplicate -> 409 login_taken", dup.StatusCode == HttpStatusCode.Conflict && dupErr.Code == "login_taken");

            var bad = await http.PostAsJsonAsync("/auth/register", new RegisterRequest("x", "short"));
            var badErr = await bad.Content.ReadFromJsonAsync<ApiError>();
            check("http invalid input -> 400 invalid_input", bad.StatusCode == HttpStatusCode.BadRequest && badErr.Code == "invalid_input" && badErr.Message.Length > 0);

            var junk = await http.PostAsync("/auth/register", new StringContent("{not json", Encoding.UTF8, "application/json"));
            check("http malformed JSON -> 400 (server alive)", junk.StatusCode == HttpStatusCode.BadRequest);
            var empty = await http.PostAsync("/auth/login", new StringContent("", Encoding.UTF8, "application/json"));
            check("http empty body -> 4xx, not 500", (int)empty.StatusCode >= 400 && (int)empty.StatusCode < 500);

            var wrong = await http.PostAsJsonAsync("/auth/login", new LoginRequest("Dasha", "nope-nope"));
            var wrongErr = await wrong.Content.ReadFromJsonAsync<ApiError>();
            var ghost = await http.PostAsJsonAsync("/auth/login", new LoginRequest("no_such_user", "nope-nope"));
            var ghostErr = await ghost.Content.ReadFromJsonAsync<ApiError>();
            check("http wrong password -> 401 invalid_credentials", wrong.StatusCode == HttpStatusCode.Unauthorized && wrongErr.Code == "invalid_credentials");
            check("http unknown user gives identical answer", ghost.StatusCode == wrong.StatusCode && ghostErr.Code == wrongErr.Code && ghostErr.Message == wrongErr.Message);

            var ok = await http.PostAsJsonAsync("/auth/login", new LoginRequest("dasha", "password123"));
            var auth = await ok.Content.ReadFromJsonAsync<AuthResponse>();
            check("http login -> 200 + token", ok.StatusCode == HttpStatusCode.OK && auth.Token.Length == 43 && auth.Login == "Dasha");

            // /auth/me
            var noToken = await http.GetAsync("/auth/me");
            var noTokenErr = await noToken.Content.ReadFromJsonAsync<ApiError>();
            check("http /auth/me without token -> 401", noToken.StatusCode == HttpStatusCode.Unauthorized && noTokenErr.Code == "unauthorized");

            HttpRequestMessage Req(HttpMethod m, string url, string token, string scheme = "Bearer")
            {
                var rq = new HttpRequestMessage(m, url);
                if (token != null) rq.Headers.TryAddWithoutValidation("Authorization", scheme + " " + token);
                return rq;
            }

            var me = await http.SendAsync(Req(HttpMethod.Get, "/auth/me", auth.Token));
            var meBody = await me.Content.ReadFromJsonAsync<UserInfo>();
            check("http /auth/me with token -> 200 + own user", me.StatusCode == HttpStatusCode.OK && meBody.UserId == auth.UserId);
            check("http bearer scheme is case-insensitive", (await http.SendAsync(Req(HttpMethod.Get, "/auth/me", auth.Token, "bearer"))).StatusCode == HttpStatusCode.OK);
            check("http wrong token -> 401", (await http.SendAsync(Req(HttpMethod.Get, "/auth/me", "totally-wrong"))).StatusCode == HttpStatusCode.Unauthorized);
            check("http wrong scheme (Basic) -> 401", (await http.SendAsync(Req(HttpMethod.Get, "/auth/me", auth.Token, "Basic"))).StatusCode == HttpStatusCode.Unauthorized);
            check("http token in query string is NOT accepted", (await http.GetAsync("/auth/me?access_token=" + auth.Token)).StatusCode == HttpStatusCode.Unauthorized);

            // выход
            var out1 = await http.SendAsync(Req(HttpMethod.Post, "/auth/logout", auth.Token));
            check("http logout -> 204", out1.StatusCode == HttpStatusCode.NoContent);
            check("http token dead after logout", (await http.SendAsync(Req(HttpMethod.Get, "/auth/me", auth.Token))).StatusCode == HttpStatusCode.Unauthorized);
            check("http logout without token -> 401", (await http.PostAsync("/auth/logout", null)).StatusCode == HttpStatusCode.Unauthorized);

            // блокировка по HTTP
            await http.PostAsJsonAsync("/auth/register", new RegisterRequest("bruteforce", "password123"));
            HttpStatusCode last = 0;
            for (int i = 0; i < 6; i++)
                last = (await http.PostAsJsonAsync("/auth/login", new LoginRequest("bruteforce", "guess" + i))).StatusCode;
            var tooMany = await http.PostAsJsonAsync("/auth/login", new LoginRequest("bruteforce", "password123"));
            var tooManyErr = await tooMany.Content.ReadFromJsonAsync<ApiError>();
            check("http after 5 failures -> 429 too_many_attempts (even for the right password)",
                last == HttpStatusCode.TooManyRequests && tooMany.StatusCode == HttpStatusCode.TooManyRequests && tooManyErr.Code == "too_many_attempts");

            // параллельные запросы к серверу
            var many = await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
                http.PostAsJsonAsync("/auth/register", new RegisterRequest("user_" + i, "password123"))));
            check("http 25 parallel registrations all succeed", many.All(m => m.StatusCode == HttpStatusCode.Created));

            // неизвестные пути
            check("http unknown path -> 404", (await http.GetAsync("/nope")).StatusCode == HttpStatusCode.NotFound);
            check("http GET on POST-only path -> 405", (await http.GetAsync("/auth/login")).StatusCode == HttpStatusCode.MethodNotAllowed);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        bool refused = false;
        try { ServerHost.Build(Array.Empty<string>(), b => { b.Logging.ClearProviders(); }); }
        catch (InvalidOperationException) { refused = true; }
        check("srv startup refuses to build without stores", refused);

        // некорректные настройки Auth
        bool badConfig = false;
        try
        {
            var bad = ServerHost.Build(Array.Empty<string>(), b =>
            {
                b.WebHost.UseUrls("http://127.0.0.1:0");
                b.Logging.ClearProviders();
                b.Configuration["Auth:PasswordIterations"] = "5";
                b.Services.AddInMemoryPersistence();
            });
            try { await bad.StartAsync(); } finally { await bad.DisposeAsync(); }
        }
        catch (OptionsValidationException) { badConfig = true; }
        check("srv startup rejects invalid Auth config (ValidateOnStart)", badConfig);
    }
}
