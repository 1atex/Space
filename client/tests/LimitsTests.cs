using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SpaceDrive
{
    internal static class LimitsTests
    {
        private static void Check(bool ok, string error)
        {
            if (!ok) throw new Exception(error);
        }

        private static void ReadCache(string root)
        {
            var dav = new Dav();
            using (var storage = new Storage(dav, Path.Combine(root, "resize")))
            {
                var b = new byte[1];
                Func<int, bool> read = i => storage.Read("/Test/large", i * 524288L, b, 1) == 1 && b[0] == i;
                for (int i = 0; i < 8; i++) Check(read(i), "page contents");
                Check(read(0) && dav.Reads == 8, "expanded cache missed");
                TransferLimits.Save(root, 0, 0, 1);
                storage.ApplyCacheLimit();
                Check(read(7) && read(0) && dav.Reads == 8, "lost recent pages");
                Check(read(1) && dav.Reads == 9, "old page not evicted");
                Console.WriteLine("OK resize 4 -> 1 MiB preserves only the latest two cached pages");
            }
        }

        internal static void Run(string root)
        {
            string dir = Path.Combine(root, "limits");
            TransferLimits.Save(dir, 256, 4096, 4);
            TransferLimits.Upload.Set(0);
            TransferLimits.Download.Set(0);
            TransferLimits.CacheMiB = 2;
            TransferLimits.Load(dir);
            Check(TransferLimits.Upload.KiB == 256 && TransferLimits.Download.KiB == 4096 && TransferLimits.CacheMiB == 4, "lost limits");
            File.WriteAllText(Path.Combine(dir, "transfers.conf"), "-1 0 999");
            TransferLimits.Load(dir);
            Check(TransferLimits.Upload.KiB == 256 && TransferLimits.CacheMiB == 4, "corrupt file accepted");
            try { TransferLimits.Save(dir, 256, 256, 1); throw new Exception("invalid settings"); }
            catch (ArgumentOutOfRangeException) { }
            Console.WriteLine("OK limits persisted and malformed settings rejected");

            var data = new byte[1048576];
            new Random(67).NextBytes(data);
            var output = new MemoryStream();
            var clock = Stopwatch.StartNew();
            TransferLimits.Upload.Set(1024);
            TransferLimits.Upload.Write(output, data, data.Length);
            Check(clock.ElapsedMilliseconds >= 900 && clock.ElapsedMilliseconds < 5000, "upload timing");
            for (int i = 0; i < data.Length; i++) Check(data[i] == output.GetBuffer()[i], "write corruption");
            Console.WriteLine("OK 1 MiB upload at 1 MiB/s in {0} ms", clock.ElapsedMilliseconds);

            clock.Restart();
            TransferLimits.Download.Set(1024);
            Parallel.For(0, 4, delegate(int i) {
                var source = new MemoryStream(data, i * 262144, 262144, false);
                var buffer = new byte[262145];
                int pos = 1, n;
                while ((n = TransferLimits.Download.Read(source, buffer, pos, Math.Min(17001, buffer.Length - pos))) != 0) pos += n;
                Check(pos == buffer.Length, "short read");
                for (int j = 1; j < pos; j++) Check(buffer[j] == data[i * 262144 + j - 1], "read corruption");
            });
            Check(clock.ElapsedMilliseconds >= 900 && clock.ElapsedMilliseconds < 5000, "shared download timing");
            Console.WriteLine("OK 4 readers, 1 MiB total at 1 MiB/s in {0} ms", clock.ElapsedMilliseconds);

            TransferLimits.Upload.Set(256);
            var job = Task.Run(() => TransferLimits.Upload.Write(Stream.Null, data, data.Length));
            Thread.Sleep(150);
            Check(!job.IsCompleted, "missing throttle");
            TransferLimits.Save(dir, 0, 0, 4);
            Check(job.Wait(1000), "removing limit did not wake writer");
            Console.WriteLine("OK unlimited applied during an active upload");
            ReadCache(dir);
            TransferLimits.Save(dir,8192,0,2,1380,360,256,1024);
            TransferLimits.RefreshAt(DateTime.Today.AddMinutes(1379),true);
            Check(TransferLimits.Upload.KiB==8192&&!TransferLimits.Scheduled,"before schedule");
            TransferLimits.RefreshAt(DateTime.Today.AddMinutes(1380),false);
            Check(TransferLimits.Scheduled&&TransferLimits.Upload.KiB==256&&TransferLimits.Download.KiB==1024,"schedule start");
            TransferLimits.Load(dir);
            TransferLimits.RefreshAt(DateTime.Today,false);
            Check(TransferLimits.Scheduled&&TransferLimits.StartMinute==1380&&TransferLimits.Upload.KiB==256,"overnight and restore");
            TransferLimits.RefreshAt(DateTime.Today.AddMinutes(360),false);
            Check(!TransferLimits.Scheduled&&TransferLimits.Upload.KiB==8192,"schedule end");
            TransferLimits.Save(dir,0,0,2,60,120,2048,1024);
            TransferLimits.RefreshAt(DateTime.Today.AddMinutes(70),false);
            Check(TransferLimits.Scheduled&&TransferLimits.Upload.KiB==2048,"day schedule");
            try{TransferLimits.Save(dir,0,0,2,500,500,0,0);throw new Exception("zero schedule");}
            catch(ArgumentOutOfRangeException){}
            Console.WriteLine("OK schedules, day and overnight, exact boundaries");
            TransferLimits.Save(dir, 0, 0, 2);
        }
    }
}
