using System.Globalization;
using System.Text;

namespace MyCryptoProject.ClientLogic.Storage
{
    public sealed class UserDataPaths
    {
        public const int MaxFileNameLength = 100;

        public string UserDir { get; }
        public string DbPath { get; }
        public string FilesRoot { get; }
        public string IncomingRoot { get; }
        public string TempRoot { get; }

        public UserDataPaths(string rootDir, Guid userId)
        {
            if (string.IsNullOrWhiteSpace(rootDir)) throw new ArgumentException("Корневая папка не задана.", nameof(rootDir));
            if (userId == Guid.Empty) throw new ArgumentException("Идентификатор пользователя не задан.", nameof(userId));
            UserDir = Path.GetFullPath(Path.Combine(rootDir, userId.ToString("D")));
            DbPath = Path.Combine(UserDir, "local.db");
            FilesRoot = Path.Combine(UserDir, "files");
            IncomingRoot = Path.Combine(UserDir, "incoming");
            TempRoot = Path.Combine(UserDir, "tmp");
        }

        // %LOCALAPPDATA%\MyCryptoChat: стандартное место для данных приложения текущего пользователя Windows
        public static string DefaultRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyCryptoChat");

        public string FilesDir(Guid chatId) => Path.Combine(FilesRoot, chatId.ToString("D"));
        public string IncomingDir(Guid chatId) => Path.Combine(IncomingRoot, chatId.ToString("D"));


        public void EnsureCreated()
        {
            Directory.CreateDirectory(UserDir);
            Directory.CreateDirectory(FilesRoot);
            Directory.CreateDirectory(IncomingRoot);
            Directory.CreateDirectory(TempRoot);
        }

        public string FilePath(Guid chatId, Guid messageId, string fileName) =>
            Path.Combine(FilesDir(chatId), messageId.ToString("D") + "_" + SafeFileName(fileName));

        public string ToRelative(string absolutePath)
        {
            string full = Path.GetFullPath(absolutePath);
            if (!IsInsideUserDir(full)) throw new ArgumentException("Путь вне папки пользователя.", nameof(absolutePath));
            return Path.GetRelativePath(UserDir, full);
        }


        public string ToAbsolute(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) throw new ArgumentException("Путь пуст.", nameof(relativePath));
            if (Path.IsPathRooted(relativePath)) throw new ArgumentException("Ожидался относительный путь.", nameof(relativePath));
            string full = Path.GetFullPath(Path.Combine(UserDir, relativePath));
            if (!IsInsideUserDir(full)) throw new ArgumentException("Путь выходит за папку пользователя.", nameof(relativePath));
            return full;
        }

        private bool IsInsideUserDir(string fullPath)
        {
            string prefix = UserDir.EndsWith(Path.DirectorySeparatorChar) ? UserDir : UserDir + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        private static readonly HashSet<char> BadChars = new("<>:\"/\\|?*");
        private static readonly string[] Reserved =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };


        public static string SafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "file";

            int cut = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
            if (cut >= 0) name = name.Substring(cut + 1);

            var sb = new StringBuilder(name.Length);
            foreach (char ch in name)
            {
                if (BadChars.Contains(ch)) continue;
                UnicodeCategory cat = char.GetUnicodeCategory(ch);
                if (cat == UnicodeCategory.Control || cat == UnicodeCategory.Format) continue;
                sb.Append(ch);
            }

            string s = sb.ToString().Trim().TrimEnd('.', ' ');
            if (s.Length == 0 || s.Trim('.').Length == 0) return "file";

            string ext = Path.GetExtension(s);
            string stem = ext.Length > 0 ? s.Substring(0, s.Length - ext.Length) : s;
            if (stem.Length == 0) { stem = "file"; }
            if (Array.Exists(Reserved, r => string.Equals(r, stem, StringComparison.OrdinalIgnoreCase))) stem = "_" + stem;

            if (ext.Length > 20) ext = ext.Substring(0, 20);
            int room = Math.Max(1, MaxFileNameLength - ext.Length);
            if (stem.Length > room)
            {
                stem = stem.Substring(0, room);
                if (char.IsHighSurrogate(stem[^1])) stem = stem.Substring(0, stem.Length - 1);
            }
            stem = stem.TrimEnd('.', ' ');
            if (stem.Length == 0) stem = "file";
            return stem + ext;
        }
    }
}
