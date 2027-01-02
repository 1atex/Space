using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace SpaceDrive
{
    internal sealed partial class Storage
    {
        private const int Chunk = 2 << 20;
        private const long Early = 8L << 20;
        private const long TailLimit = 128L << 20;
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private volatile bool paused;
        private volatile string[] lastQueue = new string[0];
        private long deltaSavedBytes;
        internal long DeltaSavedBytes { get { return Interlocked.Read(ref deltaSavedBytes); } }

        private sealed partial class Pending
        {
            internal long DeltaBase = -1;
        }

        // One 24 KiB Bloom filter for the active file. A false positive costs a
        // request only. The server verifies all 256 bits before advancing its offset.
        private string deltaSession;
        private byte[] deltaBits;
        private bool MightReuse(string session, long offset, byte[] digest)
        {
            if (session != deltaSession)
            {
                if (offset != 0) return true; // Prefix predates this in-memory filter.
                deltaSession = session;
                if (deltaBits == null) deltaBits = new byte[3 * 8192];
                else Array.Clear(deltaBits, 0, deltaBits.Length);
            }
            bool seen = true;
            for (int i = 0; i < 3; i++)
            {
                int bit = BitConverter.ToUInt16(digest, 2 * i);
                int index = i * 8192 + (bit >> 3);
                byte mask = (byte)(1 << (bit & 7));
                if ((deltaBits[index] & mask) == 0) seen = false;
                deltaBits[index] |= mask;
            }
            return seen;
        }

        public bool Paused
        {
            get { return paused; }
            set
            {
                if (paused == value) return;
                string file = Path.Combine(cache, ".paused");
                if (value) File.WriteAllText(file, "1");
                else File.Delete(file);
                paused = value;
                wake.Set();
                if (Monitor.TryEnter(gate))
                {
                    try { Monitor.PulseAll(gate); }
                    finally { Monitor.Exit(gate); }
                }
            }
        }

        public string[] UploadQueue()
        {
            if (!Monitor.TryEnter(gate, 20)) return (string[])lastQueue.Clone();
            try
            {
                var files = new List<string>();
                string active = null;
                foreach (Pending p in pending.Values)
                {
                    if (p.Loading) continue;
                    if (p.Uploading) active = p.Path;
                    else if (p.Finalizing) files.Insert(0, p.Path);
                    else files.Add(p.Path);
                }
                if (active != null) files.Insert(0, active);
                lastQueue = files.ToArray();
                return (string[])lastQueue.Clone();
            }
            finally { Monitor.Exit(gate); }
        }

        public void CancelUpload(string path)
        {
            if (!Monitor.TryEnter(gate, 150)) throw new IOException(Lang.T("Повторите отмену через несколько секунд.", "Try canceling again in a few seconds."));
            try
            {
                Check();
                Pending p;
                if (!pending.TryGetValue(path, out p)) throw new FileNotFoundException(Lang.T("Передача уже завершена.", "Transfer already complete."));
                if (p.AccessError == null) Writable(path);
                if (p.Cancelling) { p.Next = DateTime.MinValue; wake.Set(); return; }
                if (p.Stream != null || p.Loading || p.Rebuilding)
                    throw new IOException(Lang.T("Сначала закройте записываемый файл.", "Close the file being written first."));
                if (p.Finalizing) throw new IOException(Lang.T("Сервер уже публикует файл. Отменить отправку поздно.", "Publishing is already in progress. Too late to cancel."));
                p.Cancelling = true;
                try { Mark(p, p.Path, p.Fresh); }
                catch { p.Cancelling = false; throw; }
                Interlocked.Increment(ref faults);
                p.Next = DateTime.MinValue;
                p.TransferError = null;
                wake.Set();
            }
            finally { Monitor.Exit(gate); }
        }

        private static bool Streamable(Pending p)
        {
            return p.Fresh && !p.Legacy && !p.NonLinear && p.Stream != null && p.Problem == null &&
                   p.Covered >= Early && p.Covered - p.Confirmed >= Chunk;
        }

        private void WaitForSpace(Pending p)
        {
            // Soft backpressure for an online writer. If the connection is unavailable,
            // let the local filesystem spool the remaining data instead of hanging Explorer.
            if (p.Covered - p.Confirmed < TailLimit) return;
            DateTime deadline = DateTime.UtcNow.AddSeconds(4);
            while (!paused && !p.Held && !stopping && p.Backpressure && !p.Legacy && p.TransferError == null &&
                   p.Covered - p.Confirmed >= TailLimit && DateTime.UtcNow < deadline)
            {
                wake.Set();
                Monitor.Wait(gate, 250);
            }
            Check();
        }

        private Pending Next(out int delay)
        {
            lock (gate)
            {
                delay = Timeout.Infinite;
                if (stopping || Offline) return null;
                Pending best = null;
                DateTime now = DateTime.UtcNow;
                foreach (Pending p in pending.Values)
                {
                    if (p.Uploading || p.Rebuilding || p.Loading) continue;
                    if (!p.Cancelling && (p.AccessError != null || paused || p.Held || (!p.Ready && !Streamable(p)))) continue;
                    if (p.Next > now)
                    {
                        int wait = (int)Math.Min(Int32.MaxValue, Math.Ceiling((p.Next - now).TotalMilliseconds));
                        if (delay < 0 || wait < delay) delay = wait;
                        continue;
                    }
                    if (best == null || p.Cancelling || (!best.Cancelling &&
                        (p.Finalizing && !best.Finalizing || p.Finalizing==best.Finalizing &&
                         (p.Priority>best.Priority || p.Priority==best.Priority && p.Next<best.Next)))) best = p;
                }
                if (best != null)
                {
                    best.Uploading = true;
                    best.TransferError = null;
                    best.Speed=null;
                    best.Rate=0;
                    best.Moved=best.Confirmed;
                    UpdateStatus();
                }
                return best;
            }
        }

        private sealed class Meter
        {
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private long before;
            internal string Rate = "";
            internal long BytesPerSecond;
            public Meter(long start) { before = start; }
            public void Update(long bytes)
            {
                double elapsed = clock.Elapsed.TotalSeconds;
                if (elapsed < 0.3 || bytes <= before) return;
                double perSecond = (bytes - before) / elapsed;
                BytesPerSecond=(long)perSecond;
                Rate = perSecond >= 1048576
                    ? " · " + (perSecond / 1048576).ToString("0.#") + Lang.T(" МиБ/с", " MiB/s")
                    : " · " + (perSecond / 1024).ToString("0") + Lang.T(" КиБ/с", " KiB/s");
                before = bytes;
                clock.Restart();
            }
        }

        private void Report(Pending p, Meter meter, long done, long total)
        {
            meter.Update(done);
            Interlocked.Exchange(ref p.Moved,done);
            Interlocked.Exchange(ref p.Rate,meter.BytesPerSecond);
            percent = total > 0 ? (int)Math.Min(100.0, 100.0 * done / total) : -1;
            sending = Progress(Lang.T("Отправка", "Upload"), p.Path, done, total) + meter.Rate;
        }

        private bool Interrupted(Pending p)
        {
            return stopping || Offline || paused || p.Held || p.Cancelling || p.Rebuilding || p.Problem != null || p.AccessError != null;
        }

        // Repeating start is idempotent and also recovers an ACK lost with the connection.
        // Never restart a sparse upload on a server that lacks the matching durable prefix.
        private bool ConnectStage(Pending p)
        {
            bool first;
            lock (gate)
            {
                if (p.Linked) { p.Speed=new Meter(p.Confirmed);return false; }
                first = p.Session == null;
                if (first)
                {
                    p.Session = NewSession();
                    try { Mark(p, p.Path, p.Fresh); }
                    catch { p.Session = null; throw; }
                }
            }
            bool done;
            long confirmed = dav.BeginStage(p.Session, p.Path, !p.Fresh, out done, p.BaseTag, out p.Conflict, out p.DeltaBase);
            lock (gate)
            {
                if (confirmed < 0 && first && p.Released == 0)
                {
                    p.Legacy = true;
                    p.Session = null;
                    Mark(p, p.Path, p.Fresh);
                    return false;
                }
                if (confirmed < p.Released || confirmed > p.Size || (done && (!p.Ready || confirmed != p.Size)))
                    throw new InvalidDataException(Lang.T("Сервер не подтвердил сохранённые части. Локальная очередь сохранена.", "The server did not confirm saved chunks. The local queue was preserved."));
                p.Submitted = p.Confirmed = confirmed;
                p.Linked = !done;
                p.Speed = new Meter(confirmed);
                return done;
            }
        }

        private bool TransferStage(Pending p, ref byte[] buffer)
        {
            if (ConnectStage(p)) return true;
            if (p.Legacy) return false;
            Meter meter = p.Speed;
            while (true)
            {
                long offset, expected;
                bool delta;
                int take;
                lock (gate)
                {
                    if (Interrupted(p)) return false;
                    if (!p.Ready && !Streamable(p)) return false;
                    // Yield a resumable upload at chunk boundaries after reprioritizing.
                    if(p.Reconsider){
                        p.Reconsider=false;
                        if(HigherWaiting(p))return false;
                    }
                    offset = p.Confirmed;
                    long available = (p.Ready ? p.Size : p.Covered) - offset;
                    if (available < 0) throw new InvalidDataException(Lang.T("Изменился размер файла.", "File size changed."));
                    if (p.Ready && available == 0)
                    {
                        p.Finalizing = true;
                        break;
                    }
                    take = (int)Math.Min(available, Chunk);
                    if(buffer==null || buffer.Length<take)buffer=new byte[UploadBufferSize(take)];
                    int n;
                    if (p.Stream != null) n = ReadLocal(p.Stream, offset, buffer, take);
                    else using (var file = File.Open(p.Data, FileMode.Open, FileAccess.Read, FileShare.Read))
                        n = ReadLocal(file, offset, buffer, take);
                    if (n != take) throw new EndOfStreamException(Lang.T("Локальная копия неполная.", "Incomplete local copy."));
                    expected = p.Ready || p.Size > p.Covered ? p.Size : 0;
                    delta = p.DeltaBase >= 0 && p.Size >= Early;
                    p.Submitted = offset + take;
                }
                long ack = -1;
                string digest = null;
                if (delta)
                {
                    byte[] sum;
                    using (var hash = System.Security.Cryptography.SHA256.Create())
                        sum = hash.ComputeHash(buffer, 0, take);
                    digest = Convert.ToBase64String(sum);
                    if (MightReuse(p.Session, offset, sum) || offset + take <= p.DeltaBase)
                    {
                        ack = dav.ReuseStage(p.Session, offset, take, expected, digest);
                        if (ack >= 0) Interlocked.Add(ref deltaSavedBytes, take);
                        else
                        {
                            lock (gate) { if (Interrupted(p)) return false; }
                        }
                    }
                }
                if (ack < 0) ack = dav.PushStage(p.Session, offset, buffer, take, expected, digest);
                lock (gate)
                {
                    p.Confirmed = ack;
                    p.Attempts = 0;
                    if (!stopping) Reclaim(p);
                    Report(p, meter, ack, (p.Ready || p.Size > p.Covered) ? p.Size : 0);
                    Monitor.PulseAll(gate);
                }
            }
            sending = Lang.T("Публикация ", "Publishing ") + Leaf(p.Path);
            if (dav.FinishStage(p.Session, p.Size,p.Path,out p.Conflict))
            {
                lock (gate) p.Linked = false;
                return true;
            }
            lock (gate) p.Next = DateTime.UtcNow.AddSeconds(1);
            return false;
        }

        internal static int UploadBufferSize(int bytes)
        {
            if (bytes < 0 || bytes > Chunk) throw new ArgumentOutOfRangeException("bytes");
            int capacity = 4096;
            while (capacity < bytes) capacity *= 2;
            return capacity;
        }

        private void Completed(Pending p)
        {
            // Delete the journal before the payload, only after the final server ACK.
            File.Delete(p.Marker);
            p.Delivered = true;
            pending.Remove(p.Path);
            RecordComplete(p.Conflict??p.Path,p.Size);
            Interlocked.Increment(ref completed);
            observed.Remove(p.Path);
            string parent = Parent(p.Path);
            if (policy == null)
            {
                long previous;
                totals.TryGetValue(parent, out previous);
                totals[parent] = previous + p.Size - (p.Conflict==null?p.Original:0);
            }
            Invalidate(p.Path);
            if(p.Conflict!=null)Invalidate(p.Conflict);
            try { File.Delete(p.Data); }
            catch (Exception) { recovery = Lang.T("Не удалось очистить локальную копию: ", "Could not clean up the local copy: ") + p.Data; }
        }

        private void Transfer(Pending p, ref byte[] buffer)
        {
            try
            {
                if (buffer != null && buffer.Length > 65536 && p.Ready && p.Size <= 65536)
                    buffer = null;
                if (p.Cancelling)
                {
                    sending = Lang.T("Отмена отправки ", "Canceling upload ") + Leaf(p.Path);
                    SaveCancelled(p);
                    return;
                }
                sending = Lang.T("Отправка ", "Upload ") + Leaf(p.Path);
                if (!p.Legacy && (p.Session != null || p.Size >= Early || p.BaseTag!=null))
                {
                    if (TransferStage(p, ref buffer)) {
                        lock (gate) Completed(p);
                        var notify=OnConflict;
                        if(p.Conflict!=null&&notify!=null)try{notify(p.Conflict);}catch(Exception){}
                        return;
                    }
                    if (!p.Legacy) return;
                }
                lock (gate)
                {
                    if (!p.Ready || Interrupted(p)) return;
                    if (p.BaseTag!=null)throw new IOException(Lang.T("Нужен сервер Veldisk 0.10 для проверки версии.", "Version checks require Veldisk server 0.10."));
                    if (p.Released != 0) throw new InvalidDataException(Lang.T("Нужен сервер с поддержкой докачки.", "A server with resumable upload support is required."));
                }
                var meter = new Meter(0);
                p.Conflict=null;
                dav.Upload(p.Path, p.Data, delegate(long n, long total)
                {
                    if (n < total && (paused || p.Held || stopping || p.Cancelling || p.AccessError != null)) throw new OperationCanceledException();
                    Report(p, meter, n, total);
                }, !p.Fresh,delegate{return p.Conflict=ConflictName(p.Path);});
                lock (gate) Completed(p);
                var reportConflict=OnConflict;
                if(p.Conflict!=null&&reportConflict!=null)try{reportConflict(p.Conflict);}catch(Exception){}
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    p.Linked = false;
                    var http = ex as DavException;
                    if (http != null && http.Code > 0) p.Finalizing = false;
                    if (!(ex is OperationCanceledException) && !stopping)
                    {
                        Interlocked.Increment(ref faults);
                        p.Attempts = Math.Min(7, p.Attempts + 1);
                        p.Next = DateTime.UtcNow.AddSeconds(1 << p.Attempts);
                        p.TransferError = (p.Cancelling ? Lang.T("Не завершена отмена ", "Cancellation unfinished ") : Lang.T("В очереди ", "Queued ")) +
                                          p.Path + " — " + ex.Message;
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    p.Uploading = false;
                    sending = "";
                    percent = -1;
                    UpdateStatus();
                    Monitor.PulseAll(gate);
                }
            }
        }

        private void Pump()
        {
            byte[] buffer = null;
            try
            {
                while (!stopping)
                {
                    int journalDelay=FlushRecords(false);
                    int delay;
                    Pending p = Next(out delay);
                    if (p != null) Transfer(p, ref buffer);
                    else if (!stopping)
                    {
                        if (countPending == 0 || paused || delay < 0 || delay > 5000) buffer = null;
                        if (countPending == 0 || paused)
                        {
                            deltaSession = null;
                            deltaBits = null;
                        }
                        if(journalDelay>=0 && (delay<0 || delay>journalDelay))delay=journalDelay;
                        wake.WaitOne(delay);
                    }
                }
            }
            finally { try{FlushRecords(true);}finally{lease.Dispose();} }
        }
    }
}
