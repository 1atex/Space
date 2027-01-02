using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

namespace SpaceDrive
{
    // Use real Entry, FolderQuota, Dav.Download and Dav.List with an isolated
    // loopback fixture. The app always uses its normal HTTPS constructor.
    internal static class Installation
    {
        public static void Identify(HttpWebRequest req, string username) { }
    }

    internal sealed partial class Dav
    {
        public Dav(int port)
        {
            origin = "http://127.0.0.1:" + port;
            authorization = "Basic dGVzdDp0ZXN0";
        }
    }

    internal static partial class OfflineTests
    {
        private const string Pin = "/Shared/Album";
        private const string FilePath = Pin + "/Day/a.jpg";
        private static readonly FolderQuota[] Grants = {
            new FolderQuota { name = "Shared", role = "write", workspaceId = "studio", workspaceName = "Studio", kind = "ready" },
            new FolderQuota { name = "Other", role = "write" }
        };

        private static void Check(bool success, string message)
        {
            if (!success) throw new Exception(message);
        }
        private static void Wait(OfflineStore cache)
        {
            if (!SpinWait.SpinUntil(() => !cache.Busy, 8000)) throw new TimeoutException(cache.Status);
        }
        private static void Denied(Action operation)
        {
            try { operation(); }
            catch (IOException) { return; }
            throw new Exception("should be blocked");
        }
        private static string Content(OfflineStore cache)
        {
            var bytes = new byte[64];
            int n = cache.Read(FilePath, 0, bytes, bytes.Length);
            return n < 0 ? null : System.Text.Encoding.ASCII.GetString(bytes, 0, n);
        }

        private static bool InterruptedPeers(Entry e, string path, Action<long,long> report)
        {
            using (var blocks = PinBlocks.Open(e, path))
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                foreach (long index in new long[] { 2, 0 })
                {
                    byte value = index == 0 ? (byte)'x' : (byte)'z';
                    byte[] data = Enumerable.Repeat(value, PinBlocks.Block).ToArray();
                    using (var output = blocks.Begin(index)) output.Write(data, 0, data.Length);
                    blocks.Commit(index, Convert.ToBase64String(sha.ComputeHash(data)));
                    report(blocks.CompletedBytes, e.Size);
                }
            }
            return false;
        }

        private static void ResumeTest(string root)
        {
            const int block = PinBlocks.Block;
            using (var server = new Fixture { Media = true })
            {
                var dav = new Dav(server.Port);
                foreach (string scenario in new [] { "resume", "corrupt", "version", "unpin", "revoke", "mount" })
                {
                    string account = Path.Combine(root, scenario);
                    string folder = account + ".offline";
                    server.Version = 1;
                    server.GetCode = 503;
                    using (var cache = new OfflineStore(account, dav))
                    {
                        cache.Authorize(Grants);
                        cache.TryDownload = InterruptedPeers;
                        cache.Pin(Pin);
                        Wait(cache);
                        Check(cache.UsedBytes == 3 * block && cache.Find(FilePath) == null, "partial exposed or unaccounted");
                        Check(Directory.GetFiles(folder, "pin-*.map").Length == 1, "missing block index");
                    }
                    if (scenario == "corrupt")
                        using (var part = File.OpenWrite(Directory.GetFiles(folder, "pin-*.part").Single()))
                            part.WriteByte(0);
                    if (scenario == "version") server.Version = 2;
                    server.GetCode = 0;
                    int before = server.Gets;
                    using (var cache = new OfflineStore(account, dav))
                    {
                        Check(cache.UsedBytes == 3 * block && cache.Find(FilePath) == null, "restart exposed partial");
                        if (scenario == "unpin") cache.Unpin(Pin);
                        else if (scenario == "revoke") cache.Authorize(new [] { Grants[1] });
                        else if (scenario == "mount")
                            cache.Authorize(new [] { new FolderQuota { id="replacement", name="Shared", role="write" } });
                        else cache.Authorize(Grants);
                        Wait(cache);
                        if (scenario == "unpin" || scenario == "revoke" || scenario == "mount")
                            Check(cache.UsedBytes == 0 && cache.Find(FilePath) == null && server.Gets == before, "invalidated partial " + scenario);
                        else
                        {
                            Check(cache.PinStatus(Pin) == "Готово", cache.Status);
                            Check(server.Gets == before + 1, "unexpected requests for holes");
                            Check(server.LastOffset == (scenario == "resume" ? block : 0), "resume offset");
                            Check(server.LastLength == (scenario == "resume" ? block : scenario == "corrupt" ? 2 * block : 3 * block), "resume length");
                            Check(cache.ServerPinned == server.LastLength, "restored bytes counted as server traffic");
                            var bytes = new byte[1];
                            Check(cache.Read(FilePath, 0, bytes, 1) == 1 && bytes[0] == (scenario == "resume" ? 'x' : 'a'), "first block");
                            Check(cache.Read(FilePath, block, bytes, 1) == 1 && bytes[0] == (scenario == "resume" ? 'e' : 'a'), "gap");
                            Check(cache.Read(FilePath, 2 * block, bytes, 1) == 1 && bytes[0] == (scenario == "version" ? 'a' : 'z'), "last block");
                        }
                        Check(Directory.GetFiles(folder, "pin-*").Length == 0, "orphan checkpoint " + scenario);
                    }
                }
            }
            Console.WriteLine("OK restart with out-of-order peer ranges, HTTPS gap fill, corruption, ETag, unpin, revoke and remount");
        }

