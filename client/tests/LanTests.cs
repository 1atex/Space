using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    // Test-only mount and identity. The real TLS transport, certificate, peer
    // verification, file delivery and stream budgets are compiled unmodified.
    internal sealed class OfflineStore
    {
        internal volatile Func<Entry,string,Action<long,long>,bool> TryDownload;
        public Stream OpenPinned(string path, string tag, long size) { throw new Exception(); }
    }

    internal static class Installation
    {
        internal static void Identify(HttpWebRequest req, string username) { throw new Exception("external network"); }
    }

    internal sealed partial class LanShare
    {
        // Simulate a file larger than the x86 address space without consuming
        // gigabytes on the test machine.
        private sealed class LargeFile : Stream
        {
            public override bool CanRead { get { return true; } }
            public override bool CanWrite { get { return false; } }
            public override bool CanSeek { get { return true; } }
            public override long Length { get { return 5L << 30; } }
            public override long Position { get; set; }
            public override int Read(byte[] data, int offset, int count)
            {
                int n = (int)Math.Min(count, Length - Position);
                for (int i = 0; i < n; i++) data[offset + i] = (byte)(((Position + i) >> 30) + i);
                Position += n;
                return n;
            }
            public override void Flush() { }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void Write(byte[] data, int offset, int count) { throw new NotSupportedException(); }
        }

        private sealed class Hub
        {
            public readonly byte[] Data = new byte[3 * 1048576 + 17];
            public readonly Entry File = new Entry { Path = "/Фото/x.bin", ETag = "\"file-v1\"" };
            public string Address, Hash, Ticket;
            public int Opens, Tickets;
            public bool WrongCert, NoAccess, NoFile, Stale;
            public Hub() { new Random(81).NextBytes(Data); File.Size = Data.Length; }

            public Reply Api(string op, object body)
            {
                var json = new JavaScriptSerializer();
                var args = json.Deserialize<Reply>(json.Serialize(body));
                lock (this)
                {
                    switch (op)
                    {
                        case "open":
                            Address = args.address; Hash = args.fingerprint;
                            return new Reply { code = "0001234567" };
                        case "join":
                            if (args.code != "0001234567") throw new InvalidDataException();
                            return new Reply { address = Address, pair = new string('b', 64), fingerprint = WrongCert ? new string('a',64) : Hash };
                        case "ticket":
                            if (args.path != File.Path || args.pair != new string('b', 64)) throw new InvalidDataException();
                            Tickets++;
                            Ticket = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                            return new Reply { ticket = Ticket, size = File.Size, etag = Stale ? "\"file-v2\"" : File.ETag };
                        case "redeem":
                            if (NoAccess || Ticket == null || args.ticket != Ticket || args.fingerprint != Hash) throw new InvalidDataException();
                            Ticket = null;
                            return new Reply { path = File.Path, size = File.Size, etag = File.ETag };
                    }
                    throw new Exception("unknown op");
                }
            }

            public Stream Read(string name, string tag, long size)
            {
                Interlocked.Increment(ref Opens);
                if (NoFile || name != File.Path || tag != File.ETag || size != File.Size) return null;
                if (size == 5L << 30) return new LargeFile();
                return new MemoryStream(Data, false);
            }
        }

        private LanShare(Hub hub)
        {
            open = hub.Read;
            post = hub.Api;
            parse = address => new IPEndPoint(IPAddress.Loopback, Int32.Parse(address.Split(':')[1]));
            direct = (local, remote) => IPAddress.IsLoopback(remote);
        }

        private static void Assert(bool value, string error)
        {
            if (!value) throw new Exception(error);
        }

        private static void Run()
        {
            foreach (string value in new[] {"127.0.0.1:1024", "example.org:3333", "172.32.0.1:1024", "169.254.1.1:7777",
                                            "192.168.3.4:80", "10.1:1111", "10.1.1.1:65536", "8.8.8.8:7777", "[::1]:1234"})
                try { ParseAddress(value); throw new Exception("bad address accepted: " + value); }
                catch (InvalidDataException) { }
            foreach (string value in new[] {"10.0.1.3:1024", "172.16.0.4:8080", "192.168.2.3:65535"}) ParseAddress(value);
            Assert(!Direct(null, IPAddress.Loopback), "bad production network");
            Console.WriteLine("OK RFC1918 addresses, protocol and port restrictions");

            var hub = new Hub();
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test.bin");
            using (var host = new LanShare(hub))
            using (var guest = new LanShare(hub))
            {
                Assert(!host.Active && !guest.Active && !guest.TryDownload(hub.File, path, null), "automatic access");
                string code = host.StartHost(IPAddress.Loopback);
                Assert(host.Active && host.Code == code && Hex(hub.Hash), "missing pairing code");
                hub.WrongCert = true;
                try { guest.Join(code); throw new Exception("wrong certificate accepted"); } catch (InvalidOperationException) { }
                Assert(!guest.Active && hub.Opens == 0, "unauthorized content access");
                hub.WrongCert = false;
                guest.Join(code);
                Assert(host.Code == "" && host.Hosting && guest.Active && !guest.Hosting, "pair confirmation");
                Console.WriteLine("OK real TLS handshake accepted exact pin only, immediate pairing confirmation");
                var data = new byte[524288];
                Assert(guest.TryRead(hub.File, 11, data, data.Length), "read failure");
                Assert(data.SequenceEqual(hub.Data.Skip(11).Take(data.Length)), "bad first range");
                Assert(guest.TryRead(hub.File, 1555555, data, data.Length), "second read failed");
                Assert(data.SequenceEqual(hub.Data.Skip(1555555).Take(data.Length)), "bad second range");
                Assert(hub.Tickets == 1 && hub.Opens == 1 && host.Code == "", "range ticket reuse");
                Console.WriteLine("OK non-contiguous ranges, one ticket, one pinned file, no old code");
                long progress = 0;
                Assert(guest.TryDownload(hub.File, path, (n, size) => progress = n), "download failed");
                Assert(progress == hub.File.Size && File.ReadAllBytes(path).SequenceEqual(hub.Data), "content mismatch");
                File.Delete(path);
                Console.WriteLine("OK byte-for-byte transfer and progress for {0} bytes", progress);
                hub.File.Size = 5L << 30;
                long offset = (4L << 30) + 77;
                Assert(guest.TryRead(hub.File, offset, data, 4096), "large-file range failed");
                for (int i = 0; i < 4096; i++) Assert(data[i] == (byte)(4 + i), "64-bit offset truncated");
                Assert(!guest.TryRead(hub.File, hub.File.Size - 10, data, 11), "range beyond EOF accepted");
                Console.WriteLine("OK 64-bit range above 4 GiB, refused read past EOF");
                hub.File.Size = hub.Data.Length;
                try
                {
                    guest.TryDownload(hub.File, path, (n, size) => { throw new OperationCanceledException(); });
                    throw new Exception("cancel ignored");
                }
                catch (OperationCanceledException) { }
                Assert(!File.Exists(path), "cancel left partial file");
                int opens = hub.Opens;
                hub.Stale = true;
                Assert(!guest.TryDownload(hub.File, path, null) && hub.Opens == opens, "stale accepted");
                hub.Stale = false;
                guest.active.Miss = null; // simulate expiry of the negative entry cache
                hub.NoAccess = true;
                Assert(!guest.TryDownload(hub.File, path, null) && hub.Opens == opens, "revoked access");
                hub.NoAccess = false;
                guest.active.Miss = null; guest.active.Retry = DateTime.MinValue;
                hub.NoFile = true;
                Assert(!guest.TryDownload(hub.File, path, null) && !File.Exists(path), "missing file");
                host.Stop(); guest.Stop();
                Assert(!guest.Active && !host.Active && !guest.TryRead(hub.File, 0, data, 1), "failed stop");
                Console.WriteLine("OK cancel cleanup, denied ticket, changed metadata, missing pin, immediate stop");
            }
        }

        static int Main()
        {
            try { Run(); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
