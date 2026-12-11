using System;
using System.Collections.Generic;
using System.IO;

namespace MyCryptoProject.Core.Messaging
{
    public enum AddStatus
    {
        Accepted,
        Duplicate,
        Complete
    }

    public readonly struct AddResult
    {
        public AddStatus Status { get; }
        public AssembledMessage Message { get; }
        public int Received { get; }
        public int Total { get; }

        public AddResult(AddStatus status, AssembledMessage message, int received, int total)
        {
            Status = status; Message = message; Received = received; Total = total;
        }
    }

    public sealed class FragmentAssembler
    {
        private const string MetaName = "meta.bin";
        private static readonly byte[] MetaMagic = { (byte)'F', (byte)'R', (byte)'G', 1 };

        private sealed class State
        {
            public Guid Id;
            public int Total;
            public CipherParams Params;
            public string Directory;
            public bool[] Got;
            public int Count;
            public DateTime LastUtc;
        }

        private readonly object _lock = new object();
        private readonly string _root;
        private readonly FragmentationOptions _opt;
        private readonly TimeProvider _time;
        private readonly Dictionary<Guid, State> _incomplete = new Dictionary<Guid, State>();
        private readonly HashSet<Guid> _closed = new HashSet<Guid>();
        private readonly Queue<Guid> _closedOrder = new Queue<Guid>();

