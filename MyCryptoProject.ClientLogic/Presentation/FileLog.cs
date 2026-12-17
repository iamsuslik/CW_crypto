using System.Text;

namespace MyCryptoProject.ClientLogic.Presentation
{
    public sealed class FileLog
    {
        private readonly string _path;
        private readonly long _maxBytes;
        private readonly object _lock = new();

        public FileLog(string path, long maxBytes = 1024 * 1024)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Путь к журналу не задан.", nameof(path));
            if (maxBytes < 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            _path = path;
            _maxBytes = maxBytes;
        }

        public string Path => _path;

        public void Info(string message) => Write("INFO", message, null);
        public void Error(string message, Exception ex = null) => Write("ERROR", message, ex);

        public void Write(string level, string message, Exception ex)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'")).Append(' ').Append(level).Append(' ').Append(message);
                if (ex != null) sb.AppendLine().Append(ex.GetType().Name).Append(": ").Append(ex.Message).AppendLine().Append(ex.StackTrace);
                sb.AppendLine();
                lock (_lock)
                {
                    string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var info = new FileInfo(_path);
                    if (info.Exists && info.Length > _maxBytes)
                    {
                        string old = _path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(_path, old);
                    }
                    File.AppendAllText(_path, sb.ToString(), Encoding.UTF8);
                }
            }
            catch
            {
                
            }
        }
    }
}
