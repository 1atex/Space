using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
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
                        using (var peer = new Peer(session, client, true)) Serve(session, peer.Stream);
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

        // A ticket authorizes a single immutable file. No wire-controlled file
        // names, directories, credentials, or unauthenticated file metadata.
        private void Serve(Session session, SslStream stream)
        {
            var reader = new BinaryReader(stream, Encoding.ASCII, true);
            byte[] handshake = reader.ReadBytes(65);
            if (handshake.Length != 65) return;
            if (handshake[64] == 2)
            {
                lock (gate)
                {
                    if (active != session || session.Code == null || DateTime.UtcNow >= session.CodeUntil ||
                        Encoding.ASCII.GetString(handshake, 0, 10) != session.Code) return;
                    session.Code = null;
                    session.Expiry.Change(8 * 60 * 60 * 1000, Timeout.Infinite);
                }
                stream.WriteByte(1);
                return;
            }
            if (handshake[64] > 1) return;
            lock (gate) if (active != session || session.Code != null) return;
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

        private static void SendFile(Session session, Stream file, Stream stream, byte[] buffer, long count)
        {
            while (count > 0 && !session.Closed)
            {
                int n = file.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
                if (n == 0) throw new EndOfStreamException();
                TransferLimits.Upload.Write(stream, buffer, n);
                Interlocked.Add(ref session.Bytes, n);
                count -= n;
            }
        }

        private sealed class RemoteFile : IDisposable
        {
            internal Peer Peer;
            internal string Path, ETag;
            internal long Size, Remaining;
            internal DateTime Until, Idle;

            internal bool Matches(Entry entry, int count)
            {
                return entry.Path == Path && entry.ETag == ETag && entry.Size == Size && Remaining >= count &&
                    DateTime.UtcNow < Until && DateTime.UtcNow < Idle;
            }

            public void Dispose() { Peer.Dispose(); }
        }

        private RemoteFile Request(Session session, Entry entry, bool range)
        {
            var info = post("ticket", new { pair = session.Pair, path = entry.Path });
            if (info == null || !Hex(info.ticket) || info.etag != entry.ETag || info.size != entry.Size)
                return null;
            var peer = Connect(session);
            bool keep = false;
            try
            {
                byte[] handshake = new byte[65];
                Encoding.ASCII.GetBytes(info.ticket, 0, 64, handshake, 0);
                handshake[64] = range ? (byte)1 : (byte)0;
                peer.Stream.Write(handshake, 0, handshake.Length);
                if (peer.Stream.ReadByte() != 1) return null;
                keep = true;
                return new RemoteFile {
                    Peer = peer, Path = entry.Path, Size = entry.Size, ETag = entry.ETag,
                    Remaining = entry.Size, Until = DateTime.UtcNow.AddSeconds(25),
                    Idle = DateTime.UtcNow.AddSeconds(3)
                };
            }
            finally { if (!keep) peer.Dispose(); }
        }

        private Session Receiver(Entry entry)
        {
            lock (gate)
            {
                if (active == null || active.Pair == null || active.Closed || entry == null ||
                    entry.IsDir || entry.Size <= 0 || !StrongTag(entry.ETag) || active.Retry > DateTime.UtcNow ||
                    (active.Miss == entry.Path && active.MissUntil > DateTime.UtcNow)) return null;
                return active;
            }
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

        internal bool TryRead(Entry entry, long offset, byte[] buffer, int count)
        {
            var session = Receiver(entry);
            if (session == null || offset < 0 || count <= 0 || count > RemoteBlock ||
                count > buffer.Length || offset > entry.Size - count || !Monitor.TryEnter(session.Reader)) return false;
            try
            {
                var current = session.Current;
                if (current == null || !current.Matches(entry, count))
                {
                    session.Current = null;
                    if (current != null) current.Dispose();
                    current = session.Current = Request(session, entry, true);
                    if (current == null) { Miss(session, entry, false); return false; }
                }
                var wire = current.Peer.Stream;
                byte[] frame = new byte[12];
                Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, frame, 0, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(count), 0, frame, 8, 4);
                wire.Write(frame, 0, frame.Length);
                int pos = 0;
                while (pos < count)
                {
                    int n = TransferLimits.Download.Read(wire, buffer, pos, count - pos);
                    if (n <= 0) throw new EndOfStreamException();
                    pos += n;
                }
                current.Remaining -= count;
                current.Idle = DateTime.UtcNow.AddSeconds(3);
                Interlocked.Add(ref session.Bytes, count);
                if (current.Remaining == 0 || session.Closed)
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

        internal bool TryDownload(Entry entry, string destination, Action<long,long> progress)
        {
            var session = Receiver(entry);
            if (session == null) return false;
            bool created = false, complete = false, inCallback = false;
            try
            {
                using (var file = Request(session, entry, false))
                {
                    if (file == null) { Miss(session, entry, false); return false; }
                    using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, BufferSize, FileOptions.SequentialScan))
                    {
                        created = true;
                        byte[] buffer = new byte[BufferSize];
                        long total = 0, nextReport = 0;
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        while (total < entry.Size)
                        {
                            if (session.Closed) return false;
                            int n = TransferLimits.Download.Read(file.Peer.Stream, buffer, 0,
                                (int)Math.Min(buffer.Length, entry.Size - total));
                            if (n <= 0) throw new EndOfStreamException();
                            output.Write(buffer, 0, n);
                            total += n;
                            Interlocked.Add(ref session.Bytes, n);
                            // TLS can return many tiny records. Bound UI and
                            // capacity checks while keeping cancellation responsive.
                            if (progress != null && (total >= nextReport || total == entry.Size ||
                                clock.ElapsedMilliseconds >= 250))
                            {
                                inCallback = true;
                                progress(total, entry.Size);
                                inCallback = false;
                                nextReport = total + 1048576;
                                clock.Restart();
                            }
                        }
                    }
                }
                complete = !session.Closed;
                return complete;
            }
            catch (Exception)
            {
                if (inCallback) throw;
                Miss(session, entry, true);
                return false;
            }
            finally
            {
                if (created && !complete) File.Delete(destination);
            }
        }
    }
}
