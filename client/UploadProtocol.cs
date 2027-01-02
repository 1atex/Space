using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace SpaceDrive
{
    internal sealed partial class Dav
    {
        private HttpWebRequest Stage(string action, string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[0-9a-f]{48}\z")) throw new InvalidDataException(Lang.T("Неверная сессия.", "Invalid session."));
            var req = Request("POST", "/_space/upload/v2/" + action);
            req.Headers["X-Space-Session"] = id;
            req.ContentLength = 0;
            req.Timeout = req.ReadWriteTimeout = 45000;
            return req;
        }

        private static void ConfirmV2(HttpWebResponse response)
        {
            if (response.Headers["X-Space-Upload"] != "2")
                throw new InvalidDataException(Lang.T("Сервер не подтвердил протокол докачки.", "The server did not confirm resumable upload support."));
        }

        private static long Confirmed(HttpWebResponse response, out bool done)
        {
            ConfirmV2(response);
            string state = response.Headers["X-Space-Done"];
            long offset;
            if ((state != "1" && state != "0") ||
                !Int64.TryParse(response.Headers["X-Space-Offset"], NumberStyles.None,
                                CultureInfo.InvariantCulture, out offset))
                throw new InvalidDataException(Lang.T("Сервер вернул неверную позицию передачи.", "Invalid transfer offset from server."));
            done = state == "1";
            return offset;
        }

        private static string ConflictPath(HttpWebResponse response,string path){
            string encoded=response.Headers["X-Space-Conflict"];
            if(String.IsNullOrEmpty(encoded))return null;
            string decoded=new UTF8Encoding(false,true).GetString(Convert.FromBase64String(
                encoded.Replace('-','+').Replace('_','/').PadRight((encoded.Length+3)/4*4,'=')));
            int slash=path.LastIndexOf('/');
            if(slash<1||decoded.LastIndexOf('/')!=slash||decoded==path||
                !decoded.StartsWith(path.Substring(0,slash+1),StringComparison.Ordinal)||
                Normalize(decoded,false)!=decoded)throw new InvalidDataException(Lang.T("Сервер вернул неверное имя копии.", "Invalid copy name from server."));
            return decoded;
        }
        public long BeginStage(string id, string path, bool replace, out bool done,string baseTag,out string conflict)
        {
            long deltaBase;
            return BeginStage(id, path, replace, out done, baseTag, out conflict, out deltaBase);
        }

        internal long BeginStage(string id, string path, bool replace, out bool done, string baseTag,
                                 out string conflict, out long deltaBase)
        {
            deltaBase = -1;
            conflict=null;
            var req = Stage("start", id);
            req.Headers["X-Space-Path"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Normalize(path, false)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            req.Headers["X-Space-Size"] = "-1";
            if (replace) req.Headers["X-Space-Overwrite"] = "1";
            else req.Headers["X-Space-Keep-Both"]="1";
            if(baseTag!=null)req.Headers["X-Space-Base"]=Guard(baseTag);
            using (var response = Send(req, null, 200, 404, 405))
            {
                if(baseTag!=null&&response.Headers["X-Space-Guard"]!="1")
                    throw new IOException(Lang.T("Для безопасного сохранения обновите сервер Veldisk до 0.10. Файл остаётся в очереди.", "Update the server to Veldisk 0.10 to save safely. The file stays queued."));
                if ((int)response.StatusCode != 200)
                {
                    if (response.Headers["X-Space-Upload"] == "2")
                        throw Error((int)response.StatusCode, null);
                    done = false;
                    return -1;
                }
                conflict=ConflictPath(response,path);
                if (response.Headers["X-Space-Delta"] == "1")
                {
                    if (!replace) deltaBase = 0;
                    else if (!Int64.TryParse(response.Headers["X-Space-Delta-Base"], NumberStyles.None,
                                             CultureInfo.InvariantCulture, out deltaBase))
                        deltaBase = Int64.MaxValue;
                }
                return Confirmed(response, out done);
            }
        }

        private HttpWebRequest BlockRequest(string action, string id, long offset, int count, long expected, string digest)
        {
            var req = Stage(action, id);
            if(expected>=offset+count)req.Headers["X-Space-Expected"]=expected.ToString(CultureInfo.InvariantCulture);
            req.Headers["X-Space-Offset"] = offset.ToString(CultureInfo.InvariantCulture);
            req.Headers["X-Space-Chunk-SHA256"] = digest;
            return req;
        }

        private static long ConfirmBlock(HttpWebResponse response, long expected)
        {
            bool done;
            long end = Confirmed(response, out done);
            if (done || end != expected)
                throw new InvalidDataException(Lang.T("Сервер не подтвердил запись всей части файла.", "The server did not confirm the entire chunk."));
            return end;
        }

        internal long ReuseStage(string id, long offset, int count, long expected, string digest)
        {
            var req = BlockRequest("reuse", id, offset, count, expected, digest);
            req.Headers["X-Space-Length"] = count.ToString(CultureInfo.InvariantCulture);
            using (var response = Send(req, null, 200, 204))
            {
                if (response.StatusCode != HttpStatusCode.NoContent)
                    return ConfirmBlock(response, offset + count);
                ConfirmBlock(response, offset);
                return -1;
            }
        }

        public long PushStage(string id, long offset, byte[] bytes, int count, long expected=0, string digest=null)
        {
            if (digest == null)
                using (var hash = System.Security.Cryptography.SHA256.Create())
                    digest = Convert.ToBase64String(hash.ComputeHash(bytes, 0, count));
            var req = BlockRequest("chunk", id, offset, count, expected, digest);
            req.ContentType = "application/octet-stream";
            req.ContentLength = count;
            using (var response = Send(req, body => TransferLimits.Upload.Write(body, bytes, count), 200))
                return ConfirmBlock(response, offset + count);
        }

        public bool FinishStage(string id, long size,string path,out string conflict)
        {
            var req = Stage("finish", id);
            req.Headers["X-Space-Size"] = size.ToString(CultureInfo.InvariantCulture);
            using (var response = Send(req, null, 202, 204))
            {
                ConfirmV2(response);
                conflict=ConflictPath(response,path);
                return (int)response.StatusCode == 204;
            }
        }

        public void CancelStage(string id)
        {
            var req = Stage("cancel", id);
            using (var response = Send(req, null, 204, 404)) ConfirmV2(response);
        }

        public void ReadStage(string id, string path, long offset, byte[] bytes, int count)
        {
            var req = Stage("read", id);
            req.Headers["X-Space-Offset"] = offset.ToString(CultureInfo.InvariantCulture);
            req.Headers["X-Space-Length"] = count.ToString(CultureInfo.InvariantCulture);
            using (var response = Send(req, null, 200, 409))
            {
                ConfirmV2(response);
                if ((int)response.StatusCode == 409)
                {
                    // The server can finish publishing while a local reader is active.
                    if (response.Headers["X-Space-Done"] != "1") throw Error(409, null);
                    if (Read(ConflictPath(response,path)??path, offset, bytes, count) != count)
                        throw new EndOfStreamException(Lang.T("Не удалось прочитать опубликованный файл.", "Could not read the published file."));
                    return;
                }
                bool done;
                long end = Confirmed(response, out done);
                if (done || end < offset + count)
                    throw new InvalidDataException(Lang.T("Сервер не подтвердил запрошенный диапазон.", "The server did not confirm the requested range."));
                if (response.ContentLength >= 0 && response.ContentLength != count)
                    throw new InvalidDataException(Lang.T("Сервер вернул неверный размер части.", "Invalid chunk size from server."));
                using (var input = response.GetResponseStream())
                {
                    int received = 0;
                    while (received < count)
                    {
                        int n = TransferLimits.Download.Read(input, bytes, received, count - received);
                        if (n == 0) throw new EndOfStreamException(Lang.T("Чтение части прервалось.", "Chunk read interrupted."));
                        received += n;
                    }
                }
            }
        }
    }
}
