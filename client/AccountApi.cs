using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed class FolderQuota
    {
        public string id { get; set; }
        public string name { get; set; }
        public string workspaceId { get; set; }
        public string workspaceName { get; set; }
        public string kind { get; set; }
        public string personalUser { get; set; }
        public string role { get; set; }
        public long quotaBytes { get; set; }
        public long usedBytes { get; set; }
    }

    internal sealed class AccountInfo
    {
        public string username { get; set; }
        public string displayName { get; set; }
        public long capacityBytes { get; set; }
        public bool owner { get; set; }
        public FolderQuota[] folders { get; set; }
    }

    internal static class AccountApi
    {
        const int Limit = 2 * 1024 * 1024;
        internal static string BrowserRequired {get{return Lang.T("Включена двухфакторная защита. Выберите «Войти через браузер» в окне входа.", "Two-factor authentication is on. Choose “Sign in with browser” on the sign-in screen.");}}

        // The text box accepts a bare HTTPS host or a copied Space link. Parsing
        // never opens a URL or replays the invitation fragment or query string.
        internal static string Address(string value)
        {
            string input=(value??"").Trim();
            if(input.Length>4096 || input.Any(char.IsControl) || input.Contains("\\"))
                throw new InvalidDataException(Lang.T("Проверьте адрес сервера Veldisk.", "Check the Veldisk server address."));
            bool full=input.StartsWith("https://",StringComparison.OrdinalIgnoreCase);
            if(full)input=input.Substring(8);
            int slash=input.IndexOf('/');
            if(slash>=0){
                string path=input.Substring(slash);
                if(path!="/" && (!full || !(path=="/space" || path.StartsWith("/space/",StringComparison.Ordinal))))
                    throw new InvalidDataException(Lang.T("Нужен адрес HTTPS или ссылка на страницу Veldisk.", "Enter an HTTPS address or a link to a Veldisk page."));
                input=input.Substring(0,slash);
            }
            if(input.EndsWith(":443",StringComparison.Ordinal))input=input.Substring(0,input.Length-4);
            Validate(input,"user");
            return input.ToLowerInvariant();
        }

        public static void Validate(string server, string username)
        {
            Uri origin;
            if (String.IsNullOrEmpty(server) || server.Length > 259 ||
                !Regex.IsMatch(server, @"\A(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[A-Za-z0-9-]{1,63}(?::[0-9]{1,5})?\z") ||
                !Uri.TryCreate("https://" + server + "/", UriKind.Absolute, out origin) ||
                origin.Port < 1 || origin.UserInfo.Length != 0 || origin.HostNameType != UriHostNameType.Dns ||
                !String.Equals(origin.Authority, server, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Lang.T("Укажите домен сервера без пути, например drive.example.org.", "Enter just the server domain, e.g. drive.example.org."));
            if (String.IsNullOrWhiteSpace(username) || username.Contains(":") || username.Any(char.IsControl))
                throw new InvalidDataException(Lang.T("Проверьте логин.", "Check your username."));
        }

        // A missing API is tolerated only for an existing profile during a server upgrade.
        // The caller must still check DAV credentials before mounting. Never reuse owner status.
        public static AccountInfo Fetch(string server, string username, string password, bool existing, string spelling = null)
        {
            Validate(server, username);
            if (String.IsNullOrEmpty(password)) throw new InvalidDataException(Lang.T("Введите пароль.", "Enter your password."));
            var url = new Uri("https://" + server + "/_space/api/profile");
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.AllowAutoRedirect = false;
            req.Proxy = null;
            req.Method = "GET";
            Installation.Identify(req,username);
            if (!String.IsNullOrEmpty(spelling) && spelling!=username && String.Equals(spelling,username,StringComparison.OrdinalIgnoreCase) &&
                System.Text.RegularExpressions.Regex.IsMatch(spelling,@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,62}\z"))
                req.Headers["X-Space-Name-Case"]=spelling;
            req.Accept = "application/json";
            req.Timeout = 12000;
            req.ReadWriteTimeout = 12000;
            req.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
            byte[] raw = Encoding.UTF8.GetBytes(username + ":" + password);
            try { req.Headers[HttpRequestHeader.Authorization] = "Basic " + Convert.ToBase64String(raw); }
            finally { Array.Clear(raw, 0, raw.Length); }

            try
            {
                using (var response = (HttpWebResponse)req.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK || response.ResponseUri != url)
                        throw new InvalidDataException(Lang.T("Проверьте адрес сервера. Переадресация входа запрещена.", "Check the server address. Redirects are blocked during sign-in."));
                    using (var body = response.GetResponseStream())
                        return Parse(ReadUtf8(body, response.ContentLength, Limit,
                            Lang.T("Профиль слишком большой.", "The profile is too large.")), username);
                }
            }
            catch (WebException ex)
            {
                using (var response = ex.Response as HttpWebResponse)
                {
                    int code = response == null ? 0 : (int)response.StatusCode;
                    if (code == 403 && response.Headers["X-Space-MFA"] == "required")
                        throw new UnauthorizedAccessException(BrowserRequired);
                    if (code == 401) throw new UnauthorizedAccessException(Lang.T("Проверьте логин и пароль.", "Check your username and password."));
                    if (code == 403) throw new UnauthorizedAccessException(Lang.T("Нет доступа к этому диску.", "You don't have access to this drive."));
                    if (code == 429) throw new IOException(Lang.T("Слишком много попыток. Попробуйте позже.", "Too many attempts. Try again later."));
                    if (ex.Status == WebExceptionStatus.TrustFailure || ex.Status == WebExceptionStatus.SecureChannelFailure)
                        throw new IOException(Lang.T("Проверьте адрес и HTTPS-сертификат сервера.", "Check the server address and HTTPS certificate."));
                    if (existing && (code == 0 || code == 404 || code == 405 || code >= 500)) return null;
                    throw new IOException(code == 404 ? Lang.T("На сервере не найден профиль Veldisk.", "Veldisk could not find a profile on this server.") :
                        Lang.T("Не удалось загрузить профиль. Проверьте адрес сервера и подключение.", "Could not load your profile. Check the server address and connection."));
                }
            }
        }

        // A declared size can avoid both the scratch buffer and a full payload copy.
        // Chunked responses grow only while there is more data to read.
        internal static string ReadUtf8(Stream body, long declared, int limit, string tooLarge)
        {
            if (declared > limit) throw new InvalidDataException(tooLarge);
            var bytes = new byte[declared >= 0 ? (int)declared : Math.Min(4096, limit)];
            int used = 0;
            while (true)
            {
                if (used == bytes.Length)
                {
                    int next = body.ReadByte();
                    if (next < 0) break;
                    if (used == limit) throw new InvalidDataException(tooLarge);
                    Array.Resize(ref bytes, Math.Min(limit, Math.Max(256, used * 2)));
                    bytes[used++] = (byte)next;
                    continue;
                }
                int n = body.Read(bytes, used, bytes.Length - used);
                if (n == 0) break;
                used += n;
            }
            return Encoding.UTF8.GetString(bytes, 0, used);
        }

        internal static AccountInfo Parse(string json, string expected)
        {
            AccountInfo info;
            try
            {
                info = new JavaScriptSerializer { MaxJsonLength = Limit, RecursionLimit = 12 }
                    .Deserialize<AccountInfo>(json);
            }
            catch (Exception)
            {
                throw new InvalidDataException(Lang.T("Сервер вернул некорректный профиль.", "Invalid profile from the server."));
            }
            if (info == null || !String.Equals(info.username, expected, StringComparison.Ordinal) ||
                info.capacityBytes <= 0 || info.folders == null ||
                info.folders.Any(f => f == null || String.IsNullOrWhiteSpace(f.name) ||
                    (f.id != null && !Regex.IsMatch(f.id, @"\A[a-z0-9][a-z0-9_-]{0,62}\z")) ||
                    (f.role != "write" && f.role != "read") || f.usedBytes < 0 || f.quotaBytes < 0))
                throw new InvalidDataException(Lang.T("Проверьте логин и доступные папки на сервере.", "Check your username and folder access on the server."));
            return info;
        }
    }
}
