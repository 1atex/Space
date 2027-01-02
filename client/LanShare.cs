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
    // Explicit, single-peer and scoped to one mount. Secrets and certificates
    // are never saved in the Space profile. Nothing listens before Host().
    internal sealed partial class LanShare : IDisposable
    {
        private readonly object gate = new object();
        private readonly Func<string,object,Reply> post;
        private readonly Func<string,string,long,Stream> open;
        private readonly Action<Entry,long,Stream,byte[],Action<long,long>> resume;
        private readonly Func<IPAddress,IPAddress,bool> direct = Direct;
        private readonly Func<string,IPEndPoint> parse = ParseAddress;
        private readonly OfflineStore offline;
        private Session active;
        private bool disposed;
        private int epoch;

        private sealed class Session : IDisposable
        {
            internal string Code, Fingerprint, Pair;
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
                    if (Closed || Clients.Count >= 4) return false;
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

        internal LanShare(string server, string username, string password, OfflineStore offline)
        {
            AccountApi.Validate(server, username);
            this.offline = offline;
            open = offline.OpenPinned;
            resume = offline.Source.ResumePin;
            post = (op, body) => Post(server, username, password, op, body);
            offline.TryDownload = TryDownload;
        }

        internal bool Active { get { lock (gate) return active != null; } }
        internal bool Hosting { get { lock (gate) return active != null && active.Listener != null; } }
        internal string Code
        {
            get
            {
                lock (gate)
                    return active == null || DateTime.UtcNow >= active.CodeUntil ? "" : active.Code ?? "";
            }
        }

        internal string Status
        {
            get
            {
                lock (gate)
                {
                    if (active == null) return Lang.T("Локальный обмен выключен", "Local sharing off");
                    bool host = active.Listener != null;
                    if (host && !String.IsNullOrEmpty(active.Code))
                        return Code == "" ? Lang.T("Код истёк или уже использован", "Code expired or already used") : Lang.T("Ожидание подключения", "Waiting for connection");
                    string state = host ? Lang.T("Раздача в локальной сети", "Sharing on the local network") : Lang.T("Получение в локальной сети", "Receiving on the local network");
                    long bytes = Interlocked.Read(ref active.Bytes);
                    return bytes == 0 ? state : state + " · " + (bytes / 1048576.0).ToString("0.#") + Lang.T(" МиБ", " MiB");
                }
            }
        }

        private int Reset(bool dispose)
        {
            Session old;
            int current;
            lock (gate)
            {
                if (dispose) disposed = true;
                old = active; active = null;
                current = ++epoch;
            }
            if (old != null) old.Dispose();
            return current;
        }

        internal void Stop() { Reset(false); }

        public void Dispose()
        {
            if (offline != null && offline.TryDownload == TryDownload) offline.TryDownload = null;
            Reset(true);
        }

        private void Publish(Session session, int expected)
        {
            lock (gate)
            {
                if (disposed || epoch != expected) throw new OperationCanceledException();
                session.Expiry = new Timer(delegate {
                    lock (gate)
                    {
                        if (active != session) return;
                        active = null;
                    }
                    session.Dispose();
                }, null, session.Listener != null ? 10 * 60 * 1000 : 8 * 60 * 60 * 1000, Timeout.Infinite);
                active = session;
            }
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
            int current = Reset(false);
            var session = new Session();
            try
            {
                session.Certificate = IssueCertificate();
                session.Fingerprint = Fingerprint(session.Certificate);
                session.Listener = new TcpListener(ip, 0) { ExclusiveAddressUse = true };
                session.Listener.Start(4);
                session.Address = (IPEndPoint)session.Listener.LocalEndpoint;
                var result = post("open", new { fingerprint = session.Fingerprint, address = session.Address.ToString() });
                if (!IsCode(result.code)) throw new InvalidDataException();
                session.Code = result.code;
                session.CodeUntil = DateTime.UtcNow.AddMinutes(10);
                Publish(session, current);
                new Thread(() => Accept(session)) { IsBackground = true, Name = "Space LAN" }.Start();
                return result.code;
            }
            catch (Exception)
            {
                session.Dispose();
                throw new InvalidOperationException(Lang.T("Не удалось начать раздачу. Проверьте сеть и версию сервера Veldisk.", "Could not start sharing. Check your network and Veldisk server version."));
            }
        }

        internal void Join(string code)
        {
            code = (code ?? "").Replace(" ", "").Replace("-", "");
            if (!IsCode(code)) throw new InvalidOperationException(Lang.T("Введите 10 цифр с другого компьютера.", "Enter the 10 digits from the other PC."));
            int current = Reset(false);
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
                Publish(session, current);
            }
            catch (Exception)
            {
                session.Dispose();
                throw new InvalidOperationException(session.Address == null
                    ? Lang.T("Проверьте код и сервер Veldisk. Код действует 10 минут и используется один раз.", "Check the code and Veldisk server. Codes are single-use and expire in 10 minutes.")
                    : Lang.T("Второй ПК недоступен. Проверьте, что оба ПК в одной локальной сети, и создайте новый код.", "Can't reach the other PC. Make sure both PCs are on the same local network and get a new code."));
            }
        }
    }
}
