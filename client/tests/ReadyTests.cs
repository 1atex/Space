using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed partial class Dav
    {
        internal Dav(int port)
        {
            origin = "http://127.0.0.1:" + port;
            authorization = "Basic dGVzdDp0ZXN0";
        }
    }

    internal static class ReadyTests
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new Exception(step);
        }

        static void Main(string[] args)
        {
            const string root = "/Shared/Album", item = root + "/upload.bin";
            var cache = Path.Combine(args[0], "cache");
            string[] users = { "reader" };
            string file, session;
            using (var server = new Fixture())
            {
                var dav = new Dav(server.Port);
                using (var storage = new Storage(dav, cache))
                {
                    storage.Paused = true;
                    storage.Create(item);
                    storage.Write(item, 0, new byte[11], 11);
                    bool rejected = false;
                    try { storage.CaptureFolder(root, users); }
                    catch (IOException) { rejected = true; }
                    Check(rejected, "Open writer was included");
                    storage.Commit(item);
                    var batch = storage.CaptureFolder(root, users);
                    Check(batch.files.Count == 2 && batch.dirs.Contains(root + "/Empty"), "Incomplete listing");
                    session = batch.files.Single(f => f.path == item).session;
                    Check(session.Length == 48 && batch.files.Any(f => f.etag == "\"1\""), "Missing session or version");
                    var job = ReadyJob.Save(cache + ".ready", batch);
                    file = job.FileName;
                    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(item), "Plaintext path persisted");
                    long bytes;
                    Check(storage.FolderPending(root, out bytes) == 1 && bytes == 11, "Pending bytes");
                    Check(storage.FolderPending(root + "s", out bytes) == 0, "Cross-folder match");
                    Check(!storage.EnterEco(), "Queued upload must stay awake");
                    storage.PlanUpload(item, true, null, false);
                    storage.RetryFolderErrors(root);
                    Check(storage.TransfersNow().Single().Held, "Manual pause cleared");
                }
                using (var storage = new Storage(dav, cache))
                {
                    var job = ReadyJob.Load(file);
                    var payload = job.Payload();
                    var batch = new JavaScriptSerializer().Deserialize<ReadyManifest>(Encoding.UTF8.GetString(payload));
                    Check(batch.id == Path.GetFileNameWithoutExtension(file) && batch.path == root &&
                        batch.members.Single() == "reader", "Restart lost request identity");
                    Check(storage.CaptureFolder(root, users).files.Single(f => f.path == item).session == session,
                        "Session changed on restart");
                    server.Version++;
                    Check(storage.CaptureFolder(root, users).files.Any(f => f.etag == "\"2\"") &&
                        payload.SequenceEqual(job.Payload()), "Immutable snapshot changed");
                    File.Delete(file);
                }
            }
            Check(Storage.LocalDiskFull(new IOException("full", unchecked((int)0x80070070))), "Windows disk full");
            Check(!Storage.LocalDiskFull(new IOException("network")), "Unrelated I/O");
            Check(Storage.UploadBufferSize(65536) == 65536 && Storage.UploadBufferSize(65537) == 131072 &&
                Storage.UploadBufferSize(1 << 21) == (1 << 21), "Chunk size classes");
            Console.WriteLine("OK Ready snapshot, DPAPI, closed writers, versions, empty directories, retry and restart");
        }
    }
}
