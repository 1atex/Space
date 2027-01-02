using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed partial class LanShare
    {
        private string trustFile;
        private byte[] entropy;

        private sealed class Trusted
        {
            public string pair { get; set; }
            public string fingerprint { get; set; }
            public string address { get; set; }
            public long expiry { get; set; }
        }

        internal static void ForgetTrust(string cache)
        {
            if (String.IsNullOrEmpty(cache)) return;
            try { File.Delete(cache + ".lan"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try { File.Delete(cache + ".lan.auto"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Called with gate held. Neither account passwords nor the host private key
        // are persisted. A full disk must not prevent stopping the listener.
        private void SavePeers()
        {
            if (trustFile == null) return;
            string temp = trustFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (peers.Count == 0) { File.Delete(trustFile); return; }
                var list = new List<Trusted>();
                foreach (var peer in peers)
                    list.Add(new Trusted { pair = peer.Pair, fingerprint = peer.Fingerprint,
                        address = peer.Name, expiry = peer.Until.Ticks });
                byte[] raw = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(list));
                try
                {
                    File.WriteAllBytes(temp, ProtectedData.Protect(raw, entropy, DataProtectionScope.CurrentUser));
                }
                finally { Array.Clear(raw, 0, raw.Length); }
                if (File.Exists(trustFile)) File.Replace(temp, trustFile, null);
                else File.Move(temp, trustFile);
            }
            catch (Exception)
            {
                try { File.Delete(temp); } catch (Exception) { }
                try { File.Delete(trustFile); } catch (Exception) { }
            }
        }

        private void RestorePeers(string cache, string server, string username)
        {
            if (String.IsNullOrEmpty(cache)) return;
            trustFile = cache + ".lan";
            entropy = Encoding.UTF8.GetBytes("Veldisk LAN 1\n" + server + "\n" + username);
            if (!File.Exists(trustFile)) return;
            try
            {
                if (new FileInfo(trustFile).Length > 16384) throw new InvalidDataException();
                var raw = ProtectedData.Unprotect(File.ReadAllBytes(trustFile), entropy, DataProtectionScope.CurrentUser);
                Trusted[] saved;
                try { saved = new JavaScriptSerializer().Deserialize<Trusted[]>(Encoding.UTF8.GetString(raw)); }
                finally { Array.Clear(raw, 0, raw.Length); }
                if (saved == null || saved.Length > MaxPeers) throw new InvalidDataException();
                lock (gate)
                {
                    var now = DateTime.UtcNow;
                    foreach (var record in saved)
                    {
                        if (record == null || record.expiry <= now.Ticks || record.expiry > now.AddHours(LeaseHours).Ticks ||
                            !Hex(record.pair) || !Hex(record.fingerprint)) continue;
                        var peer = new Session { Pair = record.pair, Fingerprint = record.fingerprint,
                            Address = parse(record.address), Searching = true };
                        AddPeer(peer, new DateTime(record.expiry, DateTimeKind.Utc));
                    }
                    if (peers.Count == 0) { SavePeers(); return; }
                    ThreadPool.QueueUserWorkItem(Discover);
                }
            }
            catch (Exception)
            {
                Reset(false);
            }
        }

        private Timer discovery;
        private bool locating;

        private void StopDiscovery()
        {
            if (discovery != null) discovery.Dispose();
            discovery = null;
        }

        // Copy the bounded list under the lock. Neither portal requests nor TLS
        // handshakes may block the settings window or an Explorer read.
        private void Discover(object state)
        {
            Session[] snapshot;
            lock (gate)
            {
                if (disposed || locating || peers.Count == 0) return;
                snapshot = peers.ToArray();
                locating = true;
            }
            try
            {
                Reply reply;
                try { reply = post("locate", new { pairs = Array.ConvertAll(snapshot, p => p.Pair) }); }
                catch (Exception)
                {
                    lock (gate) foreach (var session in snapshot)
                        if (!session.Closed) session.Offline = true;
                    return;
                }
                if (reply == null || reply.peers == null || reply.peers.Length > MaxPeers) return;
                foreach (var session in snapshot)
                {
                    if (session.Closed) continue;
                    var match = Array.Find(reply.peers, p => p != null && p.pair == session.Pair &&
                        p.fingerprint == session.Fingerprint && p.address == session.Name);
                    if (match == null)
                    {
                        lock (gate)
                        {
                            if (!peers.Remove(session)) continue;
                            if (peers.Count == 0) StopDiscovery();
                            SavePeers();
                        }
                        session.Dispose();
                        continue;
                    }
                    // Do not open a second connection if the peer is already in use.
                    lock (session.Clients) if (session.Clients.Count != 0) continue;
                    bool available = false;
                    try { using (Connect(session)) available = true; }
                    catch (Exception) { }
                    lock (gate)
                    {
                        if (session.Closed || !peers.Contains(session)) continue;
                        session.Searching = false;
                        if (available)
                        {
                            if (session.Offline) session.Miss = null;
                            session.Retry = DateTime.MinValue;
                        }
                        else session.Retry = DateTime.UtcNow.AddSeconds(15);
                        session.Offline = !available;
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    foreach (var session in snapshot) session.Searching = false;
                    locating = false;
                }
            }
        }
    }
}
