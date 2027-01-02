using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed partial class LanShare
    {
        private sealed class Reply
        {
            public string code { get; set; }
            public string address { get; set; }
            public string fingerprint { get; set; }
            public string pair { get; set; }
            public string ticket { get; set; }
            public string path { get; set; }
            public string etag { get; set; }
            public long size { get; set; }
            public long offset { get; set; }
            public int block { get; set; }
            public string[] hashes { get; set; }
            public Reply[] peers { get; set; }
            public string[] folders { get; set; }
            public bool blocked { get; set; }
        }

        private static bool Hex(string value)
        {
            return value != null && Regex.IsMatch(value, @"\A[a-f0-9]{64}\z");
        }

        private static bool IsCode(string value)
        {
            return value != null && Regex.IsMatch(value, @"\A[0-9]{10}\z");
        }

        private static bool StrongTag(string value)
        {
            return !String.IsNullOrEmpty(value) && value.Length > 2 && value[0] == '"' &&
                value[value.Length - 1] == '"' && value.IndexOfAny(new[] {'\r','\n','\0'}) < 0;
        }

        // Only this HTTPS request carries the account credentials. Neither the
        // credentials nor file paths are included in peer-to-peer messages.
        private static Reply Post(string server, string username, string password, string op, object body)
        {
            int limit = op == "auto" ? 131072 : op == "blocks" || op == "locate" ? 8192 : 32768;
            var json = new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 8 };
            byte[] data = Encoding.UTF8.GetBytes(json.Serialize(body));
            var uri = new Uri("https://" + server + "/_space/api/lan-" + op);
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Method = "POST";
            request.Headers["X-Space"] = "1";
            request.ContentType = "application/json";
            request.ContentLength = data.Length;
            request.Timeout = request.ReadWriteTimeout = op == "blocks" ? 9000 : op == "open" || op == "join" ? 8000 : 3000;
            Installation.Identify(request, username);
            byte[] raw = Encoding.UTF8.GetBytes(username + ":" + password);
            try { request.Headers[HttpRequestHeader.Authorization] = "Basic " + Convert.ToBase64String(raw); }
            finally { Array.Clear(raw, 0, raw.Length); }
            try
            {
                using (var output = request.GetRequestStream()) output.Write(data, 0, data.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var stream = response.GetResponseStream())
                {
                    if (response.ResponseUri != uri) throw new InvalidDataException();
                    return ReadReply(json, stream, response.ContentLength, limit);
                }
            }
            catch (WebException e)
            {
                if (e.Response != null) e.Response.Close();
                throw;
            }
        }

        private static Reply ReadReply(JavaScriptSerializer json, Stream stream, long length, int limit)
        {
            return json.Deserialize<Reply>(AccountApi.ReadUtf8(stream, length, limit, "LAN response too large"));
        }

        private static bool Private(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }

        private static IPEndPoint ParseAddress(string value)
        {
            string[] parts = (value ?? "").Split(':');
            IPAddress ip;
            int port;
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out ip) || ip.ToString() != parts[0] ||
                !Private(ip) || !Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
                port < 1024 || port > 65535)
                throw new InvalidDataException(Lang.T("Проверьте адрес компьютера в локальной сети.", "Check the PC's address on the local network."));
            return new IPEndPoint(ip, port);
        }

        private static System.Collections.Generic.IEnumerable<UnicastIPAddressInformation> Interfaces()
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                foreach (var item in adapter.GetIPProperties().UnicastAddresses)
                    if (Private(item.Address) && item.IPv4Mask != null) yield return item;
            }
        }

        internal static string[] Addresses()
        {
            var addresses = new System.Collections.Generic.List<string>();
            try
            {
                foreach (var item in Interfaces())
                {
                    string ip = item.Address.ToString();
                    if (!addresses.Contains(ip)) addresses.Add(ip);
                }
            }
            catch (NetworkInformationException) { }
            return addresses.ToArray();
        }

        // Only connect to a numeric RFC1918 address on a directly attached subnet.
        // Never follow a portal response to a DNS name, proxy or arbitrary host.
        private static bool Direct(IPAddress local, IPAddress remote)
        {
            if (!Private(remote)) return false;
            byte[] dst = remote.GetAddressBytes();
            bool found = false;
            foreach (var item in Interfaces())
            {
                if (item.Address.Equals(remote)) return false;
                if (local != null && !local.Equals(item.Address)) continue;
                byte[] src = item.Address.GetAddressBytes(), mask = item.IPv4Mask.GetAddressBytes();
                bool match = mask[0] != 0, hasZeros = false, hasOnes = false;
                for (int i = 0; i < 4; i++)
                {
                    if ((dst[i] & mask[i]) != (src[i] & mask[i])) match = false;
                    if ((dst[i] | mask[i]) != 255) hasZeros = true;
                    if ((dst[i] & ~mask[i]) != 0) hasOnes = true;
                }
                if (match && hasZeros && hasOnes) found = true;
            }
            return found;
        }
    }
}
