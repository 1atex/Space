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
    internal sealed partial class Dav
    {
        internal void ResumePin(Entry entry, long offset, Stream output, byte[] buffer, Action<long,long> report)
        {
            if (offset <= 0 || offset >= entry.Size || output.Position != offset) throw new InvalidDataException();
            var request = Request("GET", entry.Path);
            request.AddRange(offset, entry.Size - 1);
            request.Headers[HttpRequestHeader.IfMatch] = entry.ETag;
            using (var response = Send(request, null, 206))
            {
                string range = String.Format(CultureInfo.InvariantCulture, "bytes {0}-{1}/{2}", offset, entry.Size - 1, entry.Size);
                if (response.Headers["ETag"] != entry.ETag || response.Headers["Content-Range"] != range ||
                    response.ContentLength != entry.Size - offset) throw new InvalidDataException();
                using (var source = response.GetResponseStream())
                {
                    long last = offset;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (offset < entry.Size)
                    {
                        int n = TransferLimits.Download.Read(source, buffer, 0, (int)Math.Min(buffer.Length, entry.Size - offset));
                        if (n <= 0) throw new EndOfStreamException();
                        output.Write(buffer, 0, n);
                        offset += n;
                        if (report != null && (offset == entry.Size || offset - last >= 1048576 || clock.ElapsedMilliseconds >= 250))
                        {
                            report(offset, entry.Size);
                            last = offset;
                            clock.Restart();
                        }
                    }
                }
            }
        }
    }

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

        private RemoteFile Request(Session session, Entry entry)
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
                handshake[64] = 1;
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

        private string Expected(Session session, RemoteFile file, Entry entry, long offset, int block, int batch)
        {
            Reply reply = file.Digests;
            if (reply != null && reply.block == block && offset >= reply.offset &&
                (offset - reply.offset) % block == 0 && (offset - reply.offset) / block < reply.hashes.Length)
                return reply.hashes[(int)((offset - reply.offset) / block)];

            int count = (int)Math.Min(batch, 1 + (entry.Size - offset - 1) / block);
            reply = post("blocks", new {
                pair = session.Pair, path = entry.Path, etag = entry.ETag,
                offset = offset.ToString(CultureInfo.InvariantCulture),
                block = block.ToString(CultureInfo.InvariantCulture), count = count.ToString(CultureInfo.InvariantCulture)
            });
            if (reply == null || reply.size != entry.Size || reply.etag != entry.ETag || reply.offset != offset ||
                reply.block != block || reply.hashes == null || reply.hashes.Length != count)
                throw new InvalidDataException();
            file.Digests = reply;
            return reply.hashes[0];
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
                    current = session.Current = Request(session, entry);
                    if (current == null) { Miss(session, entry, false); return false; }
                }
                string expected = Expected(session, current, entry, offset, count, count == 512 * 1024 ? 4 : 1);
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

        // Bytes can be streamed to the uncommitted pin without holding a complete
        // block in RAM. Only verified boundaries may be reused after a failure.
        private void ReceiveBlock(Session session, RemoteFile file, Entry entry, long offset, int count,
                                  Stream output, byte[] buffer, SHA256 sha)
        {
            string expected = Expected(session, file, entry, offset, RemoteBlock, 8);
            file.Begin(offset, count);
            sha.Initialize();
            while (count > 0)
            {
                if (session.Closed) throw new EndOfStreamException();
                int n = TransferLimits.Download.Read(file.Peer.Stream, buffer, 0, Math.Min(buffer.Length, count));
                if (n <= 0) throw new EndOfStreamException();
                sha.TransformBlock(buffer, 0, n, null, 0);
                output.Write(buffer, 0, n);
                count -= n;
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (Convert.ToBase64String(sha.Hash) != expected) throw new InvalidDataException();
            file.Idle = DateTime.UtcNow.AddSeconds(3);
        }

        internal bool TryDownload(Entry entry, string destination, Action<long,long> progress)
        {
            var session = Receiver(entry);
            if (session == null) return false;
            bool created = false, complete = false;
            RemoteFile file = null;
            try
            {
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.SequentialScan))
                {
                    created = true;
                    using (var sha = SHA256.Create())
                    {
                        byte[] buffer = new byte[BufferSize];
                        long committed = 0;
                        int retries = 0;
                        while (committed < entry.Size)
                        {
                            int count = (int)Math.Min(RemoteBlock, entry.Size - committed);
                            try
                            {
                                if (session.Closed) throw new EndOfStreamException();
                                if (file == null || !file.Matches(entry, count))
                                {
                                    if (file != null) file.Dispose();
                                    file = null;
                                    file = Request(session, entry);
                                    if (file == null) throw new InvalidDataException();
                                }
                                ReceiveBlock(session, file, entry, committed, count, output, buffer, sha);
                            }
                            catch (Exception ex)
                            {
                                if (file != null) file.Dispose();
                                file = null;
                                output.SetLength(committed);
                                output.Position = committed;
                                bool interrupted = ex is IOException || ex is SocketException || ex is TimeoutException;
                                if (!session.Closed && interrupted && retries++ == 0) continue;
                                Miss(session, entry, interrupted);
                                if (committed == 0) return false;
                                if (progress != null) progress(committed, entry.Size);
                                resume(entry, committed, output, buffer, progress);
                                if (output.Position != entry.Size) throw new InvalidDataException();
                                break;
                            }
                            committed += count;
                            Interlocked.Add(ref session.Bytes, count);
                            if (progress != null) progress(committed, entry.Size);
                        }
                    }
                }
                complete = true;
                return true;
            }
            finally
            {
                if (file != null) file.Dispose();
                if (created && !complete) File.Delete(destination);
            }
        }
    }
}
