using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace SpaceDrive
{
    // Compiled exclusively into this test executable. No TLS exceptions or
    // special addresses are needed in the production client's constructor.
    internal sealed partial class Dav
    {
        internal Dav(int port)
        {
            origin = "http://127.0.0.1:" + port;
            authorization = "Basic dGVzdDp0ZXN0";
        }
    }

    internal static class HttpTransferTests
    {
        private static readonly byte[] Data = new byte[1 << 20];

        private static void Reply(Stream stream, string headers)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(headers + "\r\n\r\n");
            stream.Write(bytes, 0, bytes.Length);
        }

        private static void Serve(TcpListener server)
        {
            using (var socket = server.AcceptTcpClient())
            using (var stream = socket.GetStream())
            {
                stream.ReadTimeout = stream.WriteTimeout = 10000;
                var header = new StringBuilder();
                while (true)
                {
                    int c = stream.ReadByte();
                    if (c < 0 || header.Length > 16384) throw new IOException("invalid request");
                    header.Append((char)c);
                    if (c == 10 && header.Length >= 4 && header.ToString().EndsWith("\r\n\r\n")) break;
                }
                string request = header.ToString().ToLowerInvariant();
                bool range = request.Contains("range: bytes=0-1048575");
                bool write = request.StartsWith("put ") || request.StartsWith("post /_space/upload/v2/chunk ");
                if (write)
                {
                    if (!request.Contains("content-length: 1048576")) throw new IOException("wrong upload size");
                    if (request.Contains("expect: 100-continue")) Reply(stream, "HTTP/1.1 100 Continue");
                    var body = new byte[Data.Length];
                    for (int pos = 0; pos < body.Length;)
                    {
                        int n = stream.Read(body, pos, body.Length - pos);
                        if (n <= 0) throw new EndOfStreamException();
                        pos += n;
                    }
                    if (!body.SequenceEqual(Data)) throw new IOException("wrong upload body");
                    if (request.StartsWith("post /_space/upload/v2/chunk "))
                        using (var hash = System.Security.Cryptography.SHA256.Create())
                        {
                            var expected = Convert.ToBase64String(hash.ComputeHash(body));
                            if (!header.ToString().Contains("X-Space-Chunk-SHA256: " + expected + "\r\n"))
                                throw new IOException("missing or incorrect chunk digest");
                        }
                }
                string status = range ? "206 Partial Content\r\nContent-Range: bytes 0-1048575/1048576" : "200 OK";
                Reply(stream, "HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Length: " + (write ? 0 : Data.Length)
                    + "\r\nX-Space-Upload: 2\r\nX-Space-Offset: 1048576\r\nX-Space-Done: 0");
                if (!write) stream.Write(Data, 0, Data.Length);
            }
        }

        private static void Measure(TcpListener listener, string label, Action operation)
        {
            var response = Task.Run(() => Serve(listener));
            var watch = Stopwatch.StartNew();
            operation();
            if (!response.Wait(10000)) throw new TimeoutException(label);
            long ms = watch.ElapsedMilliseconds;
            if (ms < 880 || ms > 5000) throw new Exception(label + " timing " + ms);
            Console.WriteLine("OK loopback HTTP {0} 1 MiB in {1} ms", label, ms);
        }
        static void GuardedExchange(TcpListener listener,Dav client,string id,string path,bool supported)
        {
            var sample=path+" (конфликт abc)";
            string encode=Convert.ToBase64String(Encoding.UTF8.GetBytes(sample)).TrimEnd('=').Replace('+','-').Replace('/','_');
            var response=Task.Run(delegate{
                using(var socket=listener.AcceptTcpClient())
                using(var stream=socket.GetStream())
                using(var reader=new StreamReader(stream,Encoding.ASCII)){
                    stream.ReadTimeout=5000;
                    string line;
                    bool found=false;
                    while(!String.IsNullOrEmpty(line=reader.ReadLine())){
                        if(line=="X-Space-Base: Im9sZCI")found=true;
                    }
                    if(!found)throw new IOException("Missing expected base");
                    Reply(stream,"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 0\r\n"+
                        "X-Space-Upload: 2\r\nX-Space-Offset: 3\r\nX-Space-Done: 1"+
                        (supported?"\r\nX-Space-Guard: 1\r\nX-Space-Conflict: "+encode:""));
                }
            });
            try{
                bool done;string conflict;
                var n=client.BeginStage(id,path,true,out done,"\"old\"",out conflict);
                if(!supported||n!=3||!done||conflict!=sample)throw new Exception("guard mismatch");
            }catch(IOException){if(supported)throw;}
            if(!response.Wait(10000))throw new TimeoutException();
        }

        static void DeltaExchange(TcpListener listener, Dav client, string id, string path)
        {
            string digest;
            using (var h = System.Security.Cryptography.SHA256.Create())
                digest = Convert.ToBase64String(h.ComputeHash(Data));
            const long offset = 5L << 30;
            long end = offset + Data.Length;
            var response = Task.Run(delegate {
                for (int step = 0; step < 5; step++)
                using (var socket = listener.AcceptTcpClient())
                using (var stream = socket.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII))
                {
                    stream.ReadTimeout = 5000;
                    string op = step < 2 ? "start" : "reuse";
                    if (!reader.ReadLine().StartsWith("POST /_space/upload/v2/" + op + " ")) throw new IOException("wrong endpoint");
                    var headers = new WebHeaderCollection();
                    string line;
                    while (!String.IsNullOrEmpty(line = reader.ReadLine())) headers.Add(line);
                    if (headers["Content-Length"] != "0" || headers["X-Space-Session"] != id)
                        throw new IOException("delta request body or session");
                    if (step >= 2 && (headers["X-Space-Offset"] != offset.ToString() ||
                        headers["X-Space-Length"] != Data.Length.ToString() ||
                        headers["X-Space-Expected"] != end.ToString() ||
                        headers["X-Space-Chunk-SHA256"] != digest))
                        throw new IOException("incorrect digest or range");
                    Reply(stream, "HTTP/1.1 " + (step == 2 ? "204 No Content" : "200 OK") +
                        "\r\nConnection: close\r\nContent-Length: 0\r\nX-Space-Upload: 2\r\nX-Space-Done: 0" +
                        "\r\nX-Space-Offset: " + (step == 3 ? end : offset) +
                        (step == 1 ? "\r\nX-Space-Delta: 1\r\nX-Space-Delta-Base: " + end : ""));
                }
            });
            for (int i = 0; i < 2; i++)
            {
                bool done;
                string conflict;
                long deltaBase;
                if (client.BeginStage(id, path, true, out done, null, out conflict, out deltaBase) != offset ||
                    done || deltaBase != (i == 0 ? -1 : end)) throw new Exception("delta negotiation");
            }
            if (client.ReuseStage(id, offset, Data.Length, end, digest) != -1) throw new Exception("delta miss");
            if (client.ReuseStage(id, offset, Data.Length, end, digest) != end) throw new Exception("delta hit");
            try
            {
                client.ReuseStage(id, offset, Data.Length, end, digest);
                throw new Exception("accepted mismatched reuse ACK");
            }
            catch (InvalidDataException) {}
            if (!response.Wait(10000)) throw new TimeoutException();
            Console.WriteLine("OK Delta capability, 64-bit offset, bodyless reuse SHA-256, miss, hit and invalid ACK");
        }

        private static void Main()
        {
            new Random(900).NextBytes(Data);
            TransferLimits.Upload.Set(1024);
            TransferLimits.Download.Set(1024);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var client = new Dav(((IPEndPoint)listener.LocalEndpoint).Port);
                string id = new string('a', 48), file = "/test/file";
                GuardedExchange(listener,client,id,file,true);
                GuardedExchange(listener,client,id,file,false);
                DeltaExchange(listener,client,id,file);
                Console.WriteLine("OK guarded session, conflict path and refusal of missing guard");
                string src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "src.bin");
                string dst = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dst.bin");
                File.WriteAllBytes(src, Data);
                Measure(listener, "PUT", () => client.Upload(file, src, null, true));
                Measure(listener, "GET", () => client.Download(file, dst, null));
                if (!File.ReadAllBytes(dst).SequenceEqual(Data)) throw new Exception("GET mismatch");
                var output = new byte[Data.Length];
                Measure(listener, "Range", () => client.Read(file, 0, output, output.Length));
                if (!output.SequenceEqual(Data)) throw new Exception("Range mismatch");
                Measure(listener, "v2 chunk", () => client.PushStage(id, 0, Data, Data.Length));
                Array.Clear(output, 0, output.Length);
                Measure(listener, "v2 read", () => client.ReadStage(id, file, 0, output, output.Length));
                if (!output.SequenceEqual(Data)) throw new Exception("staged read mismatch");
            }
            finally { listener.Stop(); }
        }
    }
}
