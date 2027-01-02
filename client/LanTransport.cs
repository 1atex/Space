using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SpaceDrive
{
    internal sealed partial class LanShare
    {
        private const int RemoteBlock = 2 << 20;
        private const int BufferSize = 64 << 10;
        private const int IoTimeout = 5000;

        private sealed class Peer : IDisposable
        {
            internal readonly SslStream Stream;
            private readonly Session session;
            private readonly TcpClient client;

            internal Peer(Session session, TcpClient client, bool host)
            {
                this.session = session;
                this.client = client;
                client.NoDelay = true;
                client.SendTimeout = client.ReceiveTimeout = IoTimeout;
                Stream = host ? new SslStream(client.GetStream()) :
                    new SslStream(client.GetStream(), false, (sender, cert, chain, errors) =>
                        cert != null && Fingerprint(cert) == session.Fingerprint);
                Stream.ReadTimeout = Stream.WriteTimeout = IoTimeout;
                using (var deadline = new Timer(delegate { client.Close(); }, null, 3000, Timeout.Infinite))
                {
                    if (host) Stream.AuthenticateAsServer(session.Certificate, false, SslProtocols.Tls12, false);
                    else Stream.AuthenticateAsClient("space-peer", null, SslProtocols.Tls12, false);
                }
            }

            internal bool StillLocal(LanShare lan)
            {
                var local = ((IPEndPoint)client.Client.LocalEndPoint).Address;
                var remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                return local.Equals(lan.trustedAddress()) && lan.direct(local, remote);
            }

            public void Dispose()
            {
                session.Forget(client);
                client.Close();
                try { Stream.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
            }
        }

        private Peer Connect(Session session)
        {
            var endpoint = session.Address;
            if (!direct(null, endpoint.Address)) throw new InvalidDataException();
            var tcp = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                if (!session.Track(tcp)) throw new IOException();
                if (session.Auto)
                {
                    IPAddress local = trustedAddress();
                    if (local == null || !direct(local, endpoint.Address)) throw new InvalidDataException();
                    tcp.Client.Bind(new IPEndPoint(local, 0));
                }
                var pending = tcp.BeginConnect(endpoint.Address, endpoint.Port, null, null);
                using (var ready = pending.AsyncWaitHandle)
                {
                    if (!ready.WaitOne(1200)) throw new TimeoutException();
                    tcp.EndConnect(pending);
                }
                if (!direct(((IPEndPoint)tcp.Client.LocalEndPoint).Address, endpoint.Address))
                    throw new InvalidDataException();
                return new Peer(session, tcp, false);
            }
            catch
            {
                session.Forget(tcp);
                tcp.Close();
                throw;
            }
        }

        private void Accept(Session session)
        {
            while (!session.Closed)
            {
                TcpClient client;
                try { client = session.Listener.AcceptTcpClient(); }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; } // Stop won the race before Accept.
                catch (SocketException) { return; }
                if (!session.Track(client)) { client.Close(); continue; }
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        if (!direct(session.Address.Address, ((IPEndPoint)client.Client.RemoteEndPoint).Address)) return;
                        if (session.Auto && (!Serving(session) || !session.Address.Address.Equals(trustedAddress()))) return;
                        using (var peer = new Peer(session, client, true))
                        {
                            if (session.Auto) ServeAuto(session, peer);
                            else Serve(session, peer.Stream);
                        }
                    }
                    catch (Exception) { } // Rejected or interrupted peers never affect the mount.
                    finally
                    {
                        session.Forget(client);
                        client.Close();
                    }
                });
            }
        }

        // Keep TLS during an active transfer, never the permission. Redeem
        // a new single-use ticket and recheck the network for every block.
        private void ServeAuto(Session session, Peer peer)
        {
            var stream = peer.Stream;
            var reader = new BinaryReader(stream, Encoding.ASCII, true);
            var lifetime = System.Diagnostics.Stopwatch.StartNew();
            byte[] buffer = null;
            while (!session.Closed)
            {
                byte[] handshake = reader.ReadBytes(65);
                if (handshake.Length != 65 || handshake[64] != 1 || lifetime.ElapsedMilliseconds > 30000 ||
                    !Serving(session) || !peer.StillLocal(this)) return;
                string ticket = Encoding.ASCII.GetString(handshake, 0, 64);
                if (!Hex(ticket)) return;
                Reply info = post("redeem", new { ticket = ticket, fingerprint = session.Fingerprint });
                if (session.Closed || info == null || info.size <= 0 || !StrongTag(info.etag) ||
                    !Serving(session) || !InRoots(session.Folders, info.path)) return;
                using (var file = open(info.path, info.etag, info.size))
                {
                    if (file == null || !file.CanSeek || file.Length != info.size)
                    {
                        stream.WriteByte(0);
                        return;
                    }
                    stream.WriteByte(1);
                    long offset = reader.ReadInt64();
                    int count = reader.ReadInt32();
                    if (offset < 0 || count <= 0 || count > RemoteBlock || offset > info.size - count ||
                        lifetime.ElapsedMilliseconds > 30000) return;
                    file.Position = offset;
                    if (buffer == null) buffer = new byte[BufferSize];
                    SendFile(session, file, stream, buffer, count);
                }
            }
        }

        // A ticket authorizes a single immutable file. No wire-controlled file
        // names, directories, credentials, or unauthenticated file metadata.
        private void Serve(Session session, SslStream stream)
        {
            var reader = new BinaryReader(stream, Encoding.ASCII, true);
            byte[] handshake = reader.ReadBytes(65);
            if (handshake.Length != 65) return;
            if (handshake[64] == 2)
            {
                if (!AcceptCode(session, Encoding.ASCII.GetString(handshake, 0, 10))) return;
                stream.WriteByte(1);
                return;
            }
            if (handshake[64] > 1) return;
            if (!Serving(session)) return;
            string ticket = Encoding.ASCII.GetString(handshake, 0, 64);
            if (!Hex(ticket)) return;
            Reply info = post("redeem", new { ticket = ticket, fingerprint = session.Fingerprint });
            if (session.Closed || info == null || info.size <= 0 || !StrongTag(info.etag) ||
                String.IsNullOrEmpty(info.path) || info.path[0] != '/') return;
            using (var file = open(info.path, info.etag, info.size))
            {
                if (file == null || !file.CanSeek || file.Length != info.size)
                {
                    stream.WriteByte(0);
                    return;
                }
                stream.WriteByte(1);
                byte[] buffer = new byte[BufferSize];
                if (handshake[64] == 0)
                {
                    file.Position = 0;
                    SendFile(session, file, stream, buffer, info.size);
                    return;
                }
                // Allow a short series of reads under the same authorization.
                // A new connection and fresh ticket are required after 30 seconds.
                var lifetime = System.Diagnostics.Stopwatch.StartNew();
                long remaining = info.size;
                while (remaining > 0 && !session.Closed)
                {
                    long offset = reader.ReadInt64();
                    int count = reader.ReadInt32();
                    if (offset < 0 || count <= 0 || count > RemoteBlock || count > remaining ||
                        offset > info.size - count || lifetime.ElapsedMilliseconds > 30000) return;
                    file.Position = offset;
                    SendFile(session, file, stream, buffer, count);
                    remaining -= count;
                }
            }
        }

        private readonly TrafficBudget autoUpload = new TrafficBudget();
        private long lanSent, lanPinned;
        internal long LanSent { get { return Interlocked.Read(ref lanSent); } }
        internal long LanPinned { get { return Interlocked.Read(ref lanPinned); } }

        private void SendFile(Session session, Stream file, Stream stream, byte[] buffer, long count)
        {
            while (count > 0 && !session.Closed)
            {
                int n = file.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
                if (n == 0) throw new EndOfStreamException();
                if (session.Auto)
                {
                    int kib = AutoRate * 1024;
                    if (autoUpload.KiB != kib) autoUpload.Set(kib);
                    autoUpload.Charge(n);
                    if (session.Closed || AutoPaused) throw new OperationCanceledException();
                }
                TransferLimits.Upload.Write(stream, buffer, n);
                Interlocked.Add(ref session.Bytes, n);
                Interlocked.Add(ref lanSent, n);
                count -= n;
            }
        }

        private sealed class RemoteFile : IDisposable
        {
            internal Peer Peer;
            internal string Path, ETag;
            internal long Size, Remaining;
            internal DateTime Until, Idle;
            internal Reply Digests;
            internal readonly byte[] Frame = new byte[12];

            internal void Begin(long offset, int count)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, Frame, 0, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(count), 0, Frame, 8, 4);
                Peer.Stream.Write(Frame, 0, Frame.Length);
                Remaining -= count;
                Idle = DateTime.UtcNow.AddSeconds(3);
            }

            internal bool Matches(Entry entry, int count)
            {
                return entry.Path == Path && entry.ETag == ETag && entry.Size == Size && Remaining >= count &&
                    DateTime.UtcNow < Until && DateTime.UtcNow < Idle;
            }

            public void Dispose() { Peer.Dispose(); }
        }

        private static bool SendTicket(Peer peer, string ticket)
        {
            byte[] handshake = new byte[65];
            Encoding.ASCII.GetBytes(ticket, 0, 64, handshake, 0);
            handshake[64] = 1;
            peer.Stream.Write(handshake, 0, handshake.Length);
            return peer.Stream.ReadByte() == 1;
        }

        private bool Renew(Session session, Entry entry, RemoteFile file)
        {
            if (!file.Peer.StillLocal(this) || !InRoots(session.Folders, entry.Path)) return false;
            var info = post("ticket", new { pair = session.Pair, path = entry.Path });
            return info != null && Hex(info.ticket) && info.etag == entry.ETag && info.size == entry.Size &&
                SendTicket(file.Peer, info.ticket);
        }

        private RemoteFile Request(Session session, Entry entry)
        {
            var info = post("ticket", new { pair = session.Pair, path = entry.Path });
            if (info == null || !Hex(info.ticket) || info.etag != entry.ETag || info.size != entry.Size)
                return null;
            var peer = Connect(session);
            bool keep = false;
            try
            {
                if (!SendTicket(peer, info.ticket)) return null;
                keep = true;
                return new RemoteFile {
                    Peer = peer, Path = entry.Path, Size = entry.Size, ETag = entry.ETag,
                    Remaining = entry.Size, Until = DateTime.UtcNow.AddSeconds(25),
                    Idle = DateTime.UtcNow.AddSeconds(3)
                };
            }
            finally { if (!keep) peer.Dispose(); }
        }

        private void Miss(Session session, Entry entry, bool network)
        {
            lock (gate)
            {
                if (network) session.Retry = DateTime.UtcNow.AddSeconds(15);
                session.Miss = entry.Path;
                session.MissUntil = DateTime.UtcNow.AddSeconds(30);
            }
        }

        private Reply Digests(Session session, Entry entry, long offset, int block, int batch)
        {
            int count = (int)Math.Min(batch, 1 + (entry.Size - offset - 1) / block);
            var reply = post("blocks", new {
                pair = session.Pair, path = entry.Path, etag = entry.ETag,
                offset = offset.ToString(CultureInfo.InvariantCulture),
                block = block.ToString(CultureInfo.InvariantCulture), count = count.ToString(CultureInfo.InvariantCulture)
            });
            if (reply == null || reply.size != entry.Size || reply.etag != entry.ETag || reply.offset != offset ||
                reply.block != block || reply.hashes == null || reply.hashes.Length != count)
                throw new InvalidDataException();
            return reply;
        }

        private int readCursor;

        internal bool TryRead(Entry entry, long offset, byte[] buffer, int count)
        {
            if (entry == null || offset < 0 || count <= 0 || count > RemoteBlock ||
                count > buffer.Length || offset > entry.Size - count) return false;
            var sessions = Receivers(entry);
            if (sessions.Length == 0) return false;
            int first = (Interlocked.Increment(ref readCursor) & Int32.MaxValue) % sessions.Length;
            int attempts = 0;
            for (int i = 0; i < sessions.Length && attempts < 2; i++)
            {
                var session = sessions[(first + i) % sessions.Length];
                if (session.Closed || !Monitor.TryEnter(session.Reader)) continue;
                attempts++;
                if (ReadPage(session, entry, offset, buffer, count)) return true;
            }
            return false;
        }

        private bool ReadPage(Session session, Entry entry, long offset, byte[] buffer, int count)
        {
            try
            {
                var current = session.Current;
                if (current == null || !current.Matches(entry, count))
                {
                    session.Current = null;
                    if (current != null) current.Dispose();
                    current = session.Current = Request(session, entry);
                    if (current == null) { Miss(session, entry, false); return false; }
                }
                Reply batch = current.Digests;
                if (batch == null || batch.block != count || offset < batch.offset ||
                    (offset - batch.offset) % count != 0 || (offset - batch.offset) / count >= batch.hashes.Length)
                    batch = current.Digests = Digests(session, entry, offset, count, count == 512 * 1024 ? 4 : 1);
                string expected = batch.hashes[(int)((offset - batch.offset) / count)];
                current.Begin(offset, count);
                int pos = 0;
                while (pos < count)
                {
                    int n = TransferLimits.Download.Read(current.Peer.Stream, buffer, pos, count - pos);
                    if (n <= 0) throw new EndOfStreamException();
                    pos += n;
                }
                using (var sha = SHA256.Create())
                    if (Convert.ToBase64String(sha.ComputeHash(buffer, 0, count)) != expected)
                        throw new InvalidDataException();
                current.Idle = DateTime.UtcNow.AddSeconds(3);
                Interlocked.Add(ref session.Bytes, count);
                if (session.Auto || current.Remaining == 0 || session.Closed)
                {
                    current.Dispose();
                    session.Current = null;
                }
                return !session.Closed;
            }
            catch (Exception)
            {
                if (session.Current != null) session.Current.Dispose();
                session.Current = null;
                Miss(session, entry, true);
                return false;
            }
            finally { Monitor.Exit(session.Reader); }
        }
    }
}
