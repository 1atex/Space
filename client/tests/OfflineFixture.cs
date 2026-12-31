using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace SpaceDrive
{
    internal sealed class Fixture : IDisposable
    {
        private readonly TcpListener server = new TcpListener(IPAddress.Loopback, 0);
        private readonly Thread worker;
        public volatile int Version = 1, Code = 0, Gets, Requests, GetCode = 0;
        public volatile bool ChangeDuringRead = false, Huge = false;
        public volatile bool Media=false;
        public volatile bool Publishing=false;
        public volatile int LastOffset, LastLength;
        private const int MediaLength=6*1024*1024;
        public int Port { get { return ((IPEndPoint)server.LocalEndpoint).Port; } }

        public Fixture()
        {
            server.Start();
            worker = new Thread(Serve) { IsBackground = true };
            worker.Start();
        }
        private void Serve()
        {
            while (true)
            {
                TcpClient peer;
                try { peer = server.AcceptTcpClient(); }
                catch (SocketException) { return; }
                catch (InvalidOperationException) { return; }
                using (peer)
                using (var stream = peer.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII))
                {
                    stream.ReadTimeout = 8000;
                    var first = reader.ReadLine().Split(' ');
                    Requests++;
                    string header;
                    string range=null;
                    int length = 0;
                    while (!String.IsNullOrEmpty(header = reader.ReadLine()))
                    {
                        if (header.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase))
                            Send(stream, "HTTP/1.1 100 Continue\r\n\r\n");
                        if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            length = Int32.Parse(header.Substring(15));
                        if (header.StartsWith("Range: bytes=",StringComparison.OrdinalIgnoreCase))
                            range=header.Substring(13);
                    }
                    if (length > 0) reader.ReadBlock(new char[length], 0, length);
                    var path = first[1].TrimEnd('/');
                    int status = Code;
                    if (status == 0 && first[0] == "GET") status = GetCode;
                    string body = "";
                    if (status == 0 && first[0] == "PROPFIND")
                    {
                        status = 207;
                        body = "<D:multistatus xmlns:D=\"DAV:\">";
                        if (path == "") body += Item("/Shared", true) + Item("/Other", true);
                        if (path == "/Shared") body += Item("/Shared/Album", true);
                        if (path == "/Shared" && Media)
                            body += Item("/Shared/play.mp4",false)+Item("/Shared/cover.jpg",false);
                        if (path == "/Shared/Album")
                            body += Item(path + "/Day", true) + Item(path + "/Empty", true);
                        if (Publishing && path == "/Shared/Album")
                            body += Item(path + "/.space-1234.part", false);
                        if (path == "/Shared/Album/Day") body += Item(path + "/a.jpg", false);
                        body += "</D:multistatus>";
                    }
                    else if (status == 0 && first[0] == "GET")
                    {
                        if(Media && range!=null)
                        {
                            var parts=range.Split('-');
                            int start=Int32.Parse(parts[0]),end=Int32.Parse(parts[1]);
                            LastOffset=start;LastLength=end-start+1;Gets++;
                            string partial="HTTP/1.1 206 Partial Content\r\nConnection: close\r\n"+
                                "ETag: \""+Version+"\"\r\nContent-Range: bytes "+range+"/"+MediaLength+
                                "\r\nContent-Length: "+LastLength+"\r\n\r\n";
                            try { Send(stream,partial+new string((char)('a'+start/(512*1024)),LastLength)); }
                            catch(IOException) { }
                            continue;
                        }
                        status = 200;
                        body = "v" + Version;
                        Gets++;
                        if (ChangeDuringRead) Version++;
                    }
                    string tag = first[0]=="GET" ? "ETag: \"" + Version + "\"\r\n" : "";
                    Send(stream, "HTTP/1.1 " + status + " Fixture\r\nConnection: close\r\n" + tag + "Content-Length: " + body.Length + "\r\n\r\n" + body);
                }
            }
        }
        private static void Send(Stream stream, string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            stream.Write(bytes, 0, bytes.Length);
        }
        private string Item(string path, bool dir)
        {
            return "<D:response><D:href>" + path + "</D:href><D:propstat><D:prop>" +
                (dir ? "<D:resourcetype><D:collection/></D:resourcetype>" :
                    "<D:getetag>\"" + Version + "\"</D:getetag><D:getcontentlength>" +
                    (Media ? MediaLength.ToString() : Huge ? "2147483648" : "2") + "</D:getcontentlength>") +
                "</D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>";
        }
        public void Dispose()
        {
            server.Stop();
            worker.Join(2000);
        }
    }
}
