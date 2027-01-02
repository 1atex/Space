using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace SpaceDrive
{
    internal sealed partial class LanShare
    {
        private static long LoadScore(Session source)
        {
            long speed = Interlocked.Read(ref source.Speed);
            lock (source.Clients)
                return (speed == 0 ? 1L << 20 : speed) / (source.Clients.Count + 1);
        }

        private static void Rank(Session[] sources)
        {
            // At most eight candidates. Snapshot the scores once and keep ties stable.
            if (sources.Length < 2) return;
            var weights = new long[sources.Length];
            for (int i = 0; i < sources.Length; i++)
            {
                Session candidate = sources[i];
                long score = LoadScore(candidate);
                int j = i;
                while (j > 0 && weights[j - 1] < score)
                {
                    sources[j] = sources[j - 1];
                    weights[j] = weights[j - 1];
                    j--;
                }
                sources[j] = candidate;
                weights[j] = score;
            }
        }

        private static void RecordRate(Session source, int bytes, long started)
        {
            long elapsed = Math.Max(1L, Stopwatch.GetTimestamp() - started);
            long value = (long)((double)bytes * Stopwatch.Frequency / elapsed);
            long old = Interlocked.Read(ref source.Speed);
            Interlocked.Exchange(ref source.Speed, old == 0 ? value : (old * 3 + value) / 4);
        }

        private sealed class Swarm
        {
            private const int MaxReaders = 4;
            private const int Batch = 8;
            private readonly LanShare lan;
            private readonly Session[] sources;
            private readonly Entry entry;
            private readonly PinBlocks blocks;
            private readonly Action<long,long> report;
            private readonly object sync = new object();
            private readonly Queue<long> missing = new Queue<long>();
            private readonly Dictionary<long,Reply> digests = new Dictionary<long,Reply>();
            private long next;
            private int pending, standby;
            private volatile Exception error;

            internal Swarm(LanShare owner, Session[] sources, Entry entry, PinBlocks blocks, Action<long,long> report)
            {
                lan = owner;
                this.sources = sources;
                this.entry = entry;
                this.blocks = blocks;
                this.report = report;
            }

            // Only the cursor, retries and active leases are held in memory.
            // A fast peer may finish the queue before another loses its final block.
            private long Claim(bool wait)
            {
                lock (sync)
                {
                    while (error == null)
                    {
                        if (missing.Count > 0) { pending++; return missing.Dequeue(); }
                        while (next < blocks.Count)
                        {
                            long i = next++;
                            if (!blocks.Has(i)) { pending++; return i; }
                        }
                        if (!wait || pending == 0) break;
                        Monitor.Wait(sync);
                    }
                    return -1;
                }
            }

            private void Abort(Exception cause)
            {
                lock (sync)
                {
                    if (error == null) error = cause;
                    Monitor.PulseAll(sync);
                }
            }

            // The portal's digests are for the same path and version on every peer.
            // Each connection still obtains its own scoped ticket.
            private string Digest(Session source, long index)
            {
                long first = index - index % Batch;
                lock (digests)
                {
                    Reply batch;
                    if (!digests.TryGetValue(first, out batch))
                    {
                        batch = lan.Digests(source, entry, first * PinBlocks.Block, PinBlocks.Block, Batch);
                        if (digests.Count == MaxReaders) digests.Clear();
                        digests.Add(first, batch);
                    }
                    return batch.hashes[(int)(index - first)];
                }
            }

            private string Receive(Session source, RemoteFile file, long index, int count,
                                   Stream output, byte[] buffer, SHA256 sha)
            {
                string expected = Digest(source, index);
                file.Begin(index * PinBlocks.Block, count);
                sha.Initialize();
                while (count > 0)
                {
                    if (error != null || source.Closed) throw new EndOfStreamException();
                    int n = TransferLimits.Download.Read(file.Peer.Stream, buffer, 0, Math.Min(buffer.Length, count));
                    if (n <= 0) throw new EndOfStreamException();
                    sha.TransformBlock(buffer, 0, n, null, 0);
                    try { output.Write(buffer, 0, n); }
                    catch (IOException ex) { Abort(ex); throw; }
                    count -= n;
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                if (Convert.ToBase64String(sha.Hash) != expected) throw new InvalidDataException();
                file.Idle = DateTime.UtcNow.AddSeconds(3);
                return expected;
            }

            private void Pull(Session source, long index)
            {
                RemoteFile file = null;
                try
                {
                    bool retried = false;
                    byte[] buffer = new byte[BufferSize];
                    using (var sha = SHA256.Create())
                    {
                        while (index >= 0 && error == null)
                        {
                            int count = (int)Math.Min(PinBlocks.Block, entry.Size - index * PinBlocks.Block);
                            long started = Stopwatch.GetTimestamp();
                            string digest;
                            var output = blocks.Begin(index);
                            try
                            {
                                using (output)
                                {
                                    if (source.Closed) throw new EndOfStreamException();
                                    if (file == null || !file.Matches(entry, count))
                                    {
                                        if (file != null) file.Dispose();
                                        file = null;
                                        file = lan.Request(source, entry);
                                        if (file == null) throw new InvalidDataException();
                                    }
                                    else if (source.Auto && !lan.Renew(source, entry, file)) throw new InvalidDataException();
                                    digest = Receive(source, file, index, count, output, buffer, sha);
                                }
                            }
                            catch (Exception ex)
                            {
                                if (file != null) file.Dispose();
                                file = null;
                                if (error != null) return;
                                bool interrupted = ex is IOException || ex is SocketException || ex is TimeoutException;
                                if (sources.Length == 1 && !source.Closed && interrupted && !retried)
                                {
                                    retried = true;
                                    continue;
                                }
                                lan.Miss(source, entry, interrupted);
                                lock (sync)
                                {
                                    if (standby < sources.Length)
                                    {
                                        source = sources[standby++];
                                        continue;
                                    }
                                    missing.Enqueue(index);
                                    pending--;
                                    Monitor.PulseAll(sync);
                                }
                                return;
                            }
                            lock (sync)
                            {
                                if (error != null) return;
                                blocks.Commit(index, digest);
                                pending--;
                                Interlocked.Add(ref source.Bytes, count);
                                Interlocked.Add(ref lan.lanPinned, count);
                                RecordRate(source, count, started);
                                if (report != null) report(blocks.CompletedBytes, entry.Size);
                                Monitor.PulseAll(sync);
                            }
                            index = Claim(true);
                        }
                    }
                }
                catch (Exception ex) { Abort(ex); }
                finally { if (file != null) file.Dispose(); }
            }

            internal bool Run()
            {
                var first = new long[Math.Min(MaxReaders, sources.Length)];
                while (standby < first.Length)
                {
                    long index = Claim(false);
                    if (index < 0) break;
                    first[standby++] = index;
                }
                int readers = standby;
                if (readers == 0) return blocks.CompletedBytes == entry.Size;
                using (var done = new CountdownEvent(1))
                {
                    try
                    {
                        for (int i = 1; i < readers; i++)
                        {
                            int slot = i;
                            done.AddCount();
                            bool queued = false;
                            try
                            {
                                queued = ThreadPool.QueueUserWorkItem(delegate {
                                    try { Pull(sources[slot], first[slot]); }
                                    finally { done.Signal(); }
                                });
                                if (!queued) throw new InvalidOperationException();
                            }
                            finally { if (!queued) done.Signal(); }
                        }
                        Pull(sources[0], first[0]);
                    }
                    catch (Exception ex) { Abort(ex); }
                    finally { done.Signal(); done.Wait(); }
                }
                if (error != null) throw error;
                return blocks.CompletedBytes == entry.Size;
            }
        }

        internal bool TryDownload(Entry entry, string destination, Action<long,long> progress)
        {
            var sources = Receivers(entry);
            if (sources.Length == 0 && entry != null && entry.Size > RemoteBlock && TryFreshDiscovery())
                sources = Receivers(entry);
            if (sources.Length == 0) return false;
            Rank(sources);
            using (var blocks = PinBlocks.Open(entry, destination))
            {
                if (progress != null && blocks.CompletedBytes > 0)
                    progress(blocks.CompletedBytes, entry.Size);
                if (!new Swarm(this, sources, entry, blocks, progress).Run()) return false;
                blocks.Finish();
                return true;
            }
        }
    }
}
