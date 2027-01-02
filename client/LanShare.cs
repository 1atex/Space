using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace SpaceDrive
{
    internal sealed partial class LanShare : IDisposable
    {
        private readonly object gate = new object();
        private readonly Func<string,object,Reply> post;
        private readonly Func<string,string,long,Stream> open;
        private readonly Func<IPAddress,IPAddress,bool> direct = Direct;
        private readonly Func<string,IPEndPoint> parse = ParseAddress;
        private readonly OfflineStore offline;
        private bool pending;
        private bool disposed;
        private int epoch;

        private sealed class Session : IDisposable
        {
            internal string Code, Fingerprint, Pair, Name;
            internal int Guests;
            internal bool Searching, Offline;
            internal bool Auto;
            internal string[] Folders;
            internal long Speed;
            internal DateTime Until;
            internal IPEndPoint Address;
            internal DateTime CodeUntil;
            internal TcpListener Listener;
            internal X509Certificate2 Certificate;
            internal Timer Expiry;
            internal volatile bool Closed;
            internal readonly object Reader = new object();
            internal RemoteFile Current;
            internal readonly HashSet<TcpClient> Clients = new HashSet<TcpClient>();
            internal DateTime Retry, MissUntil;
            internal string Miss;
            internal long Bytes;

            internal bool Track(TcpClient client)
            {
                lock (Clients)
                {
                    if (Closed || Clients.Count >= 8) return false;
                    Clients.Add(client);
                    return true;
                }
            }

            internal void Forget(TcpClient client)
            {
                lock (Clients) Clients.Remove(client);
            }

            public void Dispose()
            {
                lock (Clients)
                {
                    if (Closed) return;
                    Closed = true;
                    if (Expiry != null) Expiry.Dispose();
                    if (Listener != null) Listener.Stop();
                    foreach (var client in Clients) client.Close();
                    Clients.Clear();
                    if (Certificate != null) Certificate.Dispose();
                }
                // Do not block a settings click on DNS, a TLS handshake or disk IO.
                if (Monitor.TryEnter(Reader))
                {
                    try { if (Current != null) Current.Dispose(); Current = null; }
                    finally { Monitor.Exit(Reader); }
                }
            }
        }

        internal LanShare(string server, string username, string password, OfflineStore offline, string trustRoot = null)
        {
            AccountApi.Validate(server, username);
            this.offline = offline;
            open = offline.OpenPinned;
            post = (op, body) => Post(server, username, password, op, body);
            RestorePeers(trustRoot,server,username);
            RestoreAuto();
            offline.TryDownload = TryDownload;
        }

        private readonly List<Session> peers = new List<Session>();
        private Session host;
        private const int MaxPeers = 8;
        private const int LeaseHours = 8;

        internal bool Active { get { lock (gate) return host != null || peers.Count > 0 || AutoEnabled; } }
        internal bool Hosting { get { lock (gate) return host != null; } }
        internal string HostAddress { get { lock (gate) return host == null ? "" : host.Address.Address.ToString(); } }
        internal int HostGuests { get { lock (gate) return host == null ? 0 : host.Guests; } }
        internal bool Sharing { get { return HostGuests > 0; } }
        internal int PeerCount { get { lock (gate) return peers.Count; } }
        internal bool CanJoin { get { return PeerCount < MaxPeers; } }
        internal bool Busy
        {
            get
            {
                lock (gate)
                {
                    if (host != null || pending) return true;
                    if (autoHost != null)
                        lock (autoHost.Clients) if (autoHost.Clients.Count > 0) return true;
                    foreach (Session peer in autoPeers)
                        lock (peer.Clients) if (peer.Clients.Count > 0) return true;
                    foreach (Session peer in peers)
                        lock (peer.Clients) if (peer.Clients.Count > 0) return true;
                    return false;
                }
            }
        }

        internal string[] PeerNames
        {
            get
            {
                lock (gate)
                {
                    var names = new string[peers.Count];
                    for (int i = 0; i < names.Length; i++) names[i] = peers[i].Name;
                    return names;
                }
            }
        }

        internal string PeerStatus(string name)
        {
            lock (gate)
            {
                foreach (var peer in peers)
                {
                    if (peer.Name != name) continue;
                    if (peer.Searching) return Lang.T("Поиск", "Looking up");
                    if (peer.Offline) return Lang.T("Нет связи", "Offline");
                    if (peer.Retry > DateTime.UtcNow) return Lang.T("Пауза", "Retrying");
                    long bytes = Interlocked.Read(ref peer.Bytes);
                    return bytes == 0 ? Lang.T("Ожидание", "Ready") : Amount(bytes);
                }
                return "";
            }
        }

        private static string Amount(long bytes)
        {
            return (bytes / 1048576.0).ToString("0.#") + Lang.T(" МиБ", " MiB");
        }

        internal string Code
        {
            get
            {
                lock (gate)
                    return host == null || DateTime.UtcNow >= host.CodeUntil ? "" : host.Code ?? "";
            }
        }

        internal string Status
        {
            get
            {
                lock (gate)
                {
                    if (host == null && peers.Count == 0) return AutoEnabled ? AutoStatus : Lang.T("Локальный обмен выключен", "Local sharing off");
                    string state = "";
                    if (host != null)
                    {
                        if (host.Guests > 0)
                            state = Lang.T("Раздача ", "Sharing ") + Amount(Interlocked.Read(ref host.Bytes));
                        else state = Lang.T("Ожидание подключения", "Waiting for connection");
                    }
                    if (peers.Count > 0)
                    {
                        long received = 0;
                        foreach (var peer in peers) received += Interlocked.Read(ref peer.Bytes);
                        if (state.Length > 0) state += "  ·  ";
                        state += Lang.T("Источники ", "Sources ") + peers.Count + "  ·  " + Amount(received);
                    }
                    return state;
                }
            }
        }

        private Session[] Receivers(Entry entry)
        {
            if (entry == null || entry.IsDir || entry.Size <= 0 || !StrongTag(entry.ETag))
                return Array.Empty<Session>();
            lock (gate)
            {
                int capacity = Math.Min(MaxPeers, peers.Count + autoPeers.Count);
                if (capacity == 0) return Array.Empty<Session>();
                var now = DateTime.UtcNow;
                Session[] result = null;
                int count = 0;
                for (int i = 0; i < peers.Count + autoPeers.Count && count < capacity; i++)
                {
                    var peer = i < peers.Count ? peers[i] : autoPeers[i - peers.Count];
                    if (peer.Closed || peer.Until <= now || peer.Retry > now ||
                        (peer.Miss == entry.Path && peer.MissUntil > now) ||
                        (peer.Auto && !InRoots(peer.Folders, entry.Path))) continue;
                    if (result == null) result = new Session[capacity];
                    result[count++] = peer;
                }
                if (result == null) return Array.Empty<Session>();
                if (count != result.Length) Array.Resize(ref result, count);
                return result;
            }
        }

        internal void Forget(string name)
        {
            Session old;
            lock (gate)
            {
                old = peers.Find(p => p.Name == name);
                if (old == null) return;
                peers.Remove(old);
                if (peers.Count == 0) StopDiscovery();
                SavePeers();
            }
            old.Dispose();
        }

        private void Reset(bool dispose)
        {
            Session[] old;
            Session sharing;
            lock (gate)
            {
                if (disposed) return;
                if (dispose) disposed = true;
                StopAuto(dispose);
                sharing = host;
                host = null;
                old = peers.ToArray();
                peers.Clear();
                StopDiscovery();
                ++epoch;
                if (!dispose) SavePeers();
            }
            if (sharing != null) sharing.Dispose();
            foreach (var peer in old) peer.Dispose();
        }

        internal void Stop() { Reset(false); }

        public void Dispose()
        {
            if (offline != null && offline.TryDownload == TryDownload) offline.TryDownload = null;
            Reset(true);
        }

        private void Expire(object value)
        {
            var session = (Session)value;
            lock (gate)
            {
                if (host == session) host = null;
                else if (peers.Remove(session))
                {
                    if (peers.Count == 0) StopDiscovery();
                    SavePeers();
                }
                else return;
            }
            session.Dispose();
        }

        private void AddPeer(Session session, DateTime until)
        {
            session.Until = until;
            session.Name = session.Address.ToString();
            session.Expiry = new Timer(Expire, session, Math.Max(1L,(long)(until-DateTime.UtcNow).TotalMilliseconds), Timeout.Infinite);
            peers.Add(session);
            if (discovery == null) discovery = new Timer(Discover, null, 30000, 30000);
        }

        private bool AcceptCode(Session session, string code)
        {
            lock (gate)
            {
                if (session != host || session.Code != code || DateTime.UtcNow >= session.CodeUntil) return false;
                session.Code = null;
                if (session.Guests++ == 0)
                    session.Expiry.Change(LeaseHours * 3600000, Timeout.Infinite);
                return true;
            }
        }

        private bool Serving(Session session)
        {
            lock (gate) return session.Auto ? autoHost == session && !AutoPaused : host == session && session.Guests > 0;
        }

        internal string Host(string ipv4)
        {
            if (Array.IndexOf(Addresses(), ipv4) < 0)
                throw new InvalidOperationException(Lang.T("Выберите локальный адрес этого компьютера.", "Choose this PC's local address."));
            return StartHost(IPAddress.Parse(ipv4));
        }

        private static string Fingerprint(X509Certificate certificate)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(certificate.GetRawCertData())).Replace("-", "").ToLowerInvariant();
        }

        private static X509Certificate2 IssueCertificate()
        {
            using (var key = new RSACng(2048))
            {
                var request = new CertificateRequest("CN=Space LAN", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
                var now = DateTimeOffset.UtcNow;
                using (var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(9)))
                {
                    // Schannel on .NET Framework needs a user key container.
                    // No PersistKeySet, no certificate store or system trust changes.
                    byte[] pfx = cert.Export(X509ContentType.Pfx);
                    try { return new X509Certificate2(pfx); }
                    finally { Array.Clear(pfx, 0, pfx.Length); }
                }
            }
        }

        private string StartHost(IPAddress ip)
        {
            Session existing;
            int current;
            lock (gate)
            {
                if (disposed || pending) throw new InvalidOperationException();
                existing = host;
                if (existing != null && !existing.Address.Address.Equals(ip))
                    throw new InvalidOperationException(Lang.T("Остановите обмен перед сменой адреса.", "Stop sharing before switching addresses."));
                if (existing != null && Code.Length != 0) return Code;
                current = epoch;
                pending = true;
            }
            var session = existing ?? new Session();
            try
            {
                if (existing == null)
                {
                    session.Certificate = IssueCertificate();
                    session.Fingerprint = Fingerprint(session.Certificate);
                    session.Listener = new TcpListener(ip, 0) { ExclusiveAddressUse = true };
                    session.Listener.Start(8);
                    session.Address = (IPEndPoint)session.Listener.LocalEndpoint;
                }
                var result = post("open", new { fingerprint = session.Fingerprint, address = session.Address.ToString() });
                if (!IsCode(result.code)) throw new InvalidDataException();
                lock (gate)
                {
                    if (disposed || current != epoch || host != existing) throw new OperationCanceledException();
                    session.Code = result.code;
                    session.CodeUntil = DateTime.UtcNow.AddMinutes(10);
                    if (existing == null)
                    {
                        session.Expiry = new Timer(Expire, session, 10 * 60 * 1000, Timeout.Infinite);
                        new Thread(() => Accept(session)) { IsBackground = true, Name = "Space LAN" }.Start();
                        host = session;
                    }
                    else if (session.Guests == 0) session.Expiry.Change(10 * 60 * 1000, Timeout.Infinite);
                }
                return result.code;
            }
            catch (Exception)
            {
                if (existing == null) session.Dispose();
                throw new InvalidOperationException(Lang.T("Не удалось начать раздачу. Проверьте сеть и версию сервера Veldisk.", "Could not start sharing. Check your network and Veldisk server version."));
            }
            finally { lock (gate) pending = false; }
        }

        internal void Join(string code)
        {
            code = (code ?? "").Replace(" ", "").Replace("-", "");
            if (!IsCode(code)) throw new InvalidOperationException(Lang.T("Введите 10 цифр с другого компьютера.", "Enter the 10 digits from the other PC."));
            int current;
            lock (gate)
            {
                if (disposed || pending) throw new InvalidOperationException();
                if (peers.Count >= MaxPeers) throw new InvalidOperationException(Lang.T("Уже добавлено 8 источников.", "All eight source slots are in use."));
                pending = true;
                current = epoch;
            }
            var session = new Session();
            try
            {
                var result = post("join", new { code = code });
                if (!Hex(result.fingerprint) || !Hex(result.pair)) throw new InvalidDataException();
                session.Address = parse(result.address);
                session.Fingerprint = result.fingerprint;
                session.Pair = result.pair;
                // Return only the consumed code to its issuer over the pinned
                // channel. Never disclose the pair credential to the other PC.
                using (var peer = Connect(session))
                {
                    var hello = new byte[65];
                    System.Text.Encoding.ASCII.GetBytes(code, 0, code.Length, hello, 0);
                    hello[64] = 2;
                    peer.Stream.Write(hello, 0, hello.Length);
                    if (peer.Stream.ReadByte() != 1) throw new InvalidDataException();
                }
                Session replaced;
                lock (gate)
                {
                    if (disposed || epoch != current) throw new OperationCanceledException();
                    replaced = peers.Find(p => p.Fingerprint == session.Fingerprint || p.Address.Equals(session.Address));
                    if (replaced != null) peers.Remove(replaced);
                    AddPeer(session, DateTime.UtcNow.AddHours(LeaseHours));
                    SavePeers();
                }
                if (replaced != null) replaced.Dispose();
            }
            catch (Exception)
            {
                session.Dispose();
                throw new InvalidOperationException(session.Address == null
                    ? Lang.T("Проверьте код и сервер Veldisk. Код действует 10 минут и используется один раз.", "Check the code and Veldisk server. Codes are single-use and expire in 10 minutes.")
                    : Lang.T("Второй ПК недоступен. Проверьте, что оба ПК в одной локальной сети, и создайте новый код.", "Can't reach the other PC. Make sure both PCs are on the same local network and get a new code."));
            }
            finally { lock (gate) pending = false; }
        }
    }
}
