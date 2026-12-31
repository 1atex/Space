using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed class ReadyFile
    {
        public string path { get; set; }
        public string etag { get; set; }
        public string session { get; set; }
        public long size { get; set; }
    }

    internal sealed class ReadyManifest
    {
        public string path { get; set; }
        public string id { get; set; }
        public string[] members { get; set; }
        public List<ReadyFile> files { get; set; }
        public List<string> dirs { get; set; }
    }

    internal sealed partial class Storage
    {
        internal void RetryFolderErrors(string root)
        {
            lock (gate)
            {
                Check();
                foreach (var item in pending.Values)
                {
                    if (!Below(item.Path, root) || item.TransferError == null || item.Problem != null ||
                        item.Held || item.Loading || item.Uploading || item.Rebuilding || item.Cancelling) continue;
                    item.Attempts = 0;
                    item.TransferError = null;
                    item.Next = DateTime.MinValue;
                }
                UpdateStatus();
                wake.Set();
            }
        }

        // Capture the exact upload session before its journal disappears on completion.
        private ReadyFile CapturePending(string path, Pending p)
        {
            lock (gate)
            {
                Check();
                // A direct PUT for a small closed file does not have a v2 session.
                // Wait outside the lock, then read the published ETag in the directory pass.
                if (p.Ready && p.Uploading && p.Session == null && !p.Cancelling && !p.Delivered)
                {
                    var start = System.Diagnostics.Stopwatch.StartNew();
                    while (p.Uploading && p.Session == null && start.ElapsedMilliseconds < 30000)
                    {
                        Monitor.Wait(gate, 100);
                        Check();
                    }
                }
                Pending current;
                if (!pending.TryGetValue(path, out current) || p != current)
                {
                    if (current == null && p.Delivered && p.Conflict == null && p.Path == path) return null;
                    throw new IOException(Lang.T("Файл изменился. Проверьте копию: ", "File changed. Check the copy: ") + path);
                }
                if (!p.Ready || p.Loading || p.Rebuilding || p.Problem != null || p.Cancelling ||
                    p.Legacy || (p.Uploading && p.Session == null))
                    throw new IOException(Lang.T("Закройте файл или дождитесь записи: ", "Close the file or wait for the write to finish: ") + path);
                if (p.Session == null)
                {
                    p.Session = NewSession();
                    try { Mark(p, p.Path, p.Fresh); }
                    catch { p.Session = null; throw; }
                }
                return new ReadyFile { path = p.Path, size = p.Size, session = p.Session };
            }
        }

        internal ReadyManifest CaptureFolder(string root, string[] recipients)
        {
            if (Offline || root == "/" || !ActivitySnapshot.Valid(root) || !CanWrite(root))
                throw new IOException(Lang.T("Нужен доступ на запись к папке в сети.", "Connect to a folder with write access."));
            var batch = new ReadyManifest { id = Guid.NewGuid().ToString("N"), path = root, members = recipients,
                files = new List<ReadyFile>(), dirs = new List<string>() };
            var waiting = new Dictionary<string, ReadyFile>(Names);
            KeyValuePair<string, Pending>[] writers;
            var published = new HashSet<string>(Names);
            lock (gate)
            {
                Check();
                writers = pending.Where(x => Below(x.Key, root)).Take(10001).ToArray();
            }
            if (writers.Length > 10000) throw ReadyLimit();
            foreach (var writer in writers)
            {
                var item = CapturePending(writer.Key, writer.Value);
                if (item != null) waiting.Add(writer.Key, item);
                else published.Add(writer.Key);
            }
            var queue = new Queue<string>();
            queue.Enqueue(root);
            while (queue.Count != 0)
            {
                Check();
                var dir = queue.Dequeue();
                foreach (var entry in dav.List(dir))
                {
                    // The server publishes through a temporary DAV object before MOVE.
                    string name = Leaf(entry.Path);
                    if (name.StartsWith(".space-", StringComparison.Ordinal) && name.EndsWith(".part", StringComparison.Ordinal))
                        continue;
                    if (!Names.Equals(Parent(entry.Path), dir) || !ActivitySnapshot.Valid(entry.Path))
                        throw new InvalidDataException(Lang.T("Неверный путь в папке.", "Invalid path in folder."));
                    if (entry.IsDir)
                    {
                        if (batch.dirs.Count >= 1024) throw ReadyLimit();
                        batch.dirs.Add(entry.Path);
                        queue.Enqueue(entry.Path);
                    }
                    else if (!waiting.ContainsKey(entry.Path))
                    {
                        if (batch.files.Count + waiting.Count >= 10000) throw ReadyLimit();
                        if (String.IsNullOrEmpty(entry.ETag))
                            throw new IOException(Lang.T("Нет версии файла: ", "Missing file version: ") + entry.Path);
                        published.Remove(entry.Path);
                        batch.files.Add(new ReadyFile { path = entry.Path, size = entry.Size, etag = entry.ETag });
                    }
                }
            }
            if (published.Count != 0)
                throw new IOException(Lang.T("Нет версии файла: ", "Missing file version: ") + published.First());
            batch.files.AddRange(waiting.Values);
            return batch;
        }

        private static IOException ReadyLimit()
        {
            return new IOException(Lang.T("Выберите папку до 10 000 файлов и 1 024 подпапок.",
                "Choose a folder with up to 10,000 files and 1,024 subfolders."));
        }

        internal int FolderPending(string root, out long bytes, HashSet<string> sessions = null)
        {
            bytes = 0;
            if (!Monitor.TryEnter(gate)) return -1;
            try
            {
                int count = 0;
                foreach (var item in pending.Values)
                    if ((sessions == null || sessions.Contains(item.Session)) && Below(item.Path, root))
                    {
                        count++;
                        bytes += Math.Max(0, item.Size - item.Confirmed);
                    }
                return count;
            }
            finally { Monitor.Exit(gate); }
        }
    }

    // Only the small descriptor stays in the tray. The encrypted manifest survives a restart.
    internal sealed class ReadyJob
    {
        const int Limit = 8 << 20;
        internal string FileName, Root, Error;
        internal int Count, Attempts;
        internal HashSet<string> Sessions;
        internal DateTime Created;
        internal DateTime RetryAt;
        internal bool Sending;

        static byte[] Protect(byte[] bytes)
        {
            return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        }
        static byte[] Read(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length <= 0 || length > Limit + 65536) throw new InvalidDataException();
            byte[] data = reader.ReadBytes(length);
            if (data.Length != length) throw new EndOfStreamException();
            return ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
        }
        static void Write(BinaryWriter writer, byte[] bytes)
        {
            byte[] data = Protect(bytes);
            writer.Write(data.Length);
            writer.Write(data);
        }
        internal static ReadyJob Save(string directory, ReadyManifest batch)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = Limit, RecursionLimit = 12 };
            byte[] payload = Encoding.UTF8.GetBytes(json.Serialize(batch));
            if (payload.Length > Limit) throw new IOException(Lang.T("Выберите папку поменьше.", "Select a smaller folder."));
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, batch.id + ".job");
            string temp = file + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream))
                {
                    using (var meta = new MemoryStream())
                    using (var index = new BinaryWriter(meta))
                    {
                        index.Write(batch.path);
                        index.Write(batch.files.Count);
                        index.Write(DateTime.UtcNow.Ticks);
                        foreach (var item in batch.files)
                            if (item.session != null) index.Write(item.session);
                        index.Flush();
                        Write(writer, meta.ToArray());
                    }
                    Write(writer, payload);
                    stream.Flush(true);
                }
                File.Move(temp, file);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return Load(file);
        }
        internal static ReadyJob Load(string file)
        {
            using (var reader = new BinaryReader(File.OpenRead(file)))
            using (var meta = new MemoryStream(Read(reader)))
            using (var index = new BinaryReader(meta))
            {
                var job = new ReadyJob { FileName = file, Root = index.ReadString(), Count = index.ReadInt32(),
                    Created = new DateTime(index.ReadInt64(), DateTimeKind.Utc), Sessions = new HashSet<string>() };
                while (meta.Position < meta.Length) job.Sessions.Add(index.ReadString());
                return job;
            }
        }
        internal byte[] Payload()
        {
            using (var reader = new BinaryReader(File.OpenRead(FileName)))
            {
                if (DateTime.UtcNow - Created >= TimeSpan.FromDays(30))
                    throw new IOException(Lang.T("Отмените просроченное уведомление и создайте новое.", "Cancel the expired notification and create a new one."));
                int length = reader.ReadInt32();
                if (length <= 0 || length > Limit + 65536) throw new InvalidDataException();
                reader.BaseStream.Seek(length, SeekOrigin.Current);
                return Read(reader);
            }
        }
    }
}