        public FragmentAssembler(string rootDirectory, FragmentationOptions options = null, TimeProvider timeProvider = null)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory)) throw new ArgumentException("Не задан каталог.", nameof(rootDirectory));
            _opt = options ?? new FragmentationOptions();
            _opt.Validate();
            _time = timeProvider ?? TimeProvider.System;
            _root = Path.GetFullPath(rootDirectory);
            Directory.CreateDirectory(_root);
        }

        public int IncompleteCount { get { lock (_lock) return _incomplete.Count; } }


        public IReadOnlyList<AssembledMessage> Recover()
        {
            var result = new List<AssembledMessage>();
            lock (_lock)
            {
                foreach (string dir in Directory.GetDirectories(_root))
                {
                    if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out Guid id)) continue;
                    if (_incomplete.ContainsKey(id) || _closed.Contains(id)) continue;
                    try
                    {
                        State st = ReadState(id, dir);
                        if (st.Count == st.Total)
                        {
                            Close(id);
                            result.Add(BuildAssembled(st));
                        }
                        else _incomplete[id] = st;
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
                    {
                        TryDeleteDirectory(dir);
                    }
                }
            }
            return result;
        }


        public AddResult Add(Fragment fragment)
        {
            if (fragment == null) throw new ArgumentNullException(nameof(fragment));
            Validate(fragment);

            lock (_lock)
            {
                DateTime now = _time.GetUtcNow().UtcDateTime;
                PurgeExpiredLocked(now);

                if (_closed.Contains(fragment.MessageId))
                    return new AddResult(AddStatus.Duplicate, null, fragment.Total, fragment.Total);

                bool created = false;
                if (!_incomplete.TryGetValue(fragment.MessageId, out State st))
                {
                    if (_incomplete.Count >= _opt.MaxIncompleteMessages)
                        throw new MessageFormatException("Слишком много незавершённых сообщений.");
                    st = CreateState(fragment, now);
                    created = true;
                }
                else
                {
                    if (st.Total != fragment.Total)
                        throw new MessageFormatException("Число фрагментов противоречит ранее полученному.");
                    if (!st.Params.SameAs(fragment.Params))
                        throw new MessageFormatException("Параметры шифрования противоречат ранее полученным.");
                }

                if (st.Got[fragment.Index])
                {
                    st.LastUtc = now;
                    return new AddResult(AddStatus.Duplicate, null, st.Count, st.Total);
                }

                try
                {
                    WritePart(st, fragment.Index, fragment.Payload);
                }
                catch
                {
                    if (created) TryDeleteDirectory(st.Directory);
                    throw;
                }

                if (created) _incomplete[fragment.MessageId] = st;
                st.Got[fragment.Index] = true;
                st.Count++;
                st.LastUtc = now;

                if (st.Count == st.Total)
                {
                    _incomplete.Remove(st.Id);
                    Close(st.Id);
                    return new AddResult(AddStatus.Complete, BuildAssembled(st), st.Count, st.Total);
                }
                return new AddResult(AddStatus.Accepted, null, st.Count, st.Total);
            }
        }

        public int PurgeExpired()
        {
            lock (_lock) return PurgeExpiredLocked(_time.GetUtcNow().UtcDateTime);
        }


        public void Discard(Guid messageId)
        {
            lock (_lock)
            {
                if (_incomplete.TryGetValue(messageId, out State st))
                {
                    _incomplete.Remove(messageId);
                    TryDeleteDirectory(st.Directory);
                }
                Close(messageId);
            }
        }


        private void Validate(Fragment f)
        {
            if (f.Total < 1 || f.Total > _opt.MaxFragments)
                throw new MessageFormatException($"Недопустимое число фрагментов: {f.Total}.");
            if (f.Index < 0 || f.Index >= f.Total)
                throw new MessageFormatException($"Номер фрагмента {f.Index} вне диапазона 0..{f.Total - 1}.");
            if (f.Payload.Length < 1 || f.Payload.Length > _opt.FragmentSize)
                throw new MessageFormatException($"Недопустимый размер фрагмента: {f.Payload.Length}.");
            if (f.Params.Version != CipherParams.CurrentVersion)
                throw new MessageFormatException($"Неподдерживаемая версия формата: {f.Params.Version}.");
            if (f.Params.Iv.Length > 255 || f.Params.Delta.Length > 255)
                throw new MessageFormatException("Слишком длинные параметры шифрования.");
        }

        private string DirOf(Guid id) => Path.Combine(_root, id.ToString("N"));
        private static string PartName(int index) => $"p{index:D6}.part";

        private State CreateState(Fragment f, DateTime now)
        {
            string dir = DirOf(f.MessageId);
            Directory.CreateDirectory(dir);
            try
            {
                WriteMeta(dir, f.Total, f.Params);
            }
            catch
            {
                TryDeleteDirectory(dir);
                throw;
            }
            return new State
            {
                Id = f.MessageId, Total = f.Total, Params = f.Params, Directory = dir,
                Got = new bool[f.Total], Count = 0, LastUtc = now
            };
        }

        private static void WritePart(State st, int index, byte[] payload)
        {
            string final = Path.Combine(st.Directory, PartName(index));
            string tmp = Path.Combine(st.Directory, $"p{index:D6}.tmp");
            try
            {
                File.WriteAllBytes(tmp, payload);
                File.Move(tmp, final, overwrite: true);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }

        private static void WriteMeta(string dir, int total, CipherParams p)
        {
            using var ms = new MemoryStream();
            ms.Write(MetaMagic, 0, MetaMagic.Length);
            ms.Write(new[] { (byte)(total >> 24), (byte)(total >> 16), (byte)(total >> 8), (byte)total }, 0, 4);
            ms.WriteByte(p.Version);
            ms.WriteByte((byte)p.Iv.Length); ms.Write(p.Iv, 0, p.Iv.Length);
            ms.WriteByte((byte)p.Delta.Length); ms.Write(p.Delta, 0, p.Delta.Length);

            string tmp = Path.Combine(dir, MetaName + ".tmp");
            File.WriteAllBytes(tmp, ms.ToArray());
            File.Move(tmp, Path.Combine(dir, MetaName), overwrite: true);
        }

        private State ReadState(Guid id, string dir)
        {
            foreach (string t in Directory.GetFiles(dir, "*.tmp")) File.Delete(t);

            byte[] meta = File.ReadAllBytes(Path.Combine(dir, MetaName));
            if (meta.Length < 4 + 4 + 1 + 1 + 1) throw new InvalidDataException("meta усечён");
            for (int i = 0; i < MetaMagic.Length; i++)
                if (meta[i] != MetaMagic[i]) throw new InvalidDataException("meta: неверная сигнатура");
            int total = (meta[4] << 24) | (meta[5] << 16) | (meta[6] << 8) | meta[7];
            if (total < 1 || total > _opt.MaxFragments) throw new InvalidDataException("meta: число фрагментов");
            byte version = meta[8];
            int p = 9;
            int ivLen = meta[p++];
            if (p + ivLen + 1 > meta.Length) throw new InvalidDataException("meta усечён");
            byte[] iv = new byte[ivLen]; Buffer.BlockCopy(meta, p, iv, 0, ivLen); p += ivLen;
            int dLen = meta[p++];
            if (p + dLen != meta.Length) throw new InvalidDataException("meta: лишние данные");
            byte[] delta = new byte[dLen]; Buffer.BlockCopy(meta, p, delta, 0, dLen);

            var st = new State
            {
                Id = id, Total = total, Params = new CipherParams(version, iv, delta), Directory = dir,
                Got = new bool[total], Count = 0,
                LastUtc = System.IO.Directory.GetLastWriteTimeUtc(dir)
            };
            foreach (string file in Directory.GetFiles(dir, "p??????.part"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!int.TryParse(name.AsSpan(1), out int idx) || idx < 0 || idx >= total
                    || new FileInfo(file).Length < 1 || new FileInfo(file).Length > _opt.FragmentSize)
                {
                    File.Delete(file);
                    continue;
                }
                if (!st.Got[idx]) { st.Got[idx] = true; st.Count++; }
            }
            return st;
        }

        private AssembledMessage BuildAssembled(State st)
        {
            var paths = new string[st.Total];
            var lengths = new long[st.Total];
            for (int i = 0; i < st.Total; i++)
            {
                paths[i] = Path.Combine(st.Directory, PartName(i));
                lengths[i] = new FileInfo(paths[i]).Length;
            }
            return new AssembledMessage(st.Id, st.Params, st.Directory, paths, lengths);
        }

        private int PurgeExpiredLocked(DateTime now)
        {
            List<State> old = null;
            foreach (var st in _incomplete.Values)
                if (now - st.LastUtc > _opt.IncompleteTimeout)
                    (old ??= new List<State>()).Add(st);
            if (old == null) return 0;
            foreach (var st in old)
            {
                _incomplete.Remove(st.Id);
                TryDeleteDirectory(st.Directory);
                Close(st.Id);
            }
            return old.Count;
        }

        private void Close(Guid id)
        {
            if (_opt.ClosedMemory == 0 || !_closed.Add(id)) return;
            _closedOrder.Enqueue(id);
            while (_closedOrder.Count > _opt.ClosedMemory)
                _closed.Remove(_closedOrder.Dequeue());
        }

        internal static void TryDeleteDirectory(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