        static int Main(string[] args)
        {
            string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache");
            if (args.Contains("--mount-drive")) TestTemporaryDrive(root);
            string account = Path.Combine(root, "first");
            Directory.CreateDirectory(account);
            string queued = Path.Combine(account, "keep.queue");
            File.WriteAllText(queued, "pending");
            using (var server = new Fixture())
            {
                var dav = new Dav(server.Port);
                using (var cache = new OfflineStore(account, dav))
                {
                    Denied(() => cache.Pin(Pin));
                    cache.Authorize(Grants, true);
                    Denied(() => cache.Pin("/private"));
                    Denied(() => cache.Pin("/"));
                    Denied(() => cache.Pin("/Shared/../private"));
                    Denied(() => cache.SetLimit(0));
                    cache.SetLimit(1);
                    cache.Pin(Pin);
                    Wait(cache);
                    Check(cache.PinStatus(Pin) == "Готово", cache.Status);
                    Denied(() => cache.Pin("/Shared"));
                    Denied(() => cache.Pin(Pin + "/Day"));
                    Check(cache.Owner && cache.Folders.Length == 1 && cache.Folders[0].workspaceId == "studio"
                        && cache.Folders[0].role == "read", "mount projection");
                    Check(cache.List("/").Single().Path == "/Shared" && cache.List("/Shared").Single().Path == Pin,
                        "ancestor projection");
                    Check(cache.List(Pin).Count == 2 && cache.List(Pin + "/Empty").Count == 0, "nested folders");
                    Check(Content(cache) == "v1" && cache.UsedBytes == 2, "first download");
                    var old = cache.Find(FilePath);
                    Check(cache.OpenPinned(FilePath, "old", 2) == null, "stale LAN version");
                    using (var file = cache.OpenPinned(FilePath, old.ETag, old.Size))
                    {
                        Check(file != null && file.ReadByte() == 'v', "LAN data");
                        cache.RequestSync();
                        Wait(cache);
                        Check(server.Gets == 1, "downloaded unchanged data");
                        server.Version = 2;
                        cache.RequestSync();
                        Wait(cache);
                        Check(Content(cache) == "v2" && file.ReadByte() == '1', "snapshot changed during read");
                        Check(cache.ReadVerified(old, 0, new byte[2], 2) == -1, "stale version served");
                    }
                    Console.WriteLine("OK recursive pins, unchanged skip, stable handles, empty folders and read-only mounts");
                    server.Version = 3;
                    server.ChangeDuringRead = true;
                    cache.RequestSync();
                    Wait(cache);
                    Check(Content(cache) == "v2" && cache.PinStatus(Pin) == "Ошибка", "published changed response");
                    Check(Directory.GetFiles(account + ".offline", "blob-*.bin").Length == 1, "left partial file");
                    server.ChangeDuringRead = false;
                    server.GetCode = 404;
                    cache.RequestSync();
                    Wait(cache);
                    Check(Content(cache) == "v2" && cache.Pins.Single() == Pin, "a missing child erased the whole pin");
                    server.GetCode = 0;
                    server.Huge = true;
                    int before = server.Gets;
                    cache.RequestSync();
                    Wait(cache);
                    Check(server.Gets == before && cache.Status.Contains("лимита") && Content(cache) == "v2", "limit failure");
                    server.Huge = false;
                    server.Code = 503;
                    cache.RequestSync();
                    Wait(cache);
                    Check(Content(cache) == "v2", "transient server failure evicted copy");
                    cache.Disconnect();
                    Check(cache.OpenPinned(FilePath, cache.Find(FilePath).ETag, 2) == null, "offline serving");
                    Console.WriteLine("OK version change, missing child, disk limit and 503 preserve last complete snapshot");
                }
                using (var other = new OfflineStore(Path.Combine(root, "second"), dav))
                {
                    Check(other.Folders.Length == 0 && other.Pins.Length == 0 && Content(other) == null, "account isolation");
                }
                string orphan = Path.Combine(account + ".offline", "blob-" + Guid.NewGuid().ToString("N") + ".bin");
                string unknown = Path.Combine(account + ".offline", "unknown.bin");
                File.WriteAllText(orphan, "orphan");
                File.WriteAllText(unknown, "keep");
                using (var cache = new OfflineStore(account, dav))
                {
                    Check(cache.Owner && cache.LimitGiB == 1 && Content(cache) == "v2", "offline restart " + cache.Status);
                    Check(!File.Exists(orphan) && File.Exists(unknown), "cleanup touched unrelated file");
                    cache.Authorize(new [] { Grants[1] });
                    Wait(cache);
                    Check(cache.Pins.Length == 0 && Content(cache) == null && cache.UsedBytes == 0, "missing grant");
                    Check(Directory.GetFiles(account + ".offline", "blob-*.bin").Length == 0, "revoked blob retained");
                    server.Code = 0;
                    server.Version = 5;
                    cache.Authorize(Grants);
                    cache.TryDownload = (e, dest, cb) => { File.WriteAllText(dest, "v5"); cb(2, 2); return true; };
                    int before = server.Gets;
                    cache.Pin(Pin);
                    Wait(cache);
                    Check(Content(cache) == "v5" && before == server.Gets, "LAN was not used");
                    cache.TryDownload = (e, dest, cb) => { File.WriteAllText(dest, "bad"); return false; };
                    server.Version = 6;
                    cache.RequestSync();
                    Wait(cache);
                    Check(Content(cache) == "v6" && before + 1 == server.Gets, "LAN fallback");
                    Console.WriteLine("OK offline restart, account isolation, grant removal, LAN and DAV fallback");
                    server.Code = 403;
                    cache.RequestSync();
                    Wait(cache);
                    Check(cache.Pins.Length == 0 && Content(cache) == null, "403 didn't revoke");
                    server.Code = 0;
                    cache.TryDownload = null;
                    cache.Pin(Pin);
                    Wait(cache);
                    cache.RevokeAll();
                    Check(cache.Pins.Length == 0 && cache.UsedBytes == 0, "revoke all");
                    cache.Authorize(Grants);
                    using (var entered = new ManualResetEvent(false))
                    using (var release = new ManualResetEvent(false))
                    {
                        cache.TryDownload = (e, dest, cb) => {
                            File.WriteAllText(dest, "v6");
                            entered.Set();
                            release.WaitOne(5000);
                            cb(2, 2);
                            return true;
                        };
                        cache.Pin(Pin);
                        Check(entered.WaitOne(5000), "LAN callback missing");
                        cache.Clear();
                        release.Set();
                        Wait(cache);
                        Check(cache.Pins.Length == 0 && cache.UsedBytes == 0 && Content(cache) == null, "published after clear");
                    }
                    Check(File.ReadAllText(queued) == "pending" && File.Exists(unknown), "upload queue changed");
                    Console.WriteLine("OK rejection, clear during download, no changes to upload queue");
                }
                TestMount(root, dav, server);
            }
            ResumeTest(root);
            return 0;
        }
    }
}
