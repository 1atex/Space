#if DESKTOP_HOST
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal static class DesktopHost
    {
        static byte[] Resource(string name)
        {
            using (var stream = typeof(DesktopHost).Assembly.GetManifestResourceStream("desktop." + name))
            {
                if (stream == null) throw new InvalidDataException();
                byte[] bytes = new byte[checked((int)stream.Length)];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read == 0) throw new EndOfStreamException();
                    offset += read;
                }
                return bytes;
            }
        }

        static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        // The native x86 loader requires an absolute on-disk location. Keep a
        // read handle until shutdown so a parallel update cannot change it.
        static FileStream PrepareLoader(string root)
        {
            const string name = "WebView2Loader.dll";
            byte[] bytes = Resource(name);
            string hash = Hash(bytes);
            string folder = Path.Combine(root, "Runtime", hash);
            Directory.CreateDirectory(folder);
            string filename = Path.Combine(folder, name);
            if (!File.Exists(filename))
            {
                string temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllBytes(temp, bytes);
                    try { File.Move(temp, filename); }
                    catch (IOException) { if (!File.Exists(filename)) throw; }
                }
                finally { File.Delete(temp); }
            }
            var stream = File.Open(filename, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                using (var sha = SHA256.Create())
                {
                    if (stream.Length != bytes.Length || BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != hash)
                        throw new InvalidDataException();
                }
                foreach (string doc in new[] { "LICENSE.txt", "NOTICE.txt" })
                {
                    string path = Path.Combine(folder, doc);
                    if (!File.Exists(path))
                    {
                        try
                        {
                            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                            {
                                byte[] data = Resource(doc);
                                output.Write(data, 0, data.Length);
                            }
                        }
                        catch (IOException) { if (!File.Exists(path)) throw; }
                    }
                }
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }

        internal static void Run(string url, string profileId, bool english, Action<Action<string>> onReady)
        {
            if (String.IsNullOrWhiteSpace(profileId)) return;
            try
            {
                Uri origin = new Uri(url, UriKind.Absolute);
#if DESKTOP_SMOKE
                string root = Path.Combine(profileId, "Data");
#else
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                           "SpaceDrive", "WebView2");
#endif
                string folder = Hash(Encoding.UTF8.GetBytes(origin.GetLeftPart(UriPartial.Authority) + "\n" + profileId));
                using (var loader = PrepareLoader(root))
                {
                    var libraries = new Dictionary<string, Assembly>();
                    ResolveEventHandler resolve = delegate(object sender, ResolveEventArgs e)
                    {
                        Assembly candidate;
                        return libraries.TryGetValue(e.Name, out candidate) ? candidate : null;
                    };
                    AppDomain.CurrentDomain.AssemblyResolve += resolve;
                    try
                    {
                        foreach (string name in new[] { "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll" })
                        {
                            Assembly a = Assembly.Load(Resource(name));
                            libraries.Add(a.FullName, a);
                        }
                        Assembly window = Assembly.Load(Resource("Veldisk.Desktop.dll"));
                        window.GetType("Veldisk.DesktopWindow", true).GetMethod("Run").Invoke(null, new object[] {
                            url, Path.Combine(root, "Profiles", folder), Path.GetDirectoryName(loader.Name), english, onReady
                        });
                    }
                    finally { AppDomain.CurrentDomain.AssemblyResolve -= resolve; }
                }
            }
            catch (Exception)
            {
#if DESKTOP_SMOKE
                throw;
#else
                MessageBox.Show(english ? "Could not load the Veldisk window. Check the application files and available disk space."
                    : "Не удалось открыть окно Veldisk. Проверьте файлы приложения и свободное место на диске.",
                    "Veldisk", MessageBoxButtons.OK, MessageBoxIcon.Error);
#endif
            }
        }
    }
}
#endif
