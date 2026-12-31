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
        public long capacityBytes { get; set; }
        public bool owner { get; set; }
        public FolderQuota[] folders { get; set; }
    }

    internal static class AccountApi
    {
        const int Limit = 2 * 1024 * 1024;
        internal const string BrowserRequired="Включена двухфакторная защита. Выберите «Войти через браузер» в окне входа.";

        // The text box accepts a bare HTTPS host or a copied Space link. Parsing
        // never opens a URL or replays the invitation fragment or query string.
        internal static string Address(string value)
        {
            string input=(value??"").Trim();
            if(input.Length>4096 || input.Any(char.IsControl) || input.Contains("\\"))
                throw new InvalidDataException("Проверьте адрес сервера Space.");
            bool full=input.StartsWith("https://",StringComparison.OrdinalIgnoreCase);
            if(full)input=input.Substring(8);
            int slash=input.IndexOf('/');
            if(slash>=0){
                string path=input.Substring(slash);
                if(path!="/" && (!full || !(path=="/space" || path.StartsWith("/space/",StringComparison.Ordinal))))
                    throw new InvalidDataException("Нужен адрес HTTPS или ссылка на страницу Space.");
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
                throw new InvalidDataException("Укажите домен сервера без пути, например drive.example.org.");
            if (String.IsNullOrWhiteSpace(username) || username.Contains(":") || username.Any(char.IsControl))
                throw new InvalidDataException("Проверьте логин.");
        }

        // A missing API is tolerated only for an existing profile during a server upgrade.
        // The caller must still check DAV credentials before mounting. Never reuse owner status.
        public static AccountInfo Fetch(string server, string username, string password, bool existing)
        {
            Validate(server, username);
            if (String.IsNullOrEmpty(password)) throw new InvalidDataException("Введите пароль.");
            var url = new Uri("https://" + server + "/_space/api/profile");
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.AllowAutoRedirect = false;
            req.Proxy = null;
            req.Method = "GET";
            Installation.Identify(req,username);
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
                        throw new InvalidDataException("Проверьте адрес сервера. Переадресация входа запрещена.");
                    if (response.ContentLength > Limit)
                        throw new InvalidDataException("Профиль слишком большой.");
                    using (var body = response.GetResponseStream())
                    using (var bytes = new MemoryStream())
                    {
                        byte[] chunk = new byte[8192];
                        int n;
                        while ((n = body.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            if (bytes.Length + n > Limit) throw new InvalidDataException("Профиль слишком большой.");
                            bytes.Write(chunk, 0, n);
                        }
                        return Parse(Encoding.UTF8.GetString(bytes.ToArray()), username);
                    }
                }
            }
            catch (WebException ex)
            {
                using (var response = ex.Response as HttpWebResponse)
                {
                    int code = response == null ? 0 : (int)response.StatusCode;
                    if (code == 403 && response.Headers["X-Space-MFA"] == "required")
                        throw new UnauthorizedAccessException(BrowserRequired);
                    if (code == 401) throw new UnauthorizedAccessException("Проверьте логин и пароль.");
                    if (code == 403) throw new UnauthorizedAccessException("Нет доступа к этому диску.");
                    if (code == 429) throw new IOException("Слишком много попыток. Попробуйте позже.");
                    if (ex.Status == WebExceptionStatus.TrustFailure || ex.Status == WebExceptionStatus.SecureChannelFailure)
                        throw new IOException("Проверьте адрес и HTTPS-сертификат сервера.");
                    if (existing && (code == 0 || code == 404 || code == 405 || code >= 500)) return null;
                    throw new IOException(code == 404 ? "На сервере не найден профиль Space." :
                        "Не удалось загрузить профиль. Проверьте адрес сервера и подключение.");
                }
            }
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
                throw new InvalidDataException("Сервер вернул некорректный профиль.");
            }
            if (info == null || !String.Equals(info.username, expected, StringComparison.Ordinal) ||
                info.capacityBytes <= 0 || info.folders == null ||
                info.folders.Any(f => f == null || String.IsNullOrWhiteSpace(f.name) ||
                    (f.role != "write" && f.role != "read") || f.usedBytes < 0 || f.quotaBytes < 0))
                throw new InvalidDataException("Проверьте логин и доступные папки на сервере.");
            return info;
        }
    }
}
