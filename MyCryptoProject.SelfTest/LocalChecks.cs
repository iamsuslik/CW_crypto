using System.Security.Cryptography;
using System.Text;
using MyCryptoProject.ClientLogic.Storage;
using MyCryptoProject.Contracts.Chats;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.KeyExchange;
using MyCryptoProject.Core.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

public static class LocalChecks
{
    private const int FastIterations = 1000;

    private static byte[] Rand(int n) => RandomNumberGenerator.GetBytes(n);

    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
        catch { return false; }
    }

    private static LocalChat NewChat(Guid? id = null, LocalChatRole role = LocalChatRole.Initiator,
        LocalChatState state = LocalChatState.Pending, CipherAlgorithm alg = CipherAlgorithm.RC6, DateTime? created = null) => new()
    {
        ChatId = id ?? Guid.NewGuid(),
        PeerId = Guid.NewGuid(),
        PeerLogin = "bob_c",
        Role = role,
        Algorithm = alg,
        Mode = CipherMode.CBC,
        Padding = PaddingMode.PKCS7,
        State = state,
        MyPublicKey = Rand(256),
        CreatedAtUtc = created ?? DateTime.UtcNow
    };

    private static LocalMessage NewMsg(Guid chatId, MessageStatus status = MessageStatus.Sent, DateTime? sent = null, string text = "привет") => new()
    {
        MessageId = Guid.NewGuid(),
        ChatId = chatId,
        Direction = MessageDirection.Sent,
        Kind = MessageKind.Text,
        SentAtUtc = sent ?? DateTime.UtcNow,
        Text = text,
        Status = status
    };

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
                check("local checks section '" + name + "' threw " + text, false);
            }
        }

        await Guard("paths", () => PathChecks(check));
        await Guard("dh export", () => DhExportChecks(check));
        await Guard("protector", () => ProtectorChecks(check));
        await Guard("key store", () => KeyStoreChecks(check));
        await Guard("key agreement", () => AgreementChecks(check));
        await Guard("memory store contract", () => ContractChecks(check, "memory", () => Task.FromResult<(ILocalStore, Func<Task<ILocalStore>>, Action)>(
            (new InMemoryLocalStore(), null, () => { }))));

        if (Environment.GetEnvironmentVariable("SKIP_SQLITE") == "1")
        {
            Console.WriteLine("SQLite checks skipped (SKIP_SQLITE=1).");
            return;
        }
        await Guard("sqlite store contract", () => ContractChecks(check, "sqlite", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "mcp-local-" + Guid.NewGuid().ToString("N"));
            string file = Path.Combine(dir, "local.db");
            ILocalStore first = new LocalDb(file);
            Func<Task<ILocalStore>> reopen = () => Task.FromResult<ILocalStore>(new LocalDb(file));
            Action cleanup = () =>
            {
                for (int i = 0; i < 5; i++)
                {
                    try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return; }
                    catch { Thread.Sleep(100); }
                }
            };
            return Task.FromResult<(ILocalStore, Func<Task<ILocalStore>>, Action)>((first, reopen, cleanup));
        }));
        await Guard("sqlite specifics", () => SqliteChecks(check));
    }

    // Пути и имена файлов
    private static Task PathChecks(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "mcp-paths-" + Guid.NewGuid().ToString("N"));
        Guid user = Guid.NewGuid(), chat = Guid.NewGuid(), msg = Guid.NewGuid();
        var p = new UserDataPaths(root, user);

        check("paths: user folder is named by userId, not by login", Path.GetFileName(p.UserDir) == user.ToString("D"));
        check("paths: database lies in the user folder", p.DbPath == Path.Combine(p.UserDir, "local.db"));
        check("paths: files and fragments have their own roots", p.FilesRoot == Path.Combine(p.UserDir, "files") && p.IncomingRoot == Path.Combine(p.UserDir, "incoming"));
        check("paths: per-chat folders are named by chatId", Path.GetFileName(p.FilesDir(chat)) == chat.ToString("D") && Path.GetFileName(p.IncomingDir(chat)) == chat.ToString("D"));
        check("paths: two users never share a folder", new UserDataPaths(root, Guid.NewGuid()).UserDir != p.UserDir);

        bool a = false, b = false, c = false;
        try { new UserDataPaths(root, Guid.Empty); } catch (ArgumentException) { a = true; }
        try { new UserDataPaths("", user); } catch (ArgumentException) { b = true; }
        try { new UserDataPaths(null, user); } catch (ArgumentException) { c = true; }
        check("paths: an empty user id or root is refused", a && b && c);

        try
        {
            p.EnsureCreated();
            check("paths: EnsureCreated makes the folders", Directory.Exists(p.UserDir) && Directory.Exists(p.FilesRoot) && Directory.Exists(p.IncomingRoot));
            p.EnsureCreated();
            check("paths: EnsureCreated can be repeated", true);
        }
        finally { try { Directory.Delete(root, true); } catch { } }

        string file = p.FilePath(chat, msg, "photo.jpg");
        check("paths: a file path is inside the chat folder and starts with the message id", Path.GetDirectoryName(file) == p.FilesDir(chat) && Path.GetFileName(file) == msg.ToString("D") + "_photo.jpg");
        string rel = p.ToRelative(file);
        check("paths: the relative path has no root", !Path.IsPathRooted(rel) && !rel.StartsWith(".."));
        check("paths: relative path converts back", p.ToAbsolute(rel) == file);

        bool outside = false, rooted = false, traversal = false, empty = false, outsideRel = false;
        try { p.ToRelative(Path.Combine(root, "other", "x")); } catch (ArgumentException) { outsideRel = true; }
        try { p.ToAbsolute(Path.Combine("..", "x.txt")); } catch (ArgumentException) { traversal = true; }
        try { p.ToAbsolute(Path.Combine("files", "..", "..", "..", "x.txt")); } catch (ArgumentException) { outside = true; }
        try { p.ToAbsolute(Path.GetTempPath()); } catch (ArgumentException) { rooted = true; }
        try { p.ToAbsolute(" "); } catch (ArgumentException) { empty = true; }
        check("paths: a path outside the user folder cannot be made relative", outsideRel);
        check("paths: '..' in a stored path is refused", traversal && outside);
        check("paths: an absolute path in the database is refused", rooted);
        check("paths: an empty path is refused", empty);

        // имена файлов
        string S(string x) => UserDataPaths.SafeFileName(x);
        check("name: ordinary name is kept", S("report.pdf") == "report.pdf");
        check("name: Cyrillic name and spaces are kept", S("Курсовая работа.docx") == "Курсовая работа.docx");
        check("name: unix traversal is cut to the last component", S("../../etc/passwd") == "passwd");
        check("name: windows traversal is cut to the last component", S(@"..\..\Windows\evil.exe") == "evil.exe");
        check("name: a drive letter is removed", S(@"C:\Users\x\a.txt") == "a.txt" && S("C:a.txt") == "Ca.txt");
        check("name: forbidden characters are removed", S("a<b>c:d\"e|f?g*h.txt") == "abcdefgh.txt");
        check("name: control characters are removed", S("a\u0000b\u0007c\n.txt") == "abc.txt");
        check("name: the right-to-left override is removed (no fake extension)", S("photo\u202Egpj.exe") == "photogpj.exe");
        check("name: trailing dots and spaces are removed", S("name. . ") == "name");
        check("name: empty and blank names become 'file'", S("") == "file" && S("   ") == "file" && S(null) == "file");
        check("name: only dots becomes 'file'", S("...") == "file" && S("..") == "file" && S(".") == "file");
        check("name: only forbidden characters becomes 'file'", S("<>:|?*") == "file" && S("///") == "file");
        check("name: reserved device names get a prefix", S("CON") == "_CON" && S("nul.txt") == "_nul.txt" && S("Com1.log") == "_Com1.log" && S("LPT9") == "_LPT9");
        check("name: names that merely start with a reserved word are kept", S("console.txt") == "console.txt" && S("NULL") == "NULL");
        check("name: a name that is only an extension gets a base name", S(".gitignore") == "file.gitignore");
        string longName = new string('a', 300) + ".txt";
        string cut = S(longName);
        check("name: a long name is shortened but keeps its extension", cut.Length <= UserDataPaths.MaxFileNameLength && cut.EndsWith(".txt"));
        string longExt = S("a." + new string('x', 200));
        check("name: a huge extension cannot swallow the whole name", longExt.Length <= UserDataPaths.MaxFileNameLength + 1 && longExt.StartsWith("a"));
        string emoji = S(string.Concat(Enumerable.Repeat("😀", 80)) + ".png");
        check("name: shortening does not split a surrogate pair", emoji.Length <= UserDataPaths.MaxFileNameLength && !char.IsHighSurrogate(emoji[emoji.Length - 5]));
        string[] nasty = { "../x", @"..\x", "a/b/c", "CON", "nul", "x\u0000", "....//....//x", "C:\\", "\\\\server\\share\\f.txt", "<>", "a.", " a " };
        check("name: no result ever contains a separator, is empty or equals '.' or '..'",
            nasty.All(n => { string r = S(n); return r.Length > 0 && r.IndexOfAny(new[] { '/', '\\', ':', '\0' }) < 0 && r != "." && r != ".."; }));
        check("name: the same input always gives the same output", S("x/y.txt") == S("x/y.txt"));
        return Task.CompletedTask;
    }

    // Экспорт и импорт закрытого значения DH 
    private static Task DhExportChecks(Action<string, bool> check)
    {
        var g = DhGroup.Modp2048;
        var dh = new DiffieHellman(g);
        byte[] x = dh.ExportPrivateKey();
        check("dh: the exported private value has the group's length", x.Length == g.ByteLength);
        var restored = DiffieHellman.FromPrivateKey(g, x);
        check("dh: a restored side has the same public value", restored.GetPublicKeyBytes().AsSpan().SequenceEqual(dh.GetPublicKeyBytes()));
        var peer = new DiffieHellman(g);
        check("dh: a restored side computes the same shared secret",
            restored.ComputeSharedSecret(peer.GetPublicKeyBytes()).AsSpan().SequenceEqual(peer.ComputeSharedSecret(dh.GetPublicKeyBytes())));
        check("dh: two different sides export different private values", !new DiffieHellman(g).ExportPrivateKey().AsSpan().SequenceEqual(x));

        bool zero = false, one = false, big = false, wrongLen = false, nul = false, tooShort = false;
        try { DiffieHellman.FromPrivateKey(g, new byte[g.ByteLength]); } catch (CryptographicException) { zero = true; }
        byte[] oneBytes = new byte[g.ByteLength]; oneBytes[^1] = 1;
        try { DiffieHellman.FromPrivateKey(g, oneBytes); } catch (CryptographicException) { one = true; }
        byte[] qBytes = g.Q.ToByteArray(isUnsigned: true, isBigEndian: true);
        byte[] atQ = new byte[g.ByteLength]; qBytes.CopyTo(atQ, g.ByteLength - qBytes.Length);
        try { DiffieHellman.FromPrivateKey(g, atQ); } catch (CryptographicException) { big = true; }
        try { DiffieHellman.FromPrivateKey(g, new byte[g.ByteLength + 1]); } catch (CryptographicException) { wrongLen = true; }
        try { DiffieHellman.FromPrivateKey(g, null); } catch (ArgumentNullException) { nul = true; }
        try { DiffieHellman.FromPrivateKey(g, new byte[10]); } catch (CryptographicException) { tooShort = true; }
        check("dh: private values 0, 1 and q are refused", zero && one && big);
        check("dh: wrong length and null are refused", wrongLen && nul && tooShort);
        return Task.CompletedTask;
    }

    // Защита секретов
    private static async Task ProtectorChecks(Action<string, bool> check)
    {
        byte[] salt = PasswordKdf.NewSalt();
        byte[] master = PasswordKdf.DeriveMasterKey("пароль-123", salt, FastIterations);
        check("kdf: the master key is 32 bytes", master.Length == 32);
        check("kdf: the same password and salt give the same key", PasswordKdf.DeriveMasterKey("пароль-123", salt, FastIterations).AsSpan().SequenceEqual(master));
        check("kdf: another password gives another key", !PasswordKdf.DeriveMasterKey("пароль-124", salt, FastIterations).AsSpan().SequenceEqual(master));
        check("kdf: another salt gives another key", !PasswordKdf.DeriveMasterKey("пароль-123", PasswordKdf.NewSalt(), FastIterations).AsSpan().SequenceEqual(master));
        check("kdf: another iteration count gives another key", !PasswordKdf.DeriveMasterKey("пароль-123", salt, FastIterations + 1).AsSpan().SequenceEqual(master));
        check("kdf: salts are random", !PasswordKdf.NewSalt().AsSpan().SequenceEqual(PasswordKdf.NewSalt()) && PasswordKdf.NewSalt().Length == 16);
        check("kdf: the check value differs from the key and is 32 bytes", PasswordKdf.MakeCheck(master).Length == 32 && !PasswordKdf.MakeCheck(master).AsSpan().SequenceEqual(master));
        check("kdf: the check value does not reveal the key", !PasswordKdf.MakeCheck(master).AsSpan().SequenceEqual(PasswordKdf.MakeCheck(PasswordKdf.DeriveMasterKey("другой", salt, FastIterations))));
        check("kdf: an empty password is refused", await Throws<ArgumentException>(() => { PasswordKdf.DeriveMasterKey("", salt, FastIterations); return Task.CompletedTask; }));
        check("kdf: a bad salt is refused", await Throws<ArgumentException>(() => { PasswordKdf.DeriveMasterKey("a", new byte[3], FastIterations); return Task.CompletedTask; }));
        check("kdf: a silly iteration count is refused",
            await Throws<ArgumentOutOfRangeException>(() => { PasswordKdf.DeriveMasterKey("a", salt, 0); return Task.CompletedTask; })
            && await Throws<ArgumentOutOfRangeException>(() => { PasswordKdf.DeriveMasterKey("a", salt, int.MaxValue); return Task.CompletedTask; }));

        using var prot = new PasswordKeyProtector(master);
        Guid chat = Guid.NewGuid();

        bool roundTrip = true;
        foreach (int len in new[] { 1, 15, 16, 17, 31, 32, 33, 100, 256, 300 })
        {
            byte[] secret = Rand(len);
            byte[] blob = prot.Protect(SecretPurpose.ChatKey, chat, secret);
            roundTrip &= prot.Unprotect(SecretPurpose.ChatKey, chat, blob).AsSpan().SequenceEqual(secret);
        }
        check("protector: secrets of every length round-trip", roundTrip);

        byte[] key = Rand(32);
        byte[] b1 = prot.Protect(SecretPurpose.ChatKey, chat, key);
        byte[] b2 = prot.Protect(SecretPurpose.ChatKey, chat, key);
        check("protector: protecting the same secret twice gives different blocks (random IV)", !b1.AsSpan().SequenceEqual(b2));
        check("protector: the block does not contain the secret in clear", b1.AsSpan().IndexOf(key) < 0);
        check("protector: the block format is version + IV + ciphertext + tag", b1[0] == 1 && b1.Length == 1 + 16 + 48 + 32);   // 32 байта + набивка = 48

        check("protector: wrong purpose is refused", await Throws<SecretProtectionException>(() => { prot.Unprotect(SecretPurpose.DhPrivate, chat, b1); return Task.CompletedTask; }));
        check("protector: another chat id is refused (a block cannot be moved to another record)",
            await Throws<SecretProtectionException>(() => { prot.Unprotect(SecretPurpose.ChatKey, Guid.NewGuid(), b1); return Task.CompletedTask; }));
        using (var other = new PasswordKeyProtector(PasswordKdf.DeriveMasterKey("чужой пароль", salt, FastIterations)))
            check("protector: another master key is refused", await Throws<SecretProtectionException>(() => { other.Unprotect(SecretPurpose.ChatKey, chat, b1); return Task.CompletedTask; }));

        // подделка: изменение ЛЮБОГО байта блока обнаруживается (есть HMAC)
        int undetected = 0;
        for (int i = 0; i < b1.Length; i++)
        {
            byte[] bad = (byte[])b1.Clone();
            bad[i] ^= 0x01;
            try { prot.Unprotect(SecretPurpose.ChatKey, chat, bad); undetected++; } catch (SecretProtectionException) { }
        }
        check("protector: changing any single byte of the block is detected", undetected == 0);

        bool shortOk = true;
        foreach (int cut in new[] { 0, 1, 16, 48, b1.Length - 1 })
            shortOk &= await Throws<SecretProtectionException>(() => { prot.Unprotect(SecretPurpose.ChatKey, chat, b1.AsSpan(0, cut).ToArray()); return Task.CompletedTask; });
        check("protector: truncated blocks are refused", shortOk);
        check("protector: an extended block is refused", await Throws<SecretProtectionException>(() => { prot.Unprotect(SecretPurpose.ChatKey, chat, b1.Concat(new byte[16]).ToArray()); return Task.CompletedTask; }));
        check("protector: null is refused", await Throws<SecretProtectionException>(() => { prot.Unprotect(SecretPurpose.ChatKey, chat, null); return Task.CompletedTask; }));
        check("protector: an empty secret is refused", await Throws<ArgumentException>(() => { prot.Protect(SecretPurpose.ChatKey, chat, Array.Empty<byte>()); return Task.CompletedTask; }));
        check("protector: a master key of the wrong size is refused", await Throws<ArgumentException>(() => { new PasswordKeyProtector(new byte[16]); return Task.CompletedTask; }));
    }

    // KeyStore
    private static async Task KeyStoreChecks(Action<string, bool> check)
    {
        var store = new InMemoryLocalStore();
        using (var ks = await KeyStore.OpenAsync(store, "secret-pw", FastIterations))
            check("keystore: a new profile writes salt, iterations and the check value",
                (await store.GetMetaAsync(KeyStore.MetaSalt))?.Length == 16 && (await store.GetMetaAsync(KeyStore.MetaIterations))?.Length == 4 && (await store.GetMetaAsync(KeyStore.MetaCheck))?.Length == 32);

        byte[] salt = await store.GetMetaAsync(KeyStore.MetaSalt);
        using (var again = await KeyStore.OpenAsync(store, "secret-pw", 5))
            check("keystore: reopening with the right password works and keeps the stored salt and iterations",
                (await store.GetMetaAsync(KeyStore.MetaSalt)).AsSpan().SequenceEqual(salt));
        check("keystore: the wrong password is refused", await Throws<WrongLocalPasswordException>(async () => { (await KeyStore.OpenAsync(store, "wrong", FastIterations)).Dispose(); }));
        check("keystore: a password that differs only in case is refused", await Throws<WrongLocalPasswordException>(async () => { (await KeyStore.OpenAsync(store, "SECRET-pw", FastIterations)).Dispose(); }));
        check("keystore: an empty password is refused", await Throws<ArgumentException>(async () => { (await KeyStore.OpenAsync(store, "", FastIterations)).Dispose(); }));

        var s2 = new InMemoryLocalStore();
        (await KeyStore.OpenAsync(s2, "pw", FastIterations)).Dispose();
        check("keystore: two profiles get different salts", !(await s2.GetMetaAsync(KeyStore.MetaSalt)).AsSpan().SequenceEqual(salt));

        // повреждение служебных данных
        var s3 = new InMemoryLocalStore();
        (await KeyStore.OpenAsync(s3, "pw", FastIterations)).Dispose();
        await s3.SetMetaAsync(KeyStore.MetaSalt, new byte[5]);
        check("keystore: a damaged salt is reported as damaged data (not as a wrong password)",
            await Throws<LocalStoreException>(async () => { (await KeyStore.OpenAsync(s3, "pw", FastIterations)).Dispose(); }) &&
            !await Throws<WrongLocalPasswordException>(async () => { (await KeyStore.OpenAsync(s3, "pw", FastIterations)).Dispose(); }));
        var s4 = new InMemoryLocalStore();
        (await KeyStore.OpenAsync(s4, "pw", FastIterations)).Dispose();
        await s4.SetMetaAsync(KeyStore.MetaIterations, new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });
        check("keystore: an absurd stored iteration count is refused (no endless key derivation)", await Throws<LocalStoreException>(async () => { (await KeyStore.OpenAsync(s4, "pw", FastIterations)).Dispose(); }));
        var s5 = new InMemoryLocalStore();
        await s5.SetMetaAsync(KeyStore.MetaSalt, new byte[16]);   // создание профиля прервалось до записи проверочного значения
        using (var recovered = await KeyStore.OpenAsync(s5, "pw", FastIterations))
            check("keystore: an interrupted profile creation is simply started again", (await s5.GetMetaAsync(KeyStore.MetaCheck)) != null);
        check("keystore: absurd iteration count for a new profile is refused", await Throws<ArgumentOutOfRangeException>(async () => { (await KeyStore.OpenAsync(new InMemoryLocalStore(), "pw", 0)).Dispose(); }));

        // жизненный цикл ключей
        using var keys = await KeyStore.OpenAsync(store, "secret-pw", FastIterations);
        byte[] x = Rand(256), k = Rand(32);

        var chat = NewChat();
        check("keystore: an initiator chat is added", await keys.AddChatWithSecretAsync(chat, x));
        LocalChat row = await store.GetChatAsync(chat.ChatId);
        check("keystore: the row is Pending, holds a secret block and no key block", row.State == LocalChatState.Pending && row.SecretBlob != null && row.KeyBlob == null);
        check("keystore: the private value is not in the database in clear", row.SecretBlob.AsSpan().IndexOf(x) < 0);
        check("keystore: the private value can be read back", (await keys.LoadDhSecretAsync(chat.ChatId)).AsSpan().SequenceEqual(x));
        check("keystore: there is no chat key yet", await keys.LoadChatKeyAsync(chat.ChatId) == null);
        check("keystore: adding the same chat twice is refused", !await keys.AddChatWithSecretAsync(chat, x));
        check("keystore: an unknown chat has no secrets", await keys.LoadDhSecretAsync(Guid.NewGuid()) == null && await keys.LoadChatKeyAsync(Guid.NewGuid()) == null);

        byte[] peerPub = Rand(256);
        check("keystore: activation succeeds", await keys.ActivateAsync(chat.ChatId, k, peerPub));
        row = await store.GetChatAsync(chat.ChatId);
        check("keystore: after activation: Active, key block present, secret block erased, peer key stored",
            row.State == LocalChatState.Active && row.KeyBlob != null && row.SecretBlob == null && row.PeerPublicKey.AsSpan().SequenceEqual(peerPub));
        check("keystore: the chat key is not in the database in clear", row.KeyBlob.AsSpan().IndexOf(k) < 0);
        check("keystore: the private value is gone for good", await keys.LoadDhSecretAsync(chat.ChatId) == null);
        check("keystore: the chat key can be read back", (await keys.LoadChatKeyAsync(chat.ChatId)).AsSpan().SequenceEqual(k));
        check("keystore: a second activation is refused and keeps the first key", !await keys.ActivateAsync(chat.ChatId, Rand(32), peerPub) && (await keys.LoadChatKeyAsync(chat.ChatId)).AsSpan().SequenceEqual(k));
        check("keystore: activation of an unknown chat is refused", !await keys.ActivateAsync(Guid.NewGuid(), k, peerPub));

        // приглашённый
        var inv = NewChat(role: LocalChatRole.Invitee);
        check("keystore: an invitee chat is added as Active with a key", await keys.AddActiveChatAsync(inv, k));
        row = await store.GetChatAsync(inv.ChatId);
        check("keystore: the invitee row has a key block and no secret block", row.State == LocalChatState.Active && row.KeyBlob != null && row.SecretBlob == null);
        check("keystore: the invitee key reads back", (await keys.LoadChatKeyAsync(inv.ChatId)).AsSpan().SequenceEqual(k));

        // блок нельзя перенести в другую запись
        var thief = NewChat(role: LocalChatRole.Invitee, state: LocalChatState.Active);
        thief.KeyBlob = (await store.GetChatAsync(inv.ChatId)).KeyBlob;
        await store.AddChatAsync(thief);
        check("keystore: a key block copied into another chat is refused", await Throws<SecretProtectionException>(() => keys.LoadChatKeyAsync(thief.ChatId)));

        // чужой пароль не читает секреты
        {
            var foreign = await store.GetChatAsync(inv.ChatId);
            var copy = new InMemoryLocalStore();
            await copy.AddChatAsync(foreign);
            // у «чужого» хранилища другая соль и другой пароль: тот же блок прочитать нельзя
            using var alien = await KeyStore.OpenAsync(copy, "other-profile", FastIterations);
            check("keystore: another profile cannot read the block", await Throws<SecretProtectionException>(() => alien.LoadChatKeyAsync(inv.ChatId)));
        }

        // закрытие
        var closing = NewChat();
        await keys.AddChatWithSecretAsync(closing, x);
        var sending = NewMsg(closing.ChatId, MessageStatus.Sending);
        var receiving = NewMsg(closing.ChatId, MessageStatus.Receiving);
        var decrypting = NewMsg(closing.ChatId, MessageStatus.Decrypting);
        var done = NewMsg(closing.ChatId, MessageStatus.Received);
        var failedBefore = NewMsg(closing.ChatId, MessageStatus.Failed); failedBefore.Error = "раньше";
        foreach (var m in new[] { sending, receiving, decrypting, done, failedBefore }) await store.AddMessageAsync(m);
        var elsewhere = NewMsg(inv.ChatId, MessageStatus.Receiving);
        await store.AddMessageAsync(elsewhere);

        DateTime when = new(2031, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        check("keystore: closing reports how many unfinished messages it failed", await keys.CloseChatAsync(closing.ChatId, when, "чат закрыт") == 3);
        row = await store.GetChatAsync(closing.ChatId);
        check("keystore: a closed chat is Closed, dated, and holds no secrets", row.State == LocalChatState.Closed && row.ClosedAtUtc == when && row.SecretBlob == null && row.KeyBlob == null);
        check("keystore: after closing the key cannot be loaded", await keys.LoadChatKeyAsync(closing.ChatId) == null && await keys.LoadDhSecretAsync(closing.ChatId) == null);
        var all = (await store.GetMessagesAsync(closing.ChatId)).ToDictionary(m => m.MessageId);
        check("keystore: unfinished messages became Failed with the reason",
            all[sending.MessageId].Status == MessageStatus.Failed && all[receiving.MessageId].Status == MessageStatus.Failed && all[decrypting.MessageId].Status == MessageStatus.Failed
            && all[sending.MessageId].Error == "чат закрыт");
        check("keystore: finished messages are untouched", all[done.MessageId].Status == MessageStatus.Received && all[failedBefore.MessageId].Error == "раньше");
        check("keystore: other chats are untouched", (await store.GetMessageAsync(elsewhere.MessageId)).Status == MessageStatus.Receiving);
        check("keystore: closing twice is harmless and keeps the first date", await keys.CloseChatAsync(closing.ChatId, when.AddDays(1), "ещё раз") == 0 && (await store.GetChatAsync(closing.ChatId)).ClosedAtUtc == when);
        check("keystore: a closed chat cannot be activated again", !await keys.ActivateAsync(closing.ChatId, k, peerPub));
        check("keystore: closing an unknown chat does nothing", await keys.CloseChatAsync(Guid.NewGuid(), when, "x") == 0);

        // стирание секретов, ключ чата тоже
        check("keystore: closing erases the chat key too", await keys.CloseChatAsync(inv.ChatId, when, "x") == 1 && await keys.LoadChatKeyAsync(inv.ChatId) == null);
    }

    // Обмен ключами
    private static async Task AgreementChecks(Action<string, bool> check)
    {
        var aliceStore = new InMemoryLocalStore();
        var bobStore = new InMemoryLocalStore();
        using var aliceKeys = await KeyStore.OpenAsync(aliceStore, "alice-password", FastIterations);
        using var bobKeys = await KeyStore.OpenAsync(bobStore, "bob-password", FastIterations);
        var alice = new ChatKeyAgreement(aliceStore, aliceKeys);
        var bob = new ChatKeyAgreement(bobStore, bobKeys);

        foreach (var algorithm in new[] { CipherAlgorithm.RC6, CipherAlgorithm.Twofish })
        {
            string tag = $"agreement[{algorithm}]";
            Guid chatId = Guid.NewGuid();

            // 1. Алиса создаёт чат
            var hs = ChatKeyAgreement.StartInitiator();
            byte[] A = hs.PublicKey;
            check($"{tag}: the initiator gets a public value of the group's size", A.Length == DhGroup.Modp2048.ByteLength);
            var aliceRow = NewChat(chatId, alg: algorithm);
            check($"{tag}: the initiator chat is saved", await alice.SaveInitiatorChatAsync(aliceRow, hs));
            var saved = await aliceStore.GetChatAsync(chatId);
            check($"{tag}: saved as initiator, Pending, with our public key and a protected secret",
                saved.Role == LocalChatRole.Initiator && saved.State == LocalChatState.Pending && saved.MyPublicKey.AsSpan().SequenceEqual(A) && saved.SecretBlob != null && saved.KeyBlob == null);
            check($"{tag}: the in-memory private value was wiped after saving", hs.PrivateKey.All(b => b == 0));

            // 2. Боб принимает
            var inv = ChatKeyAgreement.AcceptInvitation(chatId, algorithm, ChatConstants.DhGroupModp2048, A);
            byte[] B = inv.PublicKey;
            byte[] bobKeyCopy = (byte[])inv.ChatKey.Clone();
            check($"{tag}: the invitee gets B and K at once, K is 32 bytes", B.Length == 256 && inv.ChatKey.Length == 32);
            var bobRow = NewChat(chatId, role: LocalChatRole.Invitee, alg: algorithm);
            check($"{tag}: the invitee chat is saved", await bob.SaveInviteeChatAsync(bobRow, inv, A));
            var bobSaved = await bobStore.GetChatAsync(chatId);
            check($"{tag}: saved as invitee, Active, with both public keys, a key block and NO secret block",
                bobSaved.Role == LocalChatRole.Invitee && bobSaved.State == LocalChatState.Active && bobSaved.MyPublicKey.AsSpan().SequenceEqual(B)
                && bobSaved.PeerPublicKey.AsSpan().SequenceEqual(A) && bobSaved.KeyBlob != null && bobSaved.SecretBlob == null);
            check($"{tag}: the in-memory key was wiped after saving", inv.ChatKey.All(b => b == 0));

            // 3. Алиса «перезапускает программу»: новый KeyStore на тех же данных, и завершает обмен
            using (var aliceKeys2 = await KeyStore.OpenAsync(aliceStore, "alice-password", 1))
            {
                var alice2 = new ChatKeyAgreement(aliceStore, aliceKeys2);
                check($"{tag}: after a restart the initiator can still complete the exchange", await alice2.CompleteInitiatorAsync(chatId, B));
                byte[] aliceKey = await aliceKeys2.LoadChatKeyAsync(chatId);
                byte[] bobKey = await bobKeys.LoadChatKeyAsync(chatId);
                check($"{tag}: both sides now hold the SAME chat key", aliceKey.AsSpan().SequenceEqual(bobKey) && aliceKey.AsSpan().SequenceEqual(bobKeyCopy));
                var done = await aliceStore.GetChatAsync(chatId);
                check($"{tag}: the initiator's row is Active, the peer key stored, the secret erased",
                    done.State == LocalChatState.Active && done.PeerPublicKey.AsSpan().SequenceEqual(B) && done.SecretBlob == null && done.KeyBlob != null);
                check($"{tag}: the private value cannot be loaded any more", await aliceKeys2.LoadDhSecretAsync(chatId) == null);
                check($"{tag}: the exchange cannot be completed twice", !await alice2.CompleteInitiatorAsync(chatId, B));

                // ключ действительно работает: шифруем у Алисы, расшифровываем у Боба
                var p = CipherParams.Create(CipherMode.CBC, 16);
                byte[] plain = Encoding.UTF8.GetBytes("секретное сообщение " + algorithm);
                MessageCrypto.CreateContext(algorithm, aliceKey, CipherMode.CBC, PaddingMode.PKCS7, p).Encrypt(plain, out byte[] ct);
                MessageCrypto.CreateContext(algorithm, bobKey, CipherMode.CBC, PaddingMode.PKCS7, p).Decrypt(ct, out byte[] back);
                check($"{tag}: a message encrypted with Alice's key opens with Bob's", back.AsSpan().SequenceEqual(plain));
                check($"{tag}: the fingerprint is the same on both sides", DiffieHellman.Fingerprint(done.MyPublicKey, done.PeerPublicKey) == DiffieHellman.Fingerprint(bobSaved.PeerPublicKey, bobSaved.MyPublicKey));
            }
        }

        // ключи разных чатов и алгоритмов различаются
        var a1 = ChatKeyAgreement.StartInitiator();
        var sameChat = Guid.NewGuid();
        var i1 = ChatKeyAgreement.AcceptInvitation(sameChat, CipherAlgorithm.RC6, ChatConstants.DhGroupModp2048, a1.PublicKey);
        check("agreement: two different handshakes give different chat keys", !i1.ChatKey.AsSpan().SequenceEqual(ChatKeyAgreement.AcceptInvitation(sameChat, CipherAlgorithm.RC6, ChatConstants.DhGroupModp2048, a1.PublicKey).ChatKey));

        // подделанные и недопустимые значения
        var hs2 = ChatKeyAgreement.StartInitiator();
        Guid chat2 = Guid.NewGuid();
        await alice.SaveInitiatorChatAsync(NewChat(chat2), hs2);
        byte[] one = new byte[256]; one[^1] = 1;
        byte[] pMinus1 = DhGroup.Modp2048.P.ToByteArray(isUnsigned: true, isBigEndian: true); pMinus1[^1] -= 1;
        foreach (var (label, bad) in new[] { ("zero", new byte[256]), ("one", one), ("p-1", pMinus1), ("short", new byte[10]) })
        {
            check($"agreement: an invalid peer value ({label}) is refused", await Throws<CryptographicException>(() => alice.CompleteInitiatorAsync(chat2, bad)));
            var still = await aliceStore.GetChatAsync(chat2);
            check($"agreement: ...and the chat stays Pending with its secret ({label})", still.State == LocalChatState.Pending && still.SecretBlob != null);
        }
        check("agreement: an invalid initiator value is refused for the invitee",
            await Throws<CryptographicException>(() => { ChatKeyAgreement.AcceptInvitation(Guid.NewGuid(), CipherAlgorithm.RC6, ChatConstants.DhGroupModp2048, one); return Task.CompletedTask; }));

        // x потерян
        var lost = NewChat(); lost.Role = LocalChatRole.Initiator; lost.State = LocalChatState.Pending;
        await aliceStore.AddChatAsync(lost);   // строка без защищённого x
        check("agreement: a Pending chat whose private value is lost cannot be completed", !await alice.CompleteInitiatorAsync(lost.ChatId, new DiffieHellman(DhGroup.Modp2048).GetPublicKeyBytes()));
        check("agreement: an unknown chat cannot be completed", !await alice.CompleteInitiatorAsync(Guid.NewGuid(), new DiffieHellman(DhGroup.Modp2048).GetPublicKeyBytes()));
        var closedChat = NewChat();
        var hs3 = ChatKeyAgreement.StartInitiator();
        await alice.SaveInitiatorChatAsync(closedChat, hs3);
        await aliceKeys.CloseChatAsync(closedChat.ChatId, DateTime.UtcNow, "закрыт");
        check("agreement: a closed chat cannot be completed", !await alice.CompleteInitiatorAsync(closedChat.ChatId, new DiffieHellman(DhGroup.Modp2048).GetPublicKeyBytes()));
        check("agreement: an unsupported group is refused", await Throws<NotSupportedException>(() => { ChatKeyAgreement.StartInitiator("modp9999"); return Task.CompletedTask; }));

        // повреждённый блок с x
        var damaged = NewChat();
        var hs4 = ChatKeyAgreement.StartInitiator();
        await alice.SaveInitiatorChatAsync(damaged, hs4);
        var drow = await aliceStore.GetChatAsync(damaged.ChatId);
        var swapped = new InMemoryLocalStore();
        foreach (string meta in new[] { KeyStore.MetaSalt, KeyStore.MetaIterations, KeyStore.MetaCheck })
            await swapped.SetMetaAsync(meta, await aliceStore.GetMetaAsync(meta));      // тот же профиль, тот же пароль
        drow.SecretBlob[20] ^= 1;
        await swapped.AddChatAsync(drow);
        using var keysSwapped = await KeyStore.OpenAsync(swapped, "alice-password", FastIterations);
        check("agreement: a damaged private-value block is reported, not silently used",
            await Throws<LocalStoreException>(() => new ChatKeyAgreement(swapped, keysSwapped).CompleteInitiatorAsync(damaged.ChatId, new DiffieHellman(DhGroup.Modp2048).GetPublicKeyBytes())));
    }


    private static async Task ContractChecks(Action<string, bool> check, string label,
        Func<Task<(ILocalStore Store, Func<Task<ILocalStore>> Reopen, Action Cleanup)>> make)
    {
        string t = $"[{label}] ";
        var (store, reopen, cleanup) = await make();
        try
        {
            await store.InitializeAsync();
            await store.InitializeAsync();
            check(t + "initialize can be repeated", true);

            // служебные значения
            check(t + "meta: a missing value is null", await store.GetMetaAsync("nope") == null);
            await store.SetMetaAsync("k", new byte[] { 0, 1, 0, 2 });
            check(t + "meta: a value with zero bytes round-trips", (await store.GetMetaAsync("k")).AsSpan().SequenceEqual(new byte[] { 0, 1, 0, 2 }));
            await store.SetMetaAsync("k", new byte[] { 9 });
            check(t + "meta: a value can be overwritten", (await store.GetMetaAsync("k")).AsSpan().SequenceEqual(new byte[] { 9 }));
            byte[] big = Rand(5000);
            await store.SetMetaAsync("big", big);
            check(t + "meta: a big value round-trips", (await store.GetMetaAsync("big")).AsSpan().SequenceEqual(big));

            // чаты
            var c1 = NewChat(created: new DateTime(2030, 1, 1, 10, 0, 0, DateTimeKind.Utc));
            c1.SecretBlob = Rand(120);
            c1.PeerPublicKey = Rand(256);
            check(t + "chat: added", await store.AddChatAsync(c1));
            check(t + "chat: the same id again is refused", !await store.AddChatAsync(c1.Clone()));
            LocalChat got = await store.GetChatAsync(c1.ChatId);
            check(t + "chat: every field round-trips",
                got.PeerId == c1.PeerId && got.PeerLogin == c1.PeerLogin && got.Role == c1.Role && got.Algorithm == c1.Algorithm && got.Mode == c1.Mode && got.Padding == c1.Padding
                && got.State == c1.State && got.MyPublicKey.AsSpan().SequenceEqual(c1.MyPublicKey) && got.PeerPublicKey.AsSpan().SequenceEqual(c1.PeerPublicKey)
                && got.SecretBlob.AsSpan().SequenceEqual(c1.SecretBlob) && got.KeyBlob == null && got.CreatedAtUtc == c1.CreatedAtUtc && got.ClosedAtUtc == null);
            check(t + "chat: the time comes back as UTC", got.CreatedAtUtc.Kind == DateTimeKind.Utc);
            got.PeerLogin = "changed"; got.SecretBlob[0] ^= 0xFF;
            LocalChat again = await store.GetChatAsync(c1.ChatId);
            check(t + "chat: changing a returned object does not change the stored chat", again.PeerLogin == "bob_c" && again.SecretBlob.AsSpan().SequenceEqual(c1.SecretBlob));
            c1.PeerLogin = "mutated after add";
            check(t + "chat: changing the added object afterwards does not change the stored chat", (await store.GetChatAsync(c1.ChatId)).PeerLogin == "bob_c");
            check(t + "chat: an unknown id gives null", await store.GetChatAsync(Guid.NewGuid()) == null);

            var local = NewChat(created: DateTime.SpecifyKind(new DateTime(2030, 3, 1, 12, 0, 0), DateTimeKind.Local));
            await store.AddChatAsync(local);
            check(t + "chat: a local time is stored as the same instant in UTC", (await store.GetChatAsync(local.ChatId)).CreatedAtUtc == local.CreatedAtUtc.ToUniversalTime());
            var precise = NewChat(created: new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1234567));
            await store.AddChatAsync(precise);
            check(t + "chat: time keeps 100-nanosecond precision", (await store.GetChatAsync(precise.ChatId)).CreatedAtUtc.Ticks == precise.CreatedAtUtc.Ticks);

            var early = NewChat(created: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            await store.AddChatAsync(early);
            var list = await store.GetChatsAsync();
            check(t + "chat: the list is ordered by creation time", list.Count == 4 && list.Select(c => c.ChatId).SequenceEqual(new[] { early.ChatId, precise.ChatId, c1.ChatId, local.ChatId }));
            check(t + "chat: both algorithms survive a round trip",
                (await store.GetChatAsync(early.ChatId)).Algorithm == CipherAlgorithm.RC6 &&
                await store.AddChatAsync(NewChat(id: Guid.Parse("11111111-1111-1111-1111-111111111111"), alg: CipherAlgorithm.Twofish)) &&
                (await store.GetChatAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"))).Algorithm == CipherAlgorithm.Twofish);

            foreach (CipherMode mode in Enum.GetValues<CipherMode>())
                foreach (PaddingMode pad in Enum.GetValues<PaddingMode>())
                {
                    var mc = NewChat(); mc.Mode = mode; mc.Padding = pad;
                    await store.AddChatAsync(mc);
                    var back = await store.GetChatAsync(mc.ChatId);
                    if (back.Mode != mode || back.Padding != pad) { check(t + $"chat: mode {mode} / padding {pad} round-trips", false); }
                }
            check(t + "chat: all 7 modes x 4 paddings round-trip", true);

            // активация
            byte[] keyBlob = Rand(100), peer = Rand(256);
            check(t + "activate: unknown chat", !await store.ActivateChatAsync(Guid.NewGuid(), keyBlob, peer));
            check(t + "activate: a Pending chat", await store.ActivateChatAsync(c1.ChatId, keyBlob, peer));
            got = await store.GetChatAsync(c1.ChatId);
            check(t + "activate: key stored, secret erased, peer key stored, state Active",
                got.KeyBlob.AsSpan().SequenceEqual(keyBlob) && got.SecretBlob == null && got.PeerPublicKey.AsSpan().SequenceEqual(peer) && got.State == LocalChatState.Active);
            check(t + "activate: not twice", !await store.ActivateChatAsync(c1.ChatId, Rand(100), peer) && (await store.GetChatAsync(c1.ChatId)).KeyBlob.AsSpan().SequenceEqual(keyBlob));
            var activeAlready = NewChat(role: LocalChatRole.Invitee, state: LocalChatState.Active);
            await store.AddChatAsync(activeAlready);
            check(t + "activate: a chat that is already Active is refused", !await store.ActivateChatAsync(activeAlready.ChatId, keyBlob, peer));

            // сообщения
            var m1 = NewMsg(c1.ChatId, sent: new DateTime(2030, 1, 1, 10, 0, 1, DateTimeKind.Utc), text: "первое");
            check(t + "message: added", await store.AddMessageAsync(m1));
            check(t + "message: the same id again is refused (dedupe)", !await store.AddMessageAsync(m1.Clone()));
            var gm = await store.GetMessageAsync(m1.MessageId);
            check(t + "message: text round-trips", gm.Text == "первое" && gm.ChatId == c1.ChatId && gm.Direction == MessageDirection.Sent && gm.Kind == MessageKind.Text && gm.Status == MessageStatus.Sent && gm.SentAtUtc == m1.SentAtUtc);
            check(t + "message: unset fields stay null", gm.FileName == null && gm.MimeType == null && gm.FileSize == null && gm.RelativePath == null && gm.Error == null);
            gm.Text = "changed";
            check(t + "message: changing a returned object does not change the stored one", (await store.GetMessageAsync(m1.MessageId)).Text == "первое");
            check(t + "message: an unknown id gives null", await store.GetMessageAsync(Guid.NewGuid()) == null);

            string[] texts =
            {
                "'; DROP TABLE messages; --", "\"quotes\" and 'apostrophes'", "line1\nline2\r\nline3\ttab", "😀🎉 emoji and 日本語 and العربية",
                "%_[]\\ like-wildcards", "<script>alert(1)</script>", new string('я', 100_000), "   leading and trailing   ", ""
            };
            bool allTexts = true;
            foreach (string txt in texts)
            {
                var tm = NewMsg(c1.ChatId, text: txt);
                await store.AddMessageAsync(tm);
                allTexts &= (await store.GetMessageAsync(tm.MessageId)).Text == txt;
            }
            check(t + "message: awkward texts (injection, quotes, emoji, 100 000 characters, empty) are stored verbatim", allTexts);
            check(t + "message: the table is still there after the injection text", (await store.GetMessagesAsync(c1.ChatId)).Count == 1 + texts.Length);

            var fm = new LocalMessage
            {
                MessageId = Guid.NewGuid(), ChatId = c1.ChatId, Direction = MessageDirection.Received, Kind = MessageKind.File,
                SentAtUtc = new DateTime(2030, 1, 1, 10, 0, 2, DateTimeKind.Utc), FileName = "Отчёт 2030.pdf", MimeType = "application/pdf",
                FileSize = 3_000_000_000L, RelativePath = Path.Combine("files", "c", "m_report.pdf"), Status = MessageStatus.Receiving
            };
            await store.AddMessageAsync(fm);
            var gf = await store.GetMessageAsync(fm.MessageId);
            check(t + "message: file fields round-trip, including a size above 2 GiB",
                gf.Kind == MessageKind.File && gf.Direction == MessageDirection.Received && gf.FileName == fm.FileName && gf.MimeType == fm.MimeType && gf.FileSize == 3_000_000_000L && gf.RelativePath == fm.RelativePath && gf.Text == null);

            fm.Status = MessageStatus.Received; fm.Text = null; fm.FileSize = 12; fm.Error = null;
            check(t + "message: update", await store.UpdateMessageAsync(fm));
            gf = await store.GetMessageAsync(fm.MessageId);
            check(t + "message: update changes status and size", gf.Status == MessageStatus.Received && gf.FileSize == 12);
            check(t + "message: update cannot change the chat or direction", (await store.GetMessageAsync(fm.MessageId)).ChatId == c1.ChatId && gf.Direction == MessageDirection.Received);
            check(t + "message: update of an unknown message", !await store.UpdateMessageAsync(NewMsg(c1.ChatId)));

            // порядок
            var cOrder = NewChat(); await store.AddChatAsync(cOrder);
            DateTime baseTime = new(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var o3 = NewMsg(cOrder.ChatId, sent: baseTime.AddSeconds(3), text: "3");
            var o1 = NewMsg(cOrder.ChatId, sent: baseTime.AddSeconds(1), text: "1");
            var o2a = NewMsg(cOrder.ChatId, sent: baseTime.AddSeconds(2), text: "2a");
            var o2b = NewMsg(cOrder.ChatId, sent: baseTime.AddSeconds(2), text: "2b");
            foreach (var m in new[] { o3, o1, o2a, o2b }) await store.AddMessageAsync(m);
            check(t + "messages: ordered by time, equal times in insertion order",
                (await store.GetMessagesAsync(cOrder.ChatId)).Select(m => m.Text).SequenceEqual(new[] { "1", "2a", "2b", "3" }));
            check(t + "messages: another chat has none of them", (await store.GetMessagesAsync(Guid.NewGuid())).Count == 0);

            // по состоянию, массовая пометка
            var cSt = NewChat(); await store.AddChatAsync(cSt);
            var st = new Dictionary<MessageStatus, LocalMessage>();
            foreach (MessageStatus s in Enum.GetValues<MessageStatus>()) { st[s] = NewMsg(cSt.ChatId, s); await store.AddMessageAsync(st[s]); }
            var byStatus = await store.GetMessagesByStatusAsync(new[] { MessageStatus.Receiving, MessageStatus.Decrypting });
            check(t + "by status: only the requested states", byStatus.Where(m => m.ChatId == cSt.ChatId).Select(m => m.Status).OrderBy(s => s).SequenceEqual(new[] { MessageStatus.Receiving, MessageStatus.Decrypting }));
            check(t + "by status: an empty request gives an empty list", (await store.GetMessagesByStatusAsync(Array.Empty<MessageStatus>())).Count == 0);
            int marked = await store.MarkMessagesAsync(new[] { MessageStatus.Sending }, MessageStatus.Failed, "прервано перезапуском");
            check(t + "mark: Sending became Failed with the reason",
                marked >= 1 && (await store.GetMessageAsync(st[MessageStatus.Sending].MessageId)).Status == MessageStatus.Failed && (await store.GetMessageAsync(st[MessageStatus.Sending].MessageId)).Error == "прервано перезапуском");
            check(t + "mark: other states are untouched", (await store.GetMessageAsync(st[MessageStatus.Sent].MessageId)).Status == MessageStatus.Sent && (await store.GetMessageAsync(st[MessageStatus.Receiving].MessageId)).Status == MessageStatus.Receiving);
            check(t + "mark: an empty set does nothing", await store.MarkMessagesAsync(Array.Empty<MessageStatus>(), MessageStatus.Failed, "x") == 0);

            // закрытие и удаление
            check(t + "close: unknown chat", await store.CloseChatAsync(Guid.NewGuid(), DateTime.UtcNow, "x") == 0);
            int failed = await store.CloseChatAsync(cSt.ChatId, new DateTime(2032, 1, 1, 0, 0, 0, DateTimeKind.Utc), "закрыт");
            check(t + "close: failed exactly the unfinished messages (Receiving and Decrypting, Sending was already failed)", failed == 2);
            check(t + "close: the chat is Closed", (await store.GetChatAsync(cSt.ChatId)).State == LocalChatState.Closed);

            check(t + "delete: the chat is removed", await store.DeleteChatAsync(cSt.ChatId));
            check(t + "delete: its messages are removed too", (await store.GetMessagesAsync(cSt.ChatId)).Count == 0 && await store.GetMessageAsync(st[MessageStatus.Sent].MessageId) == null);
            check(t + "delete: other chats keep their messages", (await store.GetMessagesAsync(cOrder.ChatId)).Count == 4);
            check(t + "delete: a second delete reports false", !await store.DeleteChatAsync(cSt.ChatId));
            check(t + "delete: the chat is gone from the list", (await store.GetChatsAsync()).All(c => c.ChatId != cSt.ChatId));

            // отмена
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                check(t + "cancel: a cancelled token stops a read", await Throws<OperationCanceledException>(() => store.GetChatsAsync(cts.Token)));
                check(t + "cancel: a cancelled token stops a write", await Throws<OperationCanceledException>(() => store.AddMessageAsync(NewMsg(c1.ChatId), cts.Token)));
            }
            check(t + "cancel: nothing was written by the cancelled calls", (await store.GetMessagesAsync(c1.ChatId)).Count == 1 + texts.Length + 1);

            // нет лишних исключений на null
            check(t + "null arguments are refused", await Throws<ArgumentNullException>(() => store.AddChatAsync(null)) && await Throws<ArgumentNullException>(() => store.AddMessageAsync(null)));

            // параллельная работа
            var cPar = NewChat(); await store.AddChatAsync(cPar);
            var ids = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid()).ToList();
            await Task.WhenAll(ids.Select((id, i) => Task.Run(async () =>
            {
                var m = NewMsg(cPar.ChatId, MessageStatus.Sending, text: "n" + i); m.MessageId = id;
                await store.AddMessageAsync(m);
                m.Status = MessageStatus.Sent;
                await store.UpdateMessageAsync(m);
            })));
            var parallel = await store.GetMessagesAsync(cPar.ChatId);
            check(t + "parallel: 60 concurrent adds and updates all arrive (no 'database is locked')", parallel.Count == 60 && parallel.All(m => m.Status == MessageStatus.Sent));
            check(t + "parallel: no duplicates", parallel.Select(m => m.MessageId).Distinct().Count() == 60);
            int dupWins = 0;
            var dup = NewMsg(cPar.ChatId);
            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () => { if (await store.AddMessageAsync(dup.Clone())) Interlocked.Increment(ref dupWins); })));
            check(t + "parallel: the same message added by 20 tasks is stored exactly once", dupWins == 1);

            // сохранность между открытиями
            if (reopen != null)
            {
                ILocalStore second = await reopen();
                await second.InitializeAsync();
                check(t + "persistence: chats survive reopening", (await second.GetChatsAsync()).Count == (await store.GetChatsAsync()).Count);
                check(t + "persistence: messages survive reopening", (await second.GetMessagesAsync(cOrder.ChatId)).Select(m => m.Text).SequenceEqual(new[] { "1", "2a", "2b", "3" }));
                check(t + "persistence: the key block survives", (await second.GetChatAsync(c1.ChatId)).KeyBlob.AsSpan().SequenceEqual(keyBlob));
                check(t + "persistence: meta survives", (await second.GetMetaAsync("k")).AsSpan().SequenceEqual(new byte[] { 9 }));
            }
        }
        finally { cleanup(); }
    }

    private static async Task SqliteChecks(Action<string, bool> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "mcp-sqlite-" + Guid.NewGuid().ToString("N"), "вложенная папка");
        string file = Path.Combine(dir, "local.db");
        try
        {
            var db = new LocalDb(file);
            await db.InitializeAsync();
            check("sqlite: initialize creates the folders and the file", File.Exists(file));
            check("sqlite: the schema version is recorded", await db.GetSchemaVersionAsync() == 1);

            await db.SetSchemaVersionForTestingAsync(99);
            check("sqlite: a database made by a newer program is refused", await Throws<LocalStoreException>(() => new LocalDb(file).InitializeAsync()));
            await db.SetSchemaVersionForTestingAsync(1);
            await new LocalDb(file).InitializeAsync();
            check("sqlite: ...and accepted again with the right version", true);

            // полный путь: профиль, пароль, ключи, перезапуск
            Guid user = Guid.NewGuid();
            var paths = new UserDataPaths(Path.Combine(Path.GetTempPath(), "mcp-user-" + Guid.NewGuid().ToString("N")), user);
            try
            {
                paths.EnsureCreated();
                var real = new LocalDb(paths.DbPath);
                using var keys = await KeyStore.OpenAsync(real, "парольчик", FastIterations);
                var agreement = new ChatKeyAgreement(real, keys);
                var hs = ChatKeyAgreement.StartInitiator();
                Guid chatId = Guid.NewGuid();
                await agreement.SaveInitiatorChatAsync(NewChat(chatId), hs);
                var inv = ChatKeyAgreement.AcceptInvitation(chatId, CipherAlgorithm.RC6, ChatConstants.DhGroupModp2048, (await real.GetChatAsync(chatId)).MyPublicKey);
                byte[] bobKey = (byte[])inv.ChatKey.Clone();

                using var keys2 = await KeyStore.OpenAsync(new LocalDb(paths.DbPath), "парольчик", 5);   // «перезапуск»
                var completed = await new ChatKeyAgreement(new LocalDb(paths.DbPath), keys2).CompleteInitiatorAsync(chatId, inv.PublicKey);
                check("sqlite: the whole key exchange works on a real file, across a restart", completed && (await keys2.LoadChatKeyAsync(chatId)).AsSpan().SequenceEqual(bobKey));
                check("sqlite: a wrong password cannot open the real file", await Throws<WrongLocalPasswordException>(async () => { (await KeyStore.OpenAsync(new LocalDb(paths.DbPath), "не тот", FastIterations)).Dispose(); }));

                // сырые байты файла не содержат ключа
                byte[] fileBytes = await ReadAllSharedAsync(paths.DbPath);
                string walPath = paths.DbPath + "-wal";
                byte[] walBytes = File.Exists(walPath) ? await ReadAllSharedAsync(walPath) : Array.Empty<byte>();
                check("sqlite: the chat key does not appear in the database file in clear", fileBytes.AsSpan().IndexOf(bobKey) < 0 && walBytes.AsSpan().IndexOf(bobKey) < 0);
            }
            finally { try { Directory.Delete(paths.UserDir, true); } catch { } }
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(dir)!, true); } catch { }
        }
    }

    private static async Task<byte[]> ReadAllSharedAsync(string path)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms);
        return ms.ToArray();
    }
}
