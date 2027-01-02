using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed partial class LanShare
    {
        private sealed class TrustedFixture
        {
            internal volatile bool Local = true;
            internal bool AllowSecond = true;
            internal int Lookups;
        }

        private LanShare(Hub a, Hub b, string cache, TrustedFixture registry) : this(a,b)
        {
            var send = post;
            post = (op,body) => {
                if (op != "locate") return send(op,body);
                var json = new JavaScriptSerializer();
                var keys = json.Deserialize<System.Collections.Generic.Dictionary<string,string[]>>(json.Serialize(body))["pairs"];
                Interlocked.Increment(ref registry.Lookups);
                return new Reply { peers = new[] {a,b}.Where(h => keys.Contains(h.Pair) && (h != b || registry.AllowSecond))
                    .Select(h => new Reply {address=h.Address, fingerprint=h.Hash, pair=h.Pair}).ToArray() };
            };
            direct = (local,remote) => registry.Local && IPAddress.IsLoopback(remote);
            RestorePeers(cache,"test.invalid","user");
        }

        private static void CheckRecovery()
        {
            var json = new JavaScriptSerializer();
            byte[] unicode = Encoding.UTF8.GetBytes(json.Serialize(new { path="/Фото/Тест" }));
            foreach (int length in new[]{unicode.Length,-1})
                using (var stream = new MemoryStream(unicode))
                    Assert(ReadReply(json,stream,length,unicode.Length).path=="/Фото/Тест","UTF-8 reply");
            foreach (int length in new[]{unicode.Length,-1})
            {
                bool rejected = false;
                try { using (var stream=new MemoryStream(unicode)) ReadReply(json,stream,length,unicode.Length-1); }
                catch (InvalidDataException) { rejected=true; }
                Assert(rejected,"UTF-8 reply exceeded byte cap");
            }

            var a = new Hub();
            var b = new Hub { Pair = new string('c', 64), Code = "0001234568" };
            var registry = new TrustedFixture();
            string cache = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"trusted");
            try
            {
                using (var left = new LanShare(a))
                using (var right = new LanShare(b))
                {
                    using (var original = new LanShare(a,b,cache,registry))
                    {
                        original.Join(left.StartHost(IPAddress.Loopback));
                        original.Join(right.StartHost(IPAddress.Loopback));
                        Assert(original.PeerCount==2 && !Encoding.UTF8.GetString(File.ReadAllBytes(cache+".lan")).Contains(a.Pair),
                            "pair not protected");
                    }
                    using (var restored = new LanShare(a,b,cache,registry))
                    {
                        Assert(SpinWait.SpinUntil(() => {
                            lock (restored.gate)
                                return registry.Lookups>0 && !restored.locating && restored.peers.Count==2 &&
                                    restored.peers.All(p => !p.Searching && !p.Offline);
                        },10000),"restore two trusted hosts");
                        registry.Local=false;
                        restored.Discover(null);
                        Assert(restored.Receivers(a.File).Length==0,"using disconnected network");
                        registry.Local=true;
                        restored.Discover(null);
                        Assert(restored.Receivers(a.File).Length==2,"network reconnect");
                        byte[] bytes = new byte[128];
                        Assert(restored.TryRead(a.File,0,bytes,bytes.Length) && bytes.SequenceEqual(a.Data.Take(bytes.Length)),
                            "read after restart");
                        registry.AllowSecond=false;
                        restored.Discover(null);
                        Assert(restored.PeerCount==1 && restored.PeerNames[0]==a.Address,"dropped the wrong source");
                        restored.Stop();
                        Assert(!File.Exists(cache+".lan"),"stop retained pair tokens");
                    }
                }
            }
            finally { ForgetTrust(cache); }
            Console.WriteLine("OK DPAPI restart with two pinned TLS hosts, rediscovery after network loss, expiry and bounded UTF-8 replies");
        }
    }
}
