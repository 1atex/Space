using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;

namespace SpaceDrive
{
    internal sealed partial class LanShare
    {
        private static void CheckSwarmControls()
        {
            using (var busy = new Session { Speed = 10L << 20 })
            using (var quick = new Session { Speed = 8L << 20 })
            using (var equal = new Session { Speed = 8L << 20 })
            using (var fresh = new Session())
            using (var client = new TcpClient())
            {
                Assert(busy.Track(client), "load fixture failed");
                var candidates = new [] { fresh, busy, quick, equal };
                Rank(candidates);
                Assert(candidates[0] == quick && candidates[1] == equal && candidates[2] == busy && candidates[3] == fresh,
                    "bandwidth/load ranking or stable tie order");
                busy.Forget(client);
                Rank(candidates);
                Assert(candidates[0] == busy, "idle source not preferred");
            }
            using (var sender = new LanShare(new Hub()))
            using (var session = new Session { Auto = true })
            using (var data = new MemoryStream(new byte[512 << 10]))
            {
                sender.options.rate = 1;
                var elapsed = Stopwatch.StartNew();
                sender.SendFile(session, data, Stream.Null, new byte[BufferSize], data.Length);
                Assert(elapsed.ElapsedMilliseconds >= 375 && sender.LanSent == data.Length, "Auto upload cap");
            }
            Console.WriteLine("OK Swarm source ranking by bandwidth and concurrent load, stable ties and upload cap");
        }

        private static void CheckAutoStream(LanShare guest, Hub hub, string copy)
        {
            var source = guest.autoPeers.Single();
            TcpClient socket = null;
            int count = 0;
            File.Delete(copy);
            Assert(guest.TryDownload(hub.File, copy, (done, size) => {
                lock (source.Clients)
                {
                    if (socket == null) socket = source.Clients.Single();
                    Assert(source.Clients.Single() == socket, "changed TLS transport between blocks");
                    count++;
                }
            }) && count == 2 && File.ReadAllBytes(copy).SequenceEqual(hub.Data), "Auto TLS reuse");
            File.Delete(copy);
            hub.Cut = true;
            hub.Restart = -1;
            int before = hub.Tickets;
            Assert(guest.TryDownload(hub.File, copy, null) && hub.Restart == RemoteBlock &&
                hub.Tickets - before == 3 && File.ReadAllBytes(copy).SequenceEqual(hub.Data), "Auto interrupted retry");
            File.Delete(copy);
            int opens = hub.Opens;
            Assert(!guest.TryDownload(hub.File, copy, (done, size) => {
                if (done == RemoteBlock) hub.NoAccess = true;
            }) && !File.Exists(copy) && hub.Opens == opens + 1, "access revoked between blocks");
            hub.NoAccess = false;
            source.Miss = null;
            source.Retry = DateTime.MinValue;
            Console.WriteLine("OK active AutoSwarm TLS reuse, fresh grants, interruption and midstream revocation");
        }
    }
}
