using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace SpaceDrive
{
    internal sealed class Entry
    {
        public string Path;
        public bool IsDir;
        public long Size;
        public DateTime Modified;
        public string ETag;
    }

    internal sealed class DavException : IOException
    {
        // Zero means a transport error without an HTTP response.
        public int Code;

        public DavException(int code, string message, Exception inner = null)
            : base(message, inner)
        {
            Code = code;
        }
    }

    // One instance per account. Requests are independent and may run concurrently.
    internal sealed partial class Dav
    {
        private readonly string origin;
        private readonly bool deviceAuth;
        private readonly string authorization;
        private static readonly byte[] properties = Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<D:propfind xmlns:D=\"DAV:\"><D:prop><D:resourcetype/>" +
            "<D:getcontentlength/><D:getlastmodified/><D:getetag/>" +
            "</D:prop></D:propfind>");

        public Dav(string server, string username, string password)
        {
            Uri uri;
            if (String.IsNullOrWhiteSpace(server) || Regex.IsMatch(server, @"[\s\\/@?#%]") ||
                server.EndsWith(":", StringComparison.Ordinal) ||
                !Uri.TryCreate("https://" + server + "/", UriKind.Absolute, out uri) ||
                uri.HostNameType == UriHostNameType.Unknown || uri.UserInfo.Length != 0 ||
                uri.AbsolutePath != "/" || uri.Port <= 0)
                throw new ArgumentException(Lang.T("Укажите имя сервера без протокола и пути.", "Enter the server name without protocol or path."), "server");
            if (String.IsNullOrWhiteSpace(username) || username.IndexOf(':') >= 0 ||
                String.IsNullOrEmpty(password))
                throw new ArgumentException(Lang.T("Укажите логин и пароль.", "Enter your username and password."));
            origin = uri.GetLeftPart(UriPartial.Authority);
            deviceAuth=password.StartsWith("space.device.v1.",StringComparison.Ordinal);
            authorization = "Basic " + Convert.ToBase64String(
                Encoding.UTF8.GetBytes(username + ":" + password));
        }

        private static bool ValidSegment(string segment)
        {
            if (segment.Length == 0 || segment == "." || segment == ".." ||
                segment.IndexOfAny(new char[] { '/', '\\' }) >= 0) return false;
            foreach (char c in segment) if (Char.IsControl(c)) return false;
            return true;
        }

        private static string Normalize(string path, bool allowRoot)
        {
            if (allowRoot && path == "/") return "/";
            if (String.IsNullOrEmpty(path) || path[0] != '/')
                throw new ArgumentException(Lang.T("Требуется абсолютный путь на диске.", "An absolute drive path is required."), "path");
            if (path.EndsWith("/", StringComparison.Ordinal)) path = path.Substring(0, path.Length - 1);
            if (path.Length < 2) throw new ArgumentException(Lang.T("Недопустимая операция в корне диска.", "This action isn't allowed at the root of the drive."), "path");
            foreach (string part in path.Substring(1).Split('/'))
                if (!ValidSegment(part)) throw new ArgumentException(Lang.T("Недопустимый путь.", "Invalid path."), "path");
            return path;
        }

        private string Url(string path, bool directory)
        {
            string normalized = Normalize(path, directory);
            if (normalized == "/") return origin + "/";
            var result = new StringBuilder(origin);
            foreach (string part in normalized.Substring(1).Split('/'))
                result.Append('/').Append(Uri.EscapeDataString(part));
            if (directory) result.Append('/');
            return result.ToString();
        }

        private HttpWebRequest Request(string method, string path)
        {
            string url=Url(path,method=="PROPFIND");
            if(deviceAuth && (method=="PROPFIND"||method=="GET"||method=="HEAD"))
                url=origin+"/_space/api/dav"+url.Substring(origin.Length);
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.AllowAutoRedirect = false;
            request.Proxy = null;
            request.AllowWriteStreamBuffering = false;
            request.PreAuthenticate = true;
            request.Headers[HttpRequestHeader.Authorization] = authorization;
            request.UserAgent = "SpaceDrive/1.0";
            request.CachePolicy = new System.Net.Cache.RequestCachePolicy(
                System.Net.Cache.RequestCacheLevel.BypassCache);
            request.Timeout = 120000;
            request.ReadWriteTimeout = 120000;
            return request;
        }

        private static DavException Error(int status, Exception cause)
        {
            string message;
            switch (status)
            {
                case 0: message = Lang.T("Ошибка соединения с сервером.", "Could not connect to the server."); break;
                case 401: message = Lang.T("Проверьте логин и пароль.", "Check your username and password."); break;
                case 403: message = Lang.T("Недостаточно прав.", "Permission denied."); break;
                case 404: message = Lang.T("Файл или папка не найдены.", "File or folder not found."); break;
                case 405: message = Lang.T("Операция недоступна или папка уже существует.", "Action unavailable or the folder already exists."); break;
                case 409: message = Lang.T("Не найдена родительская папка.", "Parent folder not found."); break;
                case 412: message = Lang.T("Объект с таким именем уже существует или изменён.", "This item already exists or has changed."); break;
                case 413: message = Lang.T("Размер файла превышает ограничение сервера.", "The file exceeds the server's size limit."); break;
                case 422: message = Lang.T("Контрольная сумма блока не совпала. Повторяем отправку.", "Chunk checksum mismatch. Retrying the upload."); break;
                case 423: message = Lang.T("Файл заблокирован.", "The file is locked."); break;
                case 429: message = Lang.T("Слишком много запросов. Повторите позже.", "Too many requests. Try again later."); break;
                case 507: message = Lang.T("На сервере не хватает места. Освободите место или увеличьте квоту папки.", "Server storage is full. Free up space or increase the folder quota."); break;
                default: message = Lang.T("Неожиданный ответ сервера.", "Unexpected server response."); break;
            }
            if (status != 0) message += " (HTTP " + status + ")";
            return new DavException(status, message, cause);
        }

        private static HttpWebResponse Send(HttpWebRequest request, Action<Stream> write,
                                            params int[] expected)
        {
            try
            {
                if (write != null)
                {
                    if (request.ContentLength > 0)
                    {
                        using (Stream output = request.GetRequestStream()) write(output);
                    }
                }
                var response = (HttpWebResponse)request.GetResponse();
                int status = (int)response.StatusCode;
                if (Array.IndexOf(expected, status) >= 0) return response;
                response.Close();
                throw Error(status, null);
            }
            catch (WebException e)
            {
                var errorResponse = e.Response as HttpWebResponse;
                if (errorResponse != null && Array.IndexOf(expected, (int)errorResponse.StatusCode) >= 0)
                    return errorResponse;
                using (errorResponse)
                    throw Error(errorResponse == null ? 0 : (int)errorResponse.StatusCode, e);
            }
            catch
            {
                request.Abort();
                throw;
            }
        }

        // Treat href as a name only. Never send requests to URLs supplied in a listing.
        private static string ChildPath(string href, string parent)
        {
            string raw = href;
            if (!raw.StartsWith("/", StringComparison.Ordinal))
            {
                Uri absolute;
                if (!Uri.TryCreate(href, UriKind.Absolute, out absolute) ||
                    (absolute.Scheme != "https" && absolute.Scheme != "http")) return null;
                raw = absolute.AbsolutePath;
            }
            string[] parts = raw.TrimEnd('/').Split('/');
            if (parts.Length < 2) return null;
            for (int i = 1; i < parts.Length; ++i)
            {
                parts[i] = Uri.UnescapeDataString(parts[i]);
                if (!ValidSegment(parts[i])) return null;
            }
            string path = String.Join("/", parts);
            string prefix = parent == "/" ? "/" : parent + "/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal) ||
                path.IndexOf('/', prefix.Length) >= 0) return null;
            return path;
        }

        public List<Entry> List(string path)
        {
            string parent = Normalize(path, true);
            HttpWebRequest request = Request("PROPFIND", parent);
            request.Timeout = 15000;
            request.Headers["Depth"] = "1";
            request.ContentType = "application/xml; charset=utf-8";
            request.ContentLength = properties.Length;
            var result = new List<Entry>();
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 64L * 1024 * 1024
            };
            using (var response = Send(request, s => s.Write(properties, 0, properties.Length), 207))
            using (var stream = response.GetResponseStream())
            using (var reader = XmlReader.Create(stream, settings))
            {
                if(reader.MoveToContent()!=XmlNodeType.Element||reader.LocalName!="multistatus"||reader.NamespaceURI!="DAV:")
                    throw new InvalidDataException(Lang.T("Сервер не вернул список файлов WebDAV.", "The server did not return a WebDAV file list."));
                while(reader.Read()){
                    if(reader.Depth!=1||!reader.IsStartElement("response","DAV:")) continue;
                    using(var row=reader.ReadSubtree()){
                        var entry=new Entry{ETag=""};
                        bool valid=false;
                        while(row.Read()){
                            if(row.Depth!=1||row.NodeType!=XmlNodeType.Element||row.NamespaceURI!="DAV:")continue;
                            if(row.LocalName=="href"){entry.Path=ChildPath(row.ReadString(),parent);continue;}
                            if(row.LocalName!="propstat")continue;
                            bool ok=false,folder=false;string tag=null,modified=null,length=null;
                            using(var props=row.ReadSubtree()){
                                while(props.Read()){
                                    if(props.NodeType!=XmlNodeType.Element||props.NamespaceURI!="DAV:")continue;
                                    if(props.Depth==1&&props.LocalName=="status"){
                                        string status=props.ReadString();
                                        ok=status.StartsWith("HTTP/",StringComparison.Ordinal)&&(" "+status+" ").Contains(" 200 ");
                                    }else if(props.Depth==2){
                                        switch(props.LocalName){
                                            case "getetag":tag=props.ReadString();break;
                                            case "getcontentlength":length=props.ReadString();break;
                                            case "getlastmodified":modified=props.ReadString();break;
                                        }
                                    }else if(props.Depth==3&&props.LocalName=="collection")folder=true;
                                }
                            }
                            if(!ok)continue;
                            valid=true;
                            if(folder)entry.IsDir=true;
                            if(tag!=null)entry.ETag=tag;
                            long size;DateTime when;
                            if(Int64.TryParse(length,NumberStyles.None,CultureInfo.InvariantCulture,out size))entry.Size=size;
                            if(DateTime.TryParse(modified,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out when))entry.Modified=when;
                        }
                        if(valid&&entry.Path!=null)result.Add(entry);
                    }
                }
            }
            return result;
        }

        private static byte[] copyBuffer;
        internal static void TrimCopyBuffer()
        {
            System.Threading.Interlocked.Exchange(ref copyBuffer, null);
        }

        private static void Copy(Stream source, Stream destination, long total, Action<long, long> progress, bool download = false)
        {
            var buffer = System.Threading.Interlocked.Exchange(ref copyBuffer, null) ?? new byte[128 * 1024];
            try
            {
                CopyStream(source, destination, total, progress, download, buffer);
            }
            finally
            {
                Array.Clear(buffer, 0, buffer.Length);
                System.Threading.Interlocked.CompareExchange(ref copyBuffer, buffer, null);
            }
        }

        private static void CopyStream(Stream source, Stream destination, long total, Action<long, long> progress, bool download, byte[] buffer)
        {
            long done = 0;
            if (progress != null) progress(0, total);
            while (total < 0 || done < total)
            {
                int count = total < 0 ? buffer.Length : (int)Math.Min(total - done, buffer.Length);
                int n = download ? TransferLimits.Download.Read(source, buffer, 0, count) : source.Read(buffer, 0, count);
                if (n == 0)
                {
                    if (total >= 0) throw new EndOfStreamException(Lang.T("Передача прервалась.", "Transfer interrupted."));
                    break;
                }
                if (download) destination.Write(buffer, 0, n);
                else TransferLimits.Upload.Write(destination, buffer, n);
                done += n;
                if (progress != null) progress(done, total);
            }
        }

        private bool TryChunkedUpload(string path, FileStream input, Action<long, long> progress)
        {
            const string route = "/_space/upload/";
            const int chunkSize = 16 * 1024 * 1024;
            long total = input.Length;
            var start = Request("POST", route + "start");
            start.ContentLength = 0;
            start.Headers["X-Space-Path"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Normalize(path, false)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            start.Headers["X-Space-Size"] = total.ToString(CultureInfo.InvariantCulture);
            string id;
            using (var response = Send(start, null, 201, 404, 405))
            {
                if (response.StatusCode != HttpStatusCode.Created)
                {
                    // A missing route on legacy servers is the only reason to fall back.
                    // A gateway's own 404 may mean a missing destination folder.
                    if (response.Headers["X-Space-Upload"] == null) return false;
                    throw Error((int)response.StatusCode, null);
                }
                if (response.Headers["X-Space-Upload"] != "1" || response.ContentLength > 128)
                    throw new InvalidDataException(Lang.T("Сервер не подтвердил передачу по частям.", "The server did not confirm the chunked transfer."));
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.ASCII))
                {
                    var chars = new char[49];
                    id = new string(chars, 0, reader.ReadBlock(chars, 0, chars.Length));
                }
                if (!Regex.IsMatch(id, @"\A[0-9a-f]{48}\z"))
                    throw new InvalidDataException(Lang.T("Неверный идентификатор передачи.", "Invalid transfer ID."));
            }
            bool complete = false;
            try
            {
                long offset = 0;
                while (offset < total)
                {
                    long current = offset;
                    long length = Math.Min(chunkSize, total - current);
                    var chunk = Request("POST", route + "chunk");
                    chunk.ContentLength = length;
                    chunk.ContentType = "application/octet-stream";
                    chunk.Headers["X-Space-Session"] = id;
                    chunk.Headers["X-Space-Offset"] = current.ToString(CultureInfo.InvariantCulture);
                    using (Send(chunk, s => Copy(input, s, length, (n, _) =>
                    {
                        if (progress != null && current + n < total) progress(current + n, total);
                    }), 204)) { }
                    offset += length;
                }
                complete = true;
                if (progress != null) progress(total, total);
                return true;
            }
            finally
            {
                if (!complete)
                {
                    try
                    {
                        var cancel = Request("POST", route + "cancel");
                        cancel.ContentLength = 0;
                        cancel.Timeout = 3000;
                        cancel.Headers["X-Space-Session"] = id;
                        using (Send(cancel, null, 204, 404)) { }
                    }
                    catch (IOException) { } // The gateway also expires abandoned sessions.
                }
            }
        }

        public void Upload(string path, string localPath, Action<long, long> progress, bool overwrite = false,Func<string> alternate=null)
        {
            if (!overwrite)
            {
                // Legacy DAV PUT can disregard If-None-Match. Protect an existing
                // name with a create-only MOVE from our own random sibling.
                string staging = path.Substring(0, path.LastIndexOf('/') + 1) +
                                  ".space-" + Guid.NewGuid().ToString("N") + ".part";
                Upload(staging, localPath, progress, true);
                try {
                    try{Move(staging, path, false);}
                    catch(DavException err){
                        if(err.Code!=412||alternate==null)throw;
                        Move(staging,alternate(),false);
                    }
                }
                catch
                {
                    try { Delete(staging); } catch (IOException) { }
                    throw;
                }
                return;
            }
            var request = Request("PUT", path);
            request.ContentType = "application/octet-stream";
            using (var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                               128 * 1024, FileOptions.SequentialScan))
            {
                long length = input.Length;
                if (length >= 64L * 1024 * 1024 && TryChunkedUpload(path, input, progress)) return;
                request.ContentLength = length;
                if (length == 0 && progress != null) progress(0, 0);
                using (Send(request, s => Copy(input, s, length, progress), 200, 201, 204)) { }
            }
        }

        public void Download(string path, string localPath, Action<long, long> progress)
        {
            string target = Path.GetFullPath(localPath);
            if (File.Exists(target) || Directory.Exists(target))
                throw new IOException(Lang.T("Файл с таким именем уже существует.", "A file with this name already exists."));
            string temp = Path.Combine(Path.GetDirectoryName(target), ".space-" + Guid.NewGuid().ToString("N") + ".part");
            bool ownTemp = false;
            try
            {
                using (var response = Send(Request("GET", path), null, 200))
                using (var source = response.GetResponseStream())
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                                    128 * 1024, FileOptions.SequentialScan))
                {
                    ownTemp = true;
                    Copy(source, output, response.ContentLength, progress, true);
                }
                File.Move(temp, target);
                ownTemp = false;
            }
            finally
            {
                if (ownTemp)
                {
                    try { File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        public int Read(string path, long offset, byte[] buffer, int count)
        {
            bool verified;
            return ReadVersioned(path, offset, buffer, count, null, out verified);
        }

        internal int ReadVersioned(string path, long offset, byte[] buffer, int count, string expected, out bool verified)
        {
            verified = false;
            if (buffer == null) throw new ArgumentNullException("buffer");
            if (count < 0 || count > buffer.Length) throw new ArgumentOutOfRangeException("count");
            if (offset < 0 || (count > 0 && offset > Int64.MaxValue - (count - 1)))
                throw new ArgumentOutOfRangeException("offset");
            if (count == 0) return 0;
            var request = Request("GET", path);
            request.AddRange(offset, offset + (count - 1));
            try
            {
                using (var response = Send(request, null, 200, 206))
                {
                    if (!String.IsNullOrEmpty(expected))
                    {
                        string actual = response.Headers["ETag"];
                        if (!String.IsNullOrEmpty(actual) && actual != expected)
                            throw new IOException(Lang.T("Файл изменился. Откройте его заново.", "File changed. Reopen it."));
                        verified = actual == expected;
                    }
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = Regex.Match(response.Headers["Content-Range"] ?? "",
                            @"^bytes (\d+)-(\d+)/(\d+|\*)$", RegexOptions.IgnoreCase);
                        long start, end;
                        if (!range.Success || !Int64.TryParse(range.Groups[1].Value, out start) ||
                            !Int64.TryParse(range.Groups[2].Value, out end) ||
                            start != offset || end < start || end - start >= count)
                            throw new InvalidDataException(Lang.T("Сервер вернул неверный диапазон.", "Invalid range from the server."));
                        count = (int)(end - start + 1);
                    }
                    else if (offset != 0)
                        throw new InvalidDataException(Lang.T("Сервер проигнорировал запрошенный диапазон.", "The server ignored the requested range."));
                    else if (response.ContentLength >= 0)
                        count = (int)Math.Min(count, response.ContentLength);

                    int done = 0;
                    using (var stream = response.GetResponseStream())
                    {
                        while (done < count)
                        {
                            int n = TransferLimits.Download.Read(stream, buffer, done, count - done);
                            if (n == 0)
                            {
                                if (response.StatusCode == HttpStatusCode.PartialContent || response.ContentLength >= 0)
                                    throw new EndOfStreamException(Lang.T("Передача прервалась.", "Transfer interrupted."));
                                break;
                            }
                            done += n;
                        }
                    }
                    return done;
                }
            }
            catch (DavException e)
            {
                if (e.Code == 416) return 0;
                throw;
            }
        }

        public void Mkdir(string path)
        {
            var request = Request("MKCOL", path);
            request.ContentLength = 0;
            using (Send(request, null, 201)) { }
        }

        public void Delete(string path)
        {
            var request = Request("DELETE", path);
            request.ContentLength = 0;
            using (Send(request, null, 200, 204)) { }
        }

        private static string Guard(string tag){
            return String.IsNullOrEmpty(tag)?"-":Convert.ToBase64String(Encoding.UTF8.GetBytes(tag)).TrimEnd('=').Replace('+','-').Replace('/','_');
        }

        public void Move(string path, string newPath, bool replace,string baseTag=null)
        {
            var request = Request("MOVE", path);
            request.Headers["Destination"] = Url(newPath, false);
            request.Headers["Overwrite"] = replace&&baseTag==null ? "T" : "F";
            if(baseTag!=null){
                request.Headers["X-Space-Base"]=Guard(baseTag);
                request.Headers["X-Space-Replace"]="1";
            }
            request.ContentLength = 0;
            using (Send(request, null, 201, 204)) { }
        }
    }
}
