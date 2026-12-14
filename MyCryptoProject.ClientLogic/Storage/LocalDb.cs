using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using MyCryptoProject.Core.Algorithms;
using MyCryptoProject.Core.Enums;
using MyCryptoProject.Core.Messaging;
using CipherMode = MyCryptoProject.Core.Enums.CipherMode;
using PaddingMode = MyCryptoProject.Core.Enums.PaddingMode;

namespace MyCryptoProject.ClientLogic.Storage
{
    public sealed class LocalDb : ILocalStore
    {
        private readonly string _dbPath;
        private readonly string _connectionString;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public LocalDb(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath)) throw new ArgumentException("Путь к базе не задан.", nameof(dbPath));
            _dbPath = Path.GetFullPath(dbPath);
            _connectionString = new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString();
        }


        private async Task<DbConnection> OpenAsync(CancellationToken ct)
        {
            var c = new SqliteConnection(_connectionString);
            try { await c.OpenAsync(ct).ConfigureAwait(false); return c; }
            catch { c.Dispose(); throw; }
        }

        private static DbCommand Cmd(DbConnection conn, DbTransaction tx, string sql, params (string Name, object Value)[] args)
        {
            DbCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = tx;
            foreach (var (name, value) in args)
            {
                DbParameter p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }
            return cmd;
        }

        private async Task<T> WriteAsync<T>(Func<DbConnection, DbTransaction, Task<T>> body, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using DbConnection conn = await OpenAsync(ct).ConfigureAwait(false);
                await using DbTransaction tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                T result = await body(conn, tx).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
            finally { _writeLock.Release(); }
        }

        private async Task<List<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct, params (string, object)[] args)
        {
            ct.ThrowIfCancellationRequested();
            await using DbConnection conn = await OpenAsync(ct).ConfigureAwait(false);
            await using DbCommand cmd = Cmd(conn, null, sql, args);
            await using DbDataReader r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var list = new List<T>();
            while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(map(r));
            return list;
        }


        private static string Db(Guid g) => g.ToString("D");
        private static object Db(byte[] b) => b == null || b.Length == 0 ? null : b;
        private static object Db(string s) => s;
        private static object Db(DateTime t) => LocalTime.ToDb(t);
        private static object Db(DateTime? t) => t.HasValue ? LocalTime.ToDb(t.Value) : null;
        private static object Db(long? v) => v.HasValue ? v.Value : null;

        private static string Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        private static byte[] Bytes(DbDataReader r, int i) => r.IsDBNull(i) ? null : (byte[])r.GetValue(i);

        private static LocalChat ReadChat(DbDataReader r) => new()
        {
            ChatId = Guid.Parse(r.GetString(0)),
            PeerId = Guid.Parse(r.GetString(1)),
            PeerLogin = r.GetString(2),
            Role = (LocalChatRole)r.GetInt64(3),
            Algorithm = CipherFactory.Parse(r.GetString(4)),
            Mode = Enum.Parse<CipherMode>(r.GetString(5)),
            Padding = Enum.Parse<PaddingMode>(r.GetString(6)),
            State = (LocalChatState)r.GetInt64(7),
            MyPublicKey = Bytes(r, 8),
            PeerPublicKey = Bytes(r, 9),
            SecretBlob = Bytes(r, 10),
            KeyBlob = Bytes(r, 11),
            CreatedAtUtc = LocalTime.FromDb(r.GetString(12)),
            ClosedAtUtc = r.IsDBNull(13) ? null : LocalTime.FromDb(r.GetString(13))
        };

        private static LocalMessage ReadMessage(DbDataReader r) => new()
        {
            MessageId = Guid.Parse(r.GetString(0)),
            ChatId = Guid.Parse(r.GetString(1)),
            Direction = (MessageDirection)r.GetInt64(2),
            Kind = (MessageKind)r.GetInt64(3),
            SentAtUtc = LocalTime.FromDb(r.GetString(4)),
            Text = Str(r, 5),
            FileName = Str(r, 6),
            MimeType = Str(r, 7),
            FileSize = r.IsDBNull(8) ? null : r.GetInt64(8),
            RelativePath = Str(r, 9),
            Status = (MessageStatus)r.GetInt64(10),
            Error = Str(r, 11)
        };

        private static string StatusList(IReadOnlyCollection<MessageStatus> statuses) =>
            string.Join(",", statuses.Select(s => ((int)s).ToString(CultureInfo.InvariantCulture)));



        public async Task InitializeAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            string dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            await WriteAsync<bool>(async (conn, tx) =>
            {
                long version;
                await using (DbCommand get = Cmd(conn, tx, LocalDbSql.GetVersion))
                    version = Convert.ToInt64(await get.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);

                if (version > LocalDbSql.SchemaVersion)
                    throw new LocalStoreException($"Локальная база создана более новой версией программы (схема {version}, поддерживается {LocalDbSql.SchemaVersion}).");

                await using (DbCommand create = Cmd(conn, tx, LocalDbSql.CreateSchema))
                    await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (version == 0)
                    await using (DbCommand set = Cmd(conn, tx, LocalDbSql.SetVersion))
                        await set.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);


            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using DbConnection conn = await OpenAsync(ct).ConfigureAwait(false);
                await using DbCommand wal = Cmd(conn, null, LocalDbSql.EnableWal);
                await wal.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }


        public async Task<long> GetSchemaVersionAsync(CancellationToken ct = default)
        {
            await using DbConnection conn = await OpenAsync(ct).ConfigureAwait(false);
            await using DbCommand cmd = Cmd(conn, null, LocalDbSql.GetVersion);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }


        public async Task SetSchemaVersionForTestingAsync(int version, CancellationToken ct = default)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using DbConnection conn = await OpenAsync(ct).ConfigureAwait(false);
                await using DbCommand cmd = Cmd(conn, null, "PRAGMA user_version = " + version.ToString(CultureInfo.InvariantCulture) + ";");
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }



        public async Task<byte[]> GetMetaAsync(string name, CancellationToken ct = default)
        {
            var rows = await QueryAsync(LocalDbSql.GetMeta, r => (byte[])r.GetValue(0), ct, ("@name", name)).ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }

        public Task SetMetaAsync(string name, byte[] value, CancellationToken ct = default)
        {
            if (value == null || value.Length == 0) throw new ArgumentException("Значение пусто.", nameof(value));
            return WriteAsync(async (conn, tx) =>
            {
                await using DbCommand cmd = Cmd(conn, tx, LocalDbSql.SetMeta, ("@name", name), ("@value", value));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return true;
            }, ct);
        }



        public Task<bool> AddChatAsync(LocalChat chat, CancellationToken ct = default)
        {
            if (chat == null) throw new ArgumentNullException(nameof(chat));
            return WriteAsync(async (conn, tx) =>
            {
                await using DbCommand cmd = Cmd(conn, tx, LocalDbSql.AddChat,
                    ("@chatId", Db(chat.ChatId)), ("@peerId", Db(chat.PeerId)), ("@peerLogin", chat.PeerLogin),
                    ("@role", (long)chat.Role), ("@algorithm", CipherFactory.ToName(chat.Algorithm)),
                    ("@mode", chat.Mode.ToString()), ("@padding", chat.Padding.ToString()), ("@state", (long)chat.State),
                    ("@myPublicKey", Db(chat.MyPublicKey)), ("@peerPublicKey", Db(chat.PeerPublicKey)),
                    ("@secretBlob", Db(chat.SecretBlob)), ("@keyBlob", Db(chat.KeyBlob)),
                    ("@createdAtUtc", Db(chat.CreatedAtUtc)), ("@closedAtUtc", Db(chat.ClosedAtUtc)));
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            }, ct);
        }

        public async Task<LocalChat> GetChatAsync(Guid chatId, CancellationToken ct = default)
        {
            var rows = await QueryAsync(LocalDbSql.GetChat, ReadChat, ct, ("@chatId", Db(chatId))).ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }

        public async Task<IReadOnlyList<LocalChat>> GetChatsAsync(CancellationToken ct = default) =>
            await QueryAsync(LocalDbSql.GetChats, ReadChat, ct).ConfigureAwait(false);

        public Task<bool> ActivateChatAsync(Guid chatId, byte[] keyBlob, byte[] peerPublicKey, CancellationToken ct = default)
        {
            if (keyBlob == null || keyBlob.Length == 0) throw new ArgumentException("Ключ пуст.", nameof(keyBlob));
            return WriteAsync(async (conn, tx) =>
            {
                await using DbCommand cmd = Cmd(conn, tx, LocalDbSql.ActivateChat,
                    ("@chatId", Db(chatId)), ("@keyBlob", keyBlob), ("@peerPublicKey", Db(peerPublicKey)));
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            }, ct);
        }

        public Task<int> CloseChatAsync(Guid chatId, DateTime closedAtUtc, string reason, CancellationToken ct = default) =>
            WriteAsync(async (conn, tx) =>
            {
                await using (DbCommand close = Cmd(conn, tx, LocalDbSql.CloseChat, ("@chatId", Db(chatId)), ("@closedAtUtc", Db(closedAtUtc))))
                    if (await close.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0) return 0;   // чата нет

                await using DbCommand fail = Cmd(conn, tx, LocalDbSql.FailUnfinishedOfChat, ("@chatId", Db(chatId)), ("@error", reason));
                return await fail.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, ct);

        public Task<bool> DeleteChatAsync(Guid chatId, CancellationToken ct = default) =>
            WriteAsync(async (conn, tx) =>
            {
                await using (DbCommand msgs = Cmd(conn, tx, LocalDbSql.DeleteChatMessages, ("@chatId", Db(chatId))))
                    await msgs.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await using DbCommand chat = Cmd(conn, tx, LocalDbSql.DeleteChat, ("@chatId", Db(chatId)));
                return await chat.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            }, ct);



        public Task<bool> AddMessageAsync(LocalMessage m, CancellationToken ct = default)
        {
            if (m == null) throw new ArgumentNullException(nameof(m));
            return WriteAsync(async (conn, tx) =>
            {
                await using DbCommand cmd = Cmd(conn, tx, LocalDbSql.AddMessage,
                    ("@messageId", Db(m.MessageId)), ("@chatId", Db(m.ChatId)), ("@direction", (long)m.Direction), ("@kind", (long)m.Kind),
                    ("@sentAtUtc", Db(m.SentAtUtc)), ("@text", Db(m.Text)), ("@fileName", Db(m.FileName)), ("@mimeType", Db(m.MimeType)),
                    ("@fileSize", Db(m.FileSize)), ("@relativePath", Db(m.RelativePath)), ("@status", (long)m.Status), ("@error", Db(m.Error)));
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            }, ct);
        }

        public async Task<LocalMessage> GetMessageAsync(Guid messageId, CancellationToken ct = default)
        {
            var rows = await QueryAsync(LocalDbSql.GetMessage, ReadMessage, ct, ("@messageId", Db(messageId))).ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }

        public async Task<IReadOnlyList<LocalMessage>> GetMessagesAsync(Guid chatId, CancellationToken ct = default) =>
            await QueryAsync(LocalDbSql.GetMessages, ReadMessage, ct, ("@chatId", Db(chatId))).ConfigureAwait(false);

        public async Task<IReadOnlyList<LocalMessage>> GetMessagesByStatusAsync(IReadOnlyCollection<MessageStatus> statuses, CancellationToken ct = default)
        {
            if (statuses == null || statuses.Count == 0) return Array.Empty<LocalMessage>();
            string sql = LocalDbSql.GetMessagesByStatusPrefix + StatusList(statuses) + LocalDbSql.GetMessagesByStatusSuffix;
            return await QueryAsync(sql, ReadMessage, ct).ConfigureAwait(false);
        }

        public Task<bool> UpdateMessageAsync(LocalMessage m, CancellationToken ct = default)
        {
            if (m == null) throw new ArgumentNullException(nameof(m));
            return WriteAsync(async (conn, tx) =>
            {
                await using DbCommand cmd = Cmd(conn, tx, LocalDbSql.UpdateMessage,
                    ("@messageId", Db(m.MessageId)), ("@kind", (long)m.Kind), ("@sentAtUtc", Db(m.SentAtUtc)),
                    ("@text", Db(m.Text)), ("@fileName", Db(m.FileName)), ("@mimeType", Db(m.MimeType)),
                    ("@fileSize", Db(m.FileSize)), ("@relativePath", Db(m.RelativePath)), ("@status", (long)m.Status), ("@error", Db(m.Error)));
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            }, ct);
        }

        public Task<int> MarkMessagesAsync(IReadOnlyCollection<MessageStatus> from, MessageStatus to, string error, CancellationToken ct = default)
        {
            if (from == null || from.Count == 0) return Task.FromResult(0);
            string sql = LocalDbSql.MarkMessagesPrefix + StatusList(from) + LocalDbSql.MarkMessagesSuffix;
            return WriteAsync(async (conn, tx) =>
            {
                await using DbCommand cmd = Cmd(conn, tx, sql, ("@to", (long)to), ("@error", Db(error)));
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, ct);
        }
    }
}
