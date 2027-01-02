using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal static class AutoSwarmTests
    {
        internal static void Run() { LanShare.TestAutoSwarm(); }
    }

    internal sealed partial class LanShare
    {
        private sealed class AutoDirectory
        {
            internal volatile bool Private = true, Blocked, Broken;
            internal readonly string[] Roots = { "Фото" };
            internal int Calls;
            internal Reply Announce(Hub hub, string op, object body)
            {
                if (op == "folders") return new Reply { folders = Roots };
                if (op != "auto") return hub.Api(op, body);
                Interlocked.Increment(ref Calls);
                if (Broken) throw new IOException();
                var json = new JavaScriptSerializer();
                var args = json.Deserialize<Reply>(json.Serialize(body));
                if (!String.IsNullOrEmpty(args.address))
                {
                    hub.Address = args.address;
                    hub.Hash = args.fingerprint;
                    return new Reply { blocked = Blocked, folders = Roots, peers = Array.Empty<Reply>() };
                }
                return new Reply { folders = Roots, blocked = Blocked, peers = new[] {
                    new Reply { pair = hub.Pair, address = hub.Address, fingerprint = hub.Hash, folders = Roots }
                }};
            }
        }

        private LanShare(Hub hub, AutoDirectory directory, string cache) : this(hub)
        {
            trustedAddress = () => directory.Private ? IPAddress.Loopback : null;
            post = (op,body) => directory.Announce(hub, op, body);
            RestorePeers(cache, "test.invalid", "user");
            RestoreAuto();
        }

        private void WaitAuto(Func<bool> ready)
        {
            Assert(SpinWait.SpinUntil(() => {
                lock (gate) return !refreshing && ready();
            }, 12000), "AutoSwarm: " + AutoStatus);
        }

        internal static void TestAutoSwarm()
        {
            var directory = new AutoDirectory();
            var hub = new Hub();
            string folder = AppDomain.CurrentDomain.BaseDirectory;
            string source = Path.Combine(folder, "source"), receiver = Path.Combine(folder, "receiver");
            string copy = Path.Combine(folder, "copy.auto");
            string id;
            try
            {
                Assert(InRoots(directory.Roots, hub.File.Path) && !InRoots(directory.Roots, "/Фото2/x.bin") &&
                    !InRoots(directory.Roots, "/Фото/../x.bin") && !InRoots(directory.Roots, "/фото/x.bin"), "root boundaries");
                using (var original = new LanShare(hub, directory, source))
                {
                    Assert(!original.AutoEnabled && directory.Calls == 0, "opt-in required");
                    original.RefreshAuto();
                    original.WaitAuto(() => original.AvailableFolders.SequenceEqual(directory.Roots));
                    Assert(directory.Calls == 0, "settings preview registered device");
                    original.ConfigureAuto(true, directory.Roots, 32, false, DateTime.MinValue);
                    original.WaitAuto(() => original.autoHost != null && hub.Hash != null);
                    id = original.options.device;
                    Assert(Hex(id) && !Encoding.UTF8.GetString(File.ReadAllBytes(original.AutoFile)).Contains(id), "device not protected");
                }
                string oldHash = hub.Hash;
                using (var sender = new LanShare(hub, directory, source))
                using (var guest = new LanShare(hub, directory, receiver))
                {
                    sender.WaitAuto(() => sender.autoHost != null && hub.Hash != oldHash);
                    Assert(sender.options.device == id && sender.AutoRate == 32 && !sender.Busy, "restore consent / idle update");
                    guest.ConfigureAuto(true, Array.Empty<string>(), 0, false, DateTime.MinValue);
                    guest.WaitAuto(() => guest.autoPeers.Count == 1);
                    Assert(guest.autoHost == null && guest.Receivers(hub.File).Length == 1, "receive only");
                    var first = guest.autoPeers[0];
                    guest.RefreshAuto();
                    guest.WaitAuto(() => guest.autoPeers[0] == first);
                    Assert(guest.TryDownload(hub.File, copy, null) && hub.Tickets == 2 &&
                        File.ReadAllBytes(copy).SequenceEqual(hub.Data), "TLS / ticket per block");
                    CheckAutoStream(guest, hub, copy);
                    directory.Private = false;
                    Assert(!guest.TryRead(hub.File, 0, new byte[128], 128), "public network offered blocks");
                    sender.RefreshAuto();
                    sender.WaitAuto(() => sender.autoHost == null);
                    directory.Private = true;
                    sender.RefreshAuto();
                    sender.WaitAuto(() => sender.autoHost != null);
                    guest.RefreshAuto();
                    guest.WaitAuto(() => guest.autoPeers.Count == 1 && guest.autoPeers[0] != first);
                    Assert(first.Closed, "stale endpoint");
                    directory.Blocked = true;
                    guest.RefreshAuto();
                    guest.WaitAuto(() => guest.autoPeers.Count == 0);
                    directory.Blocked = false;
                    directory.Broken = true;
                    sender.RefreshAuto();
                    sender.WaitAuto(() => sender.autoHost == null);
                    directory.Broken = false;
                    sender.RefreshAuto();
                    sender.WaitAuto(() => sender.autoHost != null);
                    guest.RefreshAuto();
                    guest.WaitAuto(() => guest.autoPeers.Count != 0);
                    var page = new byte[128];
                    Assert(sender.options.device == id && guest.TryRead(hub.File, 0, page, page.Length) &&
                        page.SequenceEqual(hub.Data.Take(page.Length)), "portal recovery with renewed endpoint");
                    sender.ConfigureAuto(true, directory.Roots, 0, false, DateTime.UtcNow.AddHours(1));
                    sender.WaitAuto(() => sender.AutoPaused);
                    Assert(sender.autoHost == null, "upload despite pause");
                    sender.Stop();
                    guest.Stop();
                    Assert(!sender.Active && !guest.Active, "Stop kept auto-sharing");
                }
                using (var stopped = new LanShare(hub, directory, source))
                    Assert(!stopped.AutoEnabled, "automatic restart after Stop");
                using (var stranger = new LanShare(hub))
                {
                    stranger.RestorePeers(source, "test.invalid", "another-user");
                    stranger.RestoreAuto();
                    Assert(stranger.options.device == null, "device registration leaked across accounts");
                }
                Console.WriteLine("OK AutoSwarm opt-in, DPAPI, TLS restart, grant per block, renewal, private network, revocation, portal loss and pause");
            }
            finally
            {
                ForgetTrust(source);
                ForgetTrust(receiver);
                File.Delete(copy);
            }
        }
    }
}
