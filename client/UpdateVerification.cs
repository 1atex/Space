using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Cache;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal static partial class Updater
    {
        internal static volatile string LastVerifiedVersion;
        internal static volatile bool WaitingForWave;
        internal static readonly string PilotFile = Path.Combine(Program.Root, "early-updates");
        internal static bool Pilot { get { return File.Exists(PilotFile); } }
        internal static string Channel(string host) {
            return ForServer(host) ? (Official ? "official" : "custom") : "manual";
        }
        internal static string Group(string identity, bool pilot) {
            if (pilot) return "pilot";
            Guid id;
            if (!Guid.TryParseExact(identity, "N", out id)) return "99";
            return (BitConverter.ToUInt32(id.ToByteArray(),0) % 100).ToString(CultureInfo.InvariantCulture);
        }
        static string UpdateGroup() {
            try { return Group(File.ReadAllText(Path.Combine(Program.Root,"installation.id")).Trim(), Pilot); }
            catch (IOException) { return "99"; }
            catch (UnauthorizedAccessException) { return "99"; }
        }
        internal static readonly Lazy<string> RolledBack = new Lazy<string>(delegate {
            try {
                string v = ReadText(Rejected);
                return ParseVersion(v) > Own.GetName().Version ? v : null;
            } catch (Exception) { return null; }
        });

        private const int ManifestLimit = 16384;
        private const int ImageLimit = 32 * 1024 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Assembly Own = typeof(Updater).Assembly;
        private static readonly Lazy<string> Key = new Lazy<string>(delegate { return PublicKey(Own); });
        internal static readonly bool Official = Array.IndexOf(Own.GetManifestResourceNames(), "official-server.txt") >= 0;
        private static readonly Lazy<string> Host = new Lazy<string>(delegate {
            using (var stream = Own.GetManifestResourceStream(Official ? "official-server.txt" : "default-server.txt"))
            {
                if (stream == null || stream.Length > 1024) return "";
                using (var reader = new StreamReader(stream, Utf8))
                    return reader.ReadToEnd().Trim();
            }
        });
        internal static string Publisher { get {return Host.Value;} }
        internal static bool ForServer(string server)
        {
            return !String.IsNullOrEmpty(server) && !String.IsNullOrEmpty(Publisher)
                && (Official || String.Equals(server, Publisher, StringComparison.OrdinalIgnoreCase)) && Enabled;
        }
        private static readonly CultureInfo Numeric = CultureInfo.InvariantCulture;

        public static bool Enabled
        {
            get { try { return Key.Value != null; } catch { return false; } }
        }

        private sealed class Release
        {
            public string Version, Hash, Text;
            public int Size;
            public Version Number;
        }

        private static RSACryptoServiceProvider Rsa()
        {
            var parameters = new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey };
            return new RSACryptoServiceProvider(parameters) { PersistKeyInCsp = false };
        }

        private static string PublicKey(Assembly assembly)
        {
            using (Stream stream = assembly.GetManifestResourceStream("update-key.xml"))
            {
                if (stream == null) return null;
                if (stream.Length > ManifestLimit) throw new InvalidDataException(Lang.T("Некорректный ключ обновлений.", "Invalid update key."));
                using (var rsa = Rsa())
                using (var reader = new StreamReader(stream, Utf8))
                {
                    rsa.FromXmlString(reader.ReadToEnd());
                    if (!rsa.PublicOnly || rsa.KeySize < 2048) throw new InvalidDataException(Lang.T("Некорректный ключ обновлений.", "Invalid update key."));
                    return rsa.ToXmlString(false);
                }
            }
        }

        private static Version ParseVersion(string value)
        {
            Version v;
            if (value == null || !Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}\z")
                || !Version.TryParse(value, out v) || v.Major >= 65535 || v.Minor >= 65535 || v.Build >= 65535)
                throw new InvalidDataException(Lang.T("Некорректный номер версии Veldisk.", "Invalid Veldisk version number."));
            return new Version(v.Major, v.Minor, v.Build, 0);
        }

        private static bool ValidHash(string text)
        {
            return Regex.IsMatch(text ?? "", @"\A[0-9a-f]{64}\z");
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static Release VerifyOffer(string text)
        {
            if (!Enabled) throw new InvalidOperationException(Lang.T("В сборке отсутствует ключ обновлений.", "This build has no update key."));
            var parser = new JavaScriptSerializer { MaxJsonLength = ManifestLimit, RecursionLimit = 4 };
            var fields = parser.DeserializeObject(text) as Dictionary<string, object>;
            if (fields == null || fields.Count != 4 || !fields.ContainsKey("version") ||
                !fields.ContainsKey("size") || !fields.ContainsKey("sha256") || !fields.ContainsKey("signature") ||
                !(fields["size"] is int) || !(fields["signature"] is string))
                throw new InvalidDataException(Lang.T("Некорректный ответ службы обновлений.", "Invalid update service response."));
            var r = new Release { Text = text, Version = fields["version"] as string,
                Hash = fields["sha256"] as string, Size = (int)fields["size"] };
            r.Number = ParseVersion(r.Version);
            if (r.Size <= 0 || r.Size > ImageLimit || !ValidHash(r.Hash))
                throw new InvalidDataException(Lang.T("Некорректный размер или контрольная сумма обновления.", "Invalid update size or checksum."));
            byte[] statement = Utf8.GetBytes("SpaceDrive/update/v1\n" + r.Version + "\n" +
                r.Size.ToString(Numeric) + "\n" + r.Hash + "\n");
            byte[] signature = Convert.FromBase64String((string)fields["signature"]);
            using (var rsa = Rsa())
            {
                rsa.FromXmlString(Key.Value);
                if (signature.Length != rsa.KeySize / 8 ||
                    !rsa.VerifyData(statement, CryptoConfig.MapNameToOID("SHA256"), signature))
                    throw new InvalidDataException(Lang.T("Подпись обновления не прошла проверку.", "Update signature check failed."));
            }
            return r;
        }

        private static byte[] ReadExact(Stream stream, int size)
        {
            byte[] data = new byte[size];
            int pos = 0;
            while (pos < size)
            {
                int n = stream.Read(data, pos, size - pos);
                if (n == 0) throw new EndOfStreamException(Lang.T("Загрузка обновления прервалась.", "Update download interrupted."));
                pos += n;
            }
            if (stream.ReadByte() != -1) throw new InvalidDataException(Lang.T("Неверный размер обновления.", "Invalid update size."));
            return data;
        }

        // Check the signed digest before opening any candidate PE metadata. Reflection-only
        // loading from bytes avoids running module initializers and does not lock the file.
        private static void VerifyImage(byte[] bytes, string digest, Version version)
        {
            if (bytes.Length == 0 || bytes.Length > ImageLimit || Hash(bytes) != digest)
                throw new InvalidDataException(Lang.T("Контрольная сумма Space.exe не совпала.", "Space.exe checksum mismatch."));
            // Reflection-only loads of the same assembly identity from two byte arrays
            // conflict in the default AppDomain. Use a short-lived domain per inspection.
            var settings = new AppDomainSetup {
                ApplicationBase = Path.GetDirectoryName(Own.Location),
                DisallowCodeDownload = true, DisallowBindingRedirects = true, DisallowPublisherPolicy = true
            };
            AppDomain domain = AppDomain.CreateDomain("Space image metadata", null, settings);
            try
            {
                var reader = (Inspector)domain.CreateInstanceFromAndUnwrap(Own.Location, typeof(Inspector).FullName);
                if (!reader.Valid(bytes, version, Key.Value))
                    throw new InvalidDataException(Lang.T("Не совпадают имя, версия, архитектура или ключ обновления.", "Name, version, architecture or update key mismatch."));
            }
            finally { AppDomain.Unload(domain); }
        }

        public sealed class Inspector : MarshalByRefObject
        {
            public bool Valid(byte[] bytes, Version version, string key)
            {
                Assembly assembly = Assembly.ReflectionOnlyLoad(bytes);
                AssemblyName name = assembly.GetName();
                return name.Name == "Space" && name.Version == version &&
                    name.ProcessorArchitecture == ProcessorArchitecture.X86 && PublicKey(assembly) == key;
            }
        }

        private static byte[] Get(string server, string route, int length, out bool held)
        {
            if (!ForServer(server)) throw new InvalidOperationException(Lang.T("Сервер не совпадает с издателем этой сборки.", "The server does not match this build's publisher."));
            held = false;
            server = Publisher;
            AccountApi.Validate(server, "update");
            var url = new Uri("https://" + server + route);
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            if (length == 0) request.Headers["X-Space-Update-Group"] = UpdateGroup();
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.UseDefaultCredentials = false;
            request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
            request.Timeout = length > 0 ? 45000 : 10000;
            request.ReadWriteTimeout = request.Timeout;
            request.UserAgent = "SpaceDrive/" + Own.GetName().Version.ToString(3);
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK || response.ResponseUri != url)
                        throw new InvalidDataException(Lang.T("Неожиданный адрес ответа службы обновлений.", "Unexpected update response address."));
                    held = response.Headers["X-Space-Rollout"] == "wait";
                    using (var body = response.GetResponseStream())
                    {
                        if (length > 0)
                        {
                            if (response.ContentLength >= 0 && response.ContentLength != length)
                                throw new InvalidDataException(Lang.T("Размер обновления не совпал.", "Update size mismatch."));
                            return ReadExact(body, length);
                        }
                        byte[] data = new byte[ManifestLimit + 1];
                        int n, count = 0;
                        while ((n = body.Read(data, count, data.Length - count)) != 0)
                        {
                            count += n;
                            if (count > ManifestLimit) throw new InvalidDataException(Lang.T("Ответ службы обновлений слишком велик.", "Update service response too large."));
                        }
                        Array.Resize(ref data, count);
                        return data;
                    }
                }
            }
            catch (WebException e)
            {
                using (var response = e.Response as HttpWebResponse)
                {
                    throw new IOException(Lang.T("Служба обновлений недоступна.", "Update service unavailable."), e);
                }
            }
        }

        private static Release Offer(string server)
        {
            if (!ForServer(server) || Trial || File.Exists(Journal)) return null;
            bool held;
            byte[] data = Get(server, "/_space/api/update", 0, out held);
            if (data == null) return null;
            var release = VerifyOffer(Utf8.GetString(data));
            LastVerifiedVersion = release.Version;
            WaitingForWave = held && release.Number > Own.GetName().Version;
            return !WaitingForWave && Eligible(release) ? release : null;
        }

        private static bool Eligible(Release release)
        {
            if (release.Number <= Own.GetName().Version) return false;
            if (File.Exists(Rejected) && ParseVersion(ReadText(Rejected)) >= release.Number)
                throw new InvalidOperationException(Lang.T("Обновление ", "Update ") + release.Version +
                    Lang.T(" заблокировано после неудачной установки. Дождитесь следующего выпуска.", " blocked after a failed installation. Wait for the next release."));
            return true;
        }

        public static string Check(string server)
        {
            var release = Offer(server);
            return release == null ? null : release.Version;
        }

        internal static string CheckAndDownload(string server, Action<string> downloading)
        {
            var offer = Offer(server);
            if (offer == null) return null;
            downloading(offer.Version);
            DownloadOffer(server, offer);
            return offer.Version;
        }

        public static void Download(string server, string version)
        {
            var offer = Offer(server);
            if (offer == null || offer.Version != version)
                throw new InvalidOperationException(Lang.T("Версия изменилась. Проверьте обновления ещё раз.", "Version changed. Check for updates again."));
            DownloadOffer(server, offer);
        }

        private static void DownloadOffer(string server, Release offer)
        {
            bool ignored;
            byte[] bytes = Get(server, "/space/Space.exe?sha256=" + offer.Hash, offer.Size, out ignored);
            SaveCandidate(offer, bytes);
        }

        private static void SaveCandidate(Release release, byte[] bytes)
        {
            if (!Eligible(release) || bytes.Length != release.Size)
                throw new InvalidDataException(Lang.T("Эта сборка недоступна для обновления.", "This build is unavailable for updates."));
            VerifyImage(bytes, release.Hash, release.Number);
            using (Acquire())
            {
                if (File.Exists(Journal)) throw new IOException(Lang.T("Обновление уже выполняется.", "Update already in progress."));
                Atomic(Candidate, bytes);
                Atomic(Manifest, Utf8.GetBytes(release.Text));
            }
        }
    }
}
