namespace MyCryptoProject.ClientLogic.Storage
{
    internal static class LocalDbSql
    {
        public const int SchemaVersion = 1;

        public const string CreateSchema = @"
CREATE TABLE IF NOT EXISTS meta (
    name  TEXT PRIMARY KEY,
    value BLOB NOT NULL
);
CREATE TABLE IF NOT EXISTS chats (
    chatId        TEXT PRIMARY KEY,
    peerId        TEXT NOT NULL,
    peerLogin     TEXT NOT NULL,
    role          INTEGER NOT NULL,
    algorithm     TEXT NOT NULL,
    mode          TEXT NOT NULL,
    padding       TEXT NOT NULL,
    state         INTEGER NOT NULL,
    myPublicKey   BLOB,
    peerPublicKey BLOB,
    secretBlob    BLOB,
    keyBlob       BLOB,
    createdAtUtc  TEXT NOT NULL,
    closedAtUtc   TEXT
);
CREATE TABLE IF NOT EXISTS messages (
    messageId    TEXT PRIMARY KEY,
    chatId       TEXT NOT NULL,
    direction    INTEGER NOT NULL,
    kind         INTEGER NOT NULL,
    sentAtUtc    TEXT NOT NULL,
    text         TEXT,
    fileName     TEXT,
    mimeType     TEXT,
    fileSize     INTEGER,
    relativePath TEXT,
    status       INTEGER NOT NULL,
    error        TEXT
);
CREATE INDEX IF NOT EXISTS ix_messages_chat   ON messages (chatId, sentAtUtc);
CREATE INDEX IF NOT EXISTS ix_messages_status ON messages (status);";

        public const string EnableWal = "PRAGMA journal_mode=WAL;";
        public const string GetVersion = "PRAGMA user_version;";
        public const string SetVersion = "PRAGMA user_version = 1;";   // PRAGMA не принимает параметры; число константа

        public const string GetMeta = "SELECT value FROM meta WHERE name = @name;";
        public const string SetMeta = "INSERT INTO meta (name, value) VALUES (@name, @value) ON CONFLICT(name) DO UPDATE SET value = excluded.value;";

        public const string ChatColumns =
            "chatId, peerId, peerLogin, role, algorithm, mode, padding, state, myPublicKey, peerPublicKey, secretBlob, keyBlob, createdAtUtc, closedAtUtc";

        public const string AddChat =
            "INSERT OR IGNORE INTO chats (" + ChatColumns + ") VALUES " +
            "(@chatId, @peerId, @peerLogin, @role, @algorithm, @mode, @padding, @state, @myPublicKey, @peerPublicKey, @secretBlob, @keyBlob, @createdAtUtc, @closedAtUtc);";
        public const string GetChat = "SELECT " + ChatColumns + " FROM chats WHERE chatId = @chatId;";
        public const string GetChats = "SELECT " + ChatColumns + " FROM chats ORDER BY createdAtUtc, rowid;";

        // Только Pending -> Active; ключ записывается, закрытое значение стирается
        public const string ActivateChat =
            "UPDATE chats SET keyBlob = @keyBlob, secretBlob = NULL, peerPublicKey = @peerPublicKey, state = 2 " +
            "WHERE chatId = @chatId AND state = 1;";

        // Закрытие: первая команда закрывает чат и стирает секреты, вторая переводит незавершённые сообщения в Failed (1, 4, 5 = Sending, Receiving, Decrypting)
        public const string CloseChat =
            "UPDATE chats SET state = 3, closedAtUtc = COALESCE(closedAtUtc, @closedAtUtc), secretBlob = NULL, keyBlob = NULL WHERE chatId = @chatId;";
        public const string FailUnfinishedOfChat =
            "UPDATE messages SET status = 3, error = @error WHERE chatId = @chatId AND status IN (1, 4, 5);";

        public const string DeleteChatMessages = "DELETE FROM messages WHERE chatId = @chatId;";
        public const string DeleteChat = "DELETE FROM chats WHERE chatId = @chatId;";

        public const string MessageColumns =
            "messageId, chatId, direction, kind, sentAtUtc, text, fileName, mimeType, fileSize, relativePath, status, error";

        public const string AddMessage =
            "INSERT OR IGNORE INTO messages (" + MessageColumns + ") VALUES " +
            "(@messageId, @chatId, @direction, @kind, @sentAtUtc, @text, @fileName, @mimeType, @fileSize, @relativePath, @status, @error);";
        public const string GetMessage = "SELECT " + MessageColumns + " FROM messages WHERE messageId = @messageId;";
        public const string GetMessages = "SELECT " + MessageColumns + " FROM messages WHERE chatId = @chatId ORDER BY sentAtUtc, rowid;";
        // Список состояний подставляется числами из перечисления
        public const string GetMessagesByStatusPrefix = "SELECT " + MessageColumns + " FROM messages WHERE status IN (";
        public const string GetMessagesByStatusSuffix = ") ORDER BY sentAtUtc, rowid;";

        public const string UpdateMessage =
            "UPDATE messages SET kind = @kind, sentAtUtc = @sentAtUtc, text = @text, fileName = @fileName, mimeType = @mimeType, " +
            "fileSize = @fileSize, relativePath = @relativePath, status = @status, error = @error WHERE messageId = @messageId;";

        public const string MarkMessagesPrefix = "UPDATE messages SET status = @to, error = @error WHERE status IN (";
        public const string MarkMessagesSuffix = ");";
    }
}
