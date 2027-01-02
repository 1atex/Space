using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace SpaceDrive
{
    // One monotonic timeline per direction, shared by every file and reader.
    // Reserve a position before sleeping so concurrent requests cannot starve.
    internal sealed class TrafficBudget
    {
        private readonly object sync = new object();
        private volatile int rate;
        private long bytesRead;
        internal long Bytes { get { return Interlocked.Read(ref bytesRead); } }
        private long next;
        private int generation;
        private const int Slice = 64 * 1024;
        internal int KiB { get { return rate; } }

        internal void Set(int kib)
        {
            if (kib < 0 || kib > 131072) throw new ArgumentOutOfRangeException("kib");
            lock (sync)
            {
                if (rate == kib) return;
                rate = kib;
                next = Stopwatch.GetTimestamp();
                generation++;
                Monitor.PulseAll(sync);
            }
        }

        internal void Charge(int bytes)
        {
            if (rate == 0 || bytes == 0) return;
            lock (sync)
            {
                while (rate != 0)
                {
                    int stamp = generation;
                    double ticks = Stopwatch.Frequency / (rate * 1024.0);
                    // Retain at most one slice or 32 ms of idle credit. This
                    // compensates for timer granularity without a background timer.
                    long now = Stopwatch.GetTimestamp();
                    long credit = (long)Math.Max(Slice * ticks, Stopwatch.Frequency * .032);
                    long due = next = Math.Max(next, now - credit) + (long)Math.Ceiling(bytes * ticks);
                    while (generation == stamp)
                    {
                        long remaining = due - Stopwatch.GetTimestamp();
                        if (remaining <= 0) return;
                        Monitor.Wait(sync, (int)Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency));
                    }
                }
            }
        }

        internal void Write(Stream stream, byte[] bytes, int count)
        {
            for (int pos = 0; pos < count;)
            {
                int n = rate == 0 ? count - pos : Math.Min(count - pos, Slice);
                Charge(n);
                stream.Write(bytes, pos, n);
                Interlocked.Add(ref bytesRead,n);
                pos += n;
            }
        }

        internal int Read(Stream stream, byte[] bytes, int offset, int count)
        {
            int n = stream.Read(bytes, offset, rate == 0 ? count : Math.Min(count, Slice));
            Charge(n); // Charge actual bytes only, including short network reads.
            if(n!=0)Interlocked.Add(ref bytesRead,n);
            return n;
        }
    }

    internal static class TransferLimits
    {
        internal static readonly TrafficBudget Upload = new TrafficBudget();
        internal static readonly TrafficBudget Download = new TrafficBudget();
        internal static readonly int[] Rates = { 0, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072 };
        internal static readonly int[] Sizes = { 1, 2, 4, 8, 16 };
        internal static volatile int CacheMiB = 2;
        internal static int NormalUpload, NormalDownload, ScheduledUpload, ScheduledDownload;
        internal static int StartMinute = -1, FinishMinute;
        internal static bool Scheduled {get; private set;}

        private static bool Valid(int upload, int download, int cache)
        {
            return Array.IndexOf(Rates, upload) >= 0 && Array.IndexOf(Rates, download) >= 0
                && (download == 0 || download >= 1024) && Array.IndexOf(Sizes, cache) >= 0;
        }

        private static bool ValidSchedule(int from,int until,int up,int down)
        {
            return from>=-1&&from<1440&&until>=0&&until<1440&&from!=until&&Valid(up,down,2);
        }

        private static void Apply(int upload, int download, int cache,int from=-1,int until=0,int up=0,int down=0)
        {
            NormalUpload=upload;NormalDownload=download;
            StartMinute=from;FinishMinute=until;ScheduledUpload=up;ScheduledDownload=down;
            CacheMiB = cache;
            RefreshAt(DateTime.Now,true);
        }

        internal static void Refresh(){
            if(StartMinute>=0)RefreshAt(DateTime.Now,false);
        }

        internal static void RefreshAt(DateTime now,bool force){
            int minute=now.Hour*60+now.Minute;
            bool inside=StartMinute>=0 && (StartMinute<FinishMinute
                ? minute>=StartMinute&&minute<FinishMinute
                : minute>=StartMinute||minute<FinishMinute);
            if(!force&&inside==Scheduled)return;
            Upload.Set(inside?ScheduledUpload:NormalUpload);
            Download.Set(inside?ScheduledDownload:NormalDownload);
            Scheduled=inside;
        }

        internal static void Load(string root)
        {
            try
            {
                var file = new FileInfo(Path.Combine(root, "transfers.conf"));
                if (!file.Exists || file.Length > 128) return;
                var parts = File.ReadAllText(file.FullName).Trim().Split(' ');
                if(parts.Length!=3&&parts.Length!=7)return;
                var v=new int[parts.Length];
                for(int i=0;i<parts.Length;i++)
                    if(!Int32.TryParse(parts[i],NumberStyles.Integer,CultureInfo.InvariantCulture,out v[i]))return;
                if(!Valid(v[0],v[1],v[2]))return;
                if(parts.Length==3)Apply(v[0],v[1],v[2]);
                else if(ValidSchedule(v[3],v[4],v[5],v[6]))Apply(v[0],v[1],v[2],v[3],v[4],v[5],v[6]);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void Save(string root, int upload, int download, int cache,int from=-1,int until=0,int up=0,int down=0)
        {
            if (!Valid(upload, download, cache)||!ValidSchedule(from,until,up,down)) throw new ArgumentOutOfRangeException();
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, "transfers.conf");
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                string text=String.Format(CultureInfo.InvariantCulture,"{0} {1} {2}",upload,download,cache);
                if(from>=0)text+=String.Format(CultureInfo.InvariantCulture," {0} {1} {2} {3}",from,until,up,down);
                File.WriteAllText(temp,text);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            Apply(upload, download, cache,from,until,up,down);
        }
    }
}
