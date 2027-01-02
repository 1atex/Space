using System;
using System.Collections;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SpaceDrive
{
    // One coordinator per file. Workers write independent ranges. Only a
    // checksum recorded after the data flush makes a block resumable.
    internal sealed class PinBlocks : IDisposable
    {
        internal const int Block = 2 << 20;
        private const int HashSize = 32;
        private readonly object gate = new object();
        private readonly string target, part, index;
        private readonly bool persistent;
        private readonly long size;
        private readonly BitArray ready;
        private FileStream data, map;
        private long completed;

        internal long Count { get { return ready.Length; } }
        internal long CompletedBytes { get { lock (gate) return completed; } }

        internal static PinBlocks Open(Entry entry, string destination)
        {
            return new PinBlocks(entry, destination);
        }

        private PinBlocks(Entry e, string destination)
        {
            if (e.Size <= 0 || e.Size > (1L << 40)) throw new InvalidDataException();
            size = e.Size;
            ready = new BitArray((int)((size - 1) / Block + 1));
            target = destination;
            persistent = Path.GetFileName(target).StartsWith("pin-", StringComparison.Ordinal) &&
                target.EndsWith(".ready", StringComparison.Ordinal);
            string stem = persistent ? Path.ChangeExtension(target, null) :
                Path.Combine(Path.GetDirectoryName(target), ".pin-" + Guid.NewGuid().ToString("N"));
            part = stem + ".part";
            index = stem + ".map";
            try
            {
                if (persistent && Plain(part) && Plain(index))
                {
                    data = OpenFile(part, FileMode.Open, FileShare.ReadWrite);
                    map = OpenFile(index, FileMode.Open, FileShare.None);
                    if (data.Length <= size && map.Length <= HashSize * (Count + 1) && Restore(e))
                        return;
                    CloseFiles();
                }
                Remove(part);
                Remove(index);
                data = OpenFile(part, FileMode.CreateNew, FileShare.ReadWrite);
                map = OpenFile(index, FileMode.CreateNew, FileShare.None);
                byte[] id = Identity(e);
                map.Write(id, 0, id.Length);
            }
            catch { CloseFiles(); throw; }
        }

        private static bool Plain(string path)
        {
            return File.Exists(path) && (File.GetAttributes(path) &
                (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }

        private static void Remove(string path)
        {
            try { if (Plain(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static FileStream OpenFile(string path, FileMode mode, FileShare share)
        {
            return new FileStream(path, mode, FileAccess.ReadWrite, share, 4096, FileOptions.RandomAccess);
        }

        private byte[] Identity(Entry e)
        {
            // The generated filename binds this version to the profile, pin and mount.
            using (var sha = SHA256.Create())
                return sha.ComputeHash(Encoding.UTF8.GetBytes("V1\n" + Path.GetFileName(target) +
                    "\n" + e.Path + "\n" + e.Size + "\n" + e.Modified.Ticks + "\n" + e.ETag));
        }

        private static bool Equal(byte[] a, byte[] b)
        {
            for (int i = 0; i < HashSize; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private bool Restore(Entry e)
        {
            var digest = new byte[HashSize];
            if (map.Read(digest, 0, HashSize) != HashSize || !Equal(digest, Identity(e))) return false;
            byte[] buffer = new byte[64 << 10];
            using (var sha = SHA256.Create())
            {
                for (int i = 0; i < Count; ++i)
                {
                    if (map.Read(digest, 0, HashSize) != HashSize) break;
                    long offset = (long)i * Block;
                    int length = (int)Math.Min(Block, size - offset);
                    if (data.Length < offset + length) break;
                    int j = 0;
                    while (j < digest.Length && digest[j] == 0) ++j;
                    if (j == digest.Length) continue;
                    data.Position = offset;
                    sha.Initialize();
                    for (int remaining = length; remaining > 0;)
                    {
                        int n = data.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                        if (n == 0) throw new EndOfStreamException();
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        remaining -= n;
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    if (!Equal(digest, sha.Hash)) continue;
                    ready[i] = true;
                    completed += length;
                }
            }
            return true;
        }

        internal bool Has(long i)
        {
            if (i < 0 || i >= Count) throw new ArgumentOutOfRangeException("i");
            lock (gate) return ready[(int)i];
        }

        internal Stream Begin(long i)
        {
            if (Has(i)) throw new InvalidOperationException();
            var stream = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            try { stream.Position = i * Block; return stream; }
            catch { stream.Dispose(); throw; }
        }

        internal void Commit(long i, string expectedBase64)
        {
            var digest = Convert.FromBase64String(expectedBase64);
            if (digest.Length != HashSize) throw new InvalidDataException();
            lock (gate)
            {
                if (Has(i)) return;
                int length = (int)Math.Min(Block, size - i * Block);
                if (data.Length < i * Block + length) throw new EndOfStreamException();
                data.Flush(true);
                map.Position = (i + 1) * HashSize;
                map.Write(digest, 0, digest.Length);
                map.Flush(true);
                ready[(int)i] = true;
                completed += length;
            }
        }

        internal void Finish()
        {
            if (completed != size || data.Length != size) throw new InvalidDataException();
            CloseFiles();
            File.Move(part, target);
            Remove(index);
        }

        private void CloseFiles()
        {
            try { if (data != null) data.Dispose(); }
            finally { if (map != null) map.Dispose(); }
        }

        public void Dispose()
        {
            CloseFiles();
            if (!persistent) { Remove(part); Remove(index); }
        }
    }
}
