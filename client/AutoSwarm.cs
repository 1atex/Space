using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed partial class LanShare
    {
        private sealed class AutoSettings
        {
            public bool enabled { get; set; }
            public string device { get; set; }
            public string[] folders { get; set; }
            public int rate { get; set; }
            public bool battery { get; set; }
            public long pause { get; set; }
        }

        private readonly Func<IPAddress> trustedAddress = TrustedAddress;
        private readonly List<Session> autoPeers = new List<Session>();
        private Session autoHost;
        private Timer autoTimer;
        private AutoSettings options = new AutoSettings { folders = Array.Empty<string>(), battery = true };
        private string[] available = Array.Empty<string>();
        private bool refreshing, again, withdraw, checkPolicyFirst;
        private int lastLookup = unchecked(Environment.TickCount - 45000);
        private string autoStatus = "";

        internal bool AutoEnabled { get { lock (gate) return options.enabled; } }
        internal int AutoRate { get { lock (gate) return options.rate; } }
        internal bool AutoBattery { get { lock (gate) return options.battery; } }
        internal DateTime AutoPauseUntil { get { lock (gate) return new DateTime(options.pause, DateTimeKind.Utc); } }
        internal string[] AutoFolders { get { lock (gate) return (string[])options.folders.Clone(); } }
        internal string[] AvailableFolders { get { lock (gate) return (string[])available.Clone(); } }
        internal string AutoStatus { get { lock (gate) return autoStatus; } }
        internal bool AutoPaused { get { lock (gate) return Paused(options); } }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out Power power);

        [StructLayout(LayoutKind.Sequential)]
        private struct Power
        {
            internal byte Line, Flag, Percent, Saver;
            internal int Left, Lifetime;
        }

        private int checkedPower = unchecked(Environment.TickCount - 2000);
        private bool unplugged;

        private bool Paused(AutoSettings settings)
        {
            if (!settings.enabled) return false;
            if (settings.pause > DateTime.UtcNow.Ticks) return true;
            if (!settings.battery) return false;
            int now = Environment.TickCount;
            if (unchecked((uint)(now - checkedPower)) >= 1000)
            {
                Power power;
                unplugged = !GetSystemPowerStatus(out power) || power.Line == 0;
                checkedPower = now;
            }
            return unplugged;
        }

        private static bool ValidRoots(string[] folders)
        {
            if (folders == null || folders.Length > 32) return false;
            foreach (var name in folders)
                if (String.IsNullOrWhiteSpace(name) || name.Length > 255 || name == "." || name == ".." ||
                    name.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0) return false;
            return true;
        }

        private static bool InRoots(string[] folders, string path)
        {
            if (String.IsNullOrEmpty(path) || path[0] != '/' || path.IndexOf('\\') >= 0 ||
                path.Contains("/../") || path.Contains("/./") || path.Contains("//") ||
                path.EndsWith("/..", StringComparison.Ordinal) || path.EndsWith("/.", StringComparison.Ordinal)) return false;
            int split = path.IndexOf('/', 1);
            if (split < 2 || split == path.Length - 1) return false;
            foreach (var root in folders)
                if (root.Length == split - 1 && String.CompareOrdinal(path, 1, root, 0, root.Length) == 0) return true;
            return false;
        }

        private string AutoFile { get { return trustFile + ".auto"; } }

        private void SaveAuto(AutoSettings settings)
        {
            if (trustFile == null) throw new InvalidOperationException();
            string temp = AutoFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] raw = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(settings));
            try
            {
                File.WriteAllBytes(temp, ProtectedData.Protect(raw, entropy, DataProtectionScope.CurrentUser));
                if (File.Exists(AutoFile)) File.Replace(temp, AutoFile, null);
                else File.Move(temp, AutoFile);
            }
            finally
            {
                Array.Clear(raw, 0, raw.Length);
                try { File.Delete(temp); } catch (Exception) { }
            }
        }

        private void RestoreAuto()
        {
            if (trustFile == null || !File.Exists(AutoFile)) return;
            try
            {
                if (new FileInfo(AutoFile).Length > 65536) return;
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(AutoFile), entropy, DataProtectionScope.CurrentUser);
                AutoSettings settings;
                try { settings = new JavaScriptSerializer().Deserialize<AutoSettings>(Encoding.UTF8.GetString(raw)); }
                finally { Array.Clear(raw, 0, raw.Length); }
                if (settings == null || !Hex(settings.device) || !ValidRoots(settings.folders) ||
                    settings.rate < 0 || settings.rate > 128 || settings.pause < 0 || settings.pause > DateTime.MaxValue.Ticks) return;
                lock (gate)
                {
                    options = settings;
                    if (settings.enabled) StartAuto();
                }
            }
            catch (Exception) { } // Missing or unreadable consent never enables sharing.
        }

        internal void ConfigureAuto(bool enabled, string[] folders, int rate, bool battery, DateTime pauseUntilUtc)
        {
            if (!ValidRoots(folders) || rate < 0 || rate > 128) throw new ArgumentException();
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("AutoSwarm");
                var settings = new AutoSettings {
                    enabled = enabled, folders = (string[])folders.Clone(), rate = rate,
                    battery = battery, pause = pauseUntilUtc.Ticks, device = options.device
                };
                if (settings.device == null)
                {
                    var id = new byte[32];
                    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(id);
                    settings.device = BitConverter.ToString(id).Replace("-", "").ToLowerInvariant();
                    Array.Clear(id, 0, id.Length);
                }
                try { SaveAuto(settings); }
                catch (Exception)
                {
                    StopAuto(false);
                    throw new IOException(Lang.T("Не удалось сохранить настройки AutoSwarm.", "Could not save AutoSwarm settings."));
                }
                StopAuto(true);
                options = settings;
                if (enabled) StartAuto();
                else { withdraw = true; RefreshAuto(); }
            }
        }

        private void StartAuto()
        {
            autoStatus = Lang.T("Поиск источников…", "Looking for sources…");
            checkPolicyFirst = false;
            lastLookup = unchecked(Environment.TickCount - 45000);
            autoTimer = new Timer(delegate { RefreshAuto(); }, null, 0, 45000);
        }

        private void CloseAutoSessions()
        {
            if (autoHost != null) autoHost.Dispose();
            autoHost = null;
            foreach (var peer in autoPeers) peer.Dispose();
            autoPeers.Clear();
        }

        private void StopAuto(bool keep)
        {
            if (autoTimer != null) autoTimer.Dispose();
            autoTimer = null;
            CloseAutoSessions();
            autoStatus = "";
            if (keep || !options.enabled) return;
            options = new AutoSettings { enabled = false, device = options.device, folders = Array.Empty<string>(), battery = true };
            try { SaveAuto(options); }
            catch (Exception) { try { File.Delete(AutoFile); } catch (Exception) { } }
            withdraw = true;
            RefreshAuto();
        }

        internal void RefreshAuto()
        {
            lock (gate)
            {
                if (disposed) return;
                if (refreshing) { again = true; return; }
                refreshing = true;
                ThreadPool.QueueUserWorkItem(RunAuto);
            }
        }

        // A pin can start before the first heartbeat returns. Limit the wait to
        // a single background job. Interactive Explorer page reads never wait.
        private bool TryFreshDiscovery()
        {
            lock (gate)
            {
                if (disposed || !options.enabled || unchecked((uint)(Environment.TickCount - lastLookup)) < 15000) return false;
                if (!refreshing) RefreshAuto();
                lastLookup = Environment.TickCount;
                return Monitor.Wait(gate, 650) && !disposed;
            }
        }

        private void RunAuto(object ignored)
        {
            AutoSettings settings;
            bool retiring;
            lock (gate)
            {
                settings = options;
                retiring = withdraw;
                withdraw = false;
            }
            try
            {
                if (retiring && !settings.enabled)
                    post("auto", new { device = settings.device, disabled = true, address = "", fingerprint = "", folders = Array.Empty<string>() });
                else if (settings.enabled) SyncAuto(settings);
                else
                {
                    var list = post("folders", new { });
                    lock (gate)
                        if (!disposed && settings == options && list != null && ValidRoots(list.folders))
                        {
                            available = list.folders;
                            autoStatus = "";
                        }
                }
            }
            catch (Exception)
            {
                lock (gate)
                {
                    if (settings == options && !disposed)
                    {
                        CloseAutoSessions();
                        checkPolicyFirst = true;
                        autoStatus = Lang.T("Нет связи с AutoSwarm", "AutoSwarm unavailable");
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    refreshing = false;
                    if (settings == options) lastLookup = Environment.TickCount;
                    Monitor.PulseAll(gate);
                    if (again) { again = false; RefreshAuto(); }
                }
            }
        }

        private static Session AutoListener(IPAddress ip, string[] folders)
        {
            var session = new Session { Auto = true, Folders = folders, Until = DateTime.UtcNow.AddHours(8) };
            try
            {
                session.Certificate = IssueCertificate();
                session.Fingerprint = Fingerprint(session.Certificate);
                session.Listener = new TcpListener(ip, 0) { ExclusiveAddressUse = true };
                session.Listener.Start(8);
                session.Address = (IPEndPoint)session.Listener.LocalEndpoint;
                return session;
            }
            catch { session.Dispose(); throw; }
        }

        private void SyncAuto(AutoSettings settings)
        {
            IPAddress ip = trustedAddress();
            Session listener;
            bool hostWanted;
            lock (gate)
            {
                if (disposed || settings != options) return;
                if (ip == null)
                {
                    bool advertised = autoHost != null || autoPeers.Count != 0;
                    CloseAutoSessions();
                    autoStatus = Lang.T("Нужна частная сеть Windows", "Requires a Windows private network");
                    if (!advertised) return;
                }
                hostWanted = ip != null && settings.folders.Length != 0 && !Paused(settings) && !checkPolicyFirst;
                if (autoHost != null && (!hostWanted || autoHost.Until <= DateTime.UtcNow || !autoHost.Address.Address.Equals(ip)))
                {
                    autoHost.Dispose();
                    autoHost = null;
                }
                listener = autoHost;
            }
            if (hostWanted && listener == null)
            {
                listener = AutoListener(ip, settings.folders);
                lock (gate)
                {
                    if (disposed || settings != options) { listener.Dispose(); return; }
                    autoHost = listener;
                    new Thread(() => Accept(listener)) { IsBackground = true, Name = "Veldisk AutoSwarm" }.Start();
                }
            }
            var reply = post("auto", new {
                device = settings.device, disabled = ip == null,
                address = listener == null ? "" : listener.Address.ToString(),
                fingerprint = listener == null ? "" : listener.Fingerprint,
                folders = listener == null ? Array.Empty<string>() : settings.folders
            });
            if (ip == null) return;
            lock (gate)
            {
                if (disposed || settings != options) return;
                if (reply.blocked)
                {
                    CloseAutoSessions();
                    available = Array.Empty<string>();
                    checkPolicyFirst = true;
                    autoStatus = Lang.T("Раздача запрещена владельцем", "Disabled by owner");
                    return;
                }
            }
            if (!ValidRoots(reply.folders) || reply.peers == null || reply.peers.Length > MaxPeers) throw new InvalidDataException();
            var fresh = new List<Session>();
            foreach (var item in reply.peers)
            {
                if (item == null || !Hex(item.pair) || !Hex(item.fingerprint) || !ValidRoots(item.folders) ||
                    item.folders.Length == 0 || fresh.Exists(p => p.Name == item.address || p.Fingerprint == item.fingerprint)) continue;
                IPEndPoint address;
                try { address = parse(item.address); }
                catch (InvalidDataException) { continue; }
                if (!direct(ip, address.Address)) continue;
                fresh.Add(new Session { Auto = true, Address = address, Name = item.address, Fingerprint = item.fingerprint,
                    Pair = item.pair, Folders = item.folders, Until = DateTime.UtcNow.AddSeconds(100) });
            }
            lock (gate)
            {
                if (disposed || settings != options) return;
                available = reply.folders;
                for (int i = 0; i < fresh.Count; i++)
                {
                    var next = fresh[i];
                    var previous = autoPeers.Find(p => p.Pair == next.Pair && p.Name == next.Name && p.Fingerprint == next.Fingerprint);
                    if (previous == null) continue;
                    autoPeers.Remove(previous);
                    previous.Until = next.Until;
                    previous.Folders = next.Folders;
                    fresh[i] = previous;
                }
                foreach (var prior in autoPeers) prior.Dispose();
                autoPeers.Clear();
                autoPeers.AddRange(fresh);
                bool allowed = Array.Exists(settings.folders, name => Array.IndexOf(available, name) >= 0);
                if (listener != null && !allowed)
                {
                    listener.Dispose();
                    autoHost = null;
                }
                // During a long outage or after a policy change, do not issue
                // fresh certificates every heartbeat for a disabled source.
                if (checkPolicyFirst && allowed && !Paused(settings)) again = true;
                checkPolicyFirst = !allowed;
                string mode = available.Length == 0 ? Lang.T("Нет разрешённых папок", "No enabled folders") :
                    Paused(settings) ? Lang.T("Раздача на паузе", "Uploads paused") :
                    autoHost == null ? Lang.T("Только получение", "Receive only") : Lang.T("Раздача включена", "Sharing enabled");
                autoStatus = mode + Lang.T(" · Источники ", " · Sources ") + autoPeers.Count;
            }
        }

        // netlistmgr.h dual interfaces. Match the Windows profile to its adapter:
        // an RFC1918 address on a public Wi-Fi is not evidence of trust.

        [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetworkList
        {
            void _VtblGap1_2();
            [return: MarshalAs(UnmanagedType.Interface)] object GetNetworkConnections();
        }
        [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IConnection
        {
            INetwork GetNetwork();
            void _VtblGap1_4();
            Guid GetAdapterId();
        }
        [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetwork
        {
            void _VtblGap1_11();
            int GetCategory();
        }
        private static readonly object profileLock = new object();
        private static HashSet<Guid> PrivateAdapters()
        {
            var ids = new HashSet<Guid>();
            var denied = new HashSet<Guid>();
            var manager = (INetworkList)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")));
            try
            {
                var connections = manager.GetNetworkConnections();
                try
                {
                    foreach (IConnection c in (IEnumerable)connections)
                    {
                        try
                        {
                            var network = c.GetNetwork();
                            try
                            {
                                int category = network.GetCategory();
                                if (category == 1 || category == 2) ids.Add(c.GetAdapterId());
                                else denied.Add(c.GetAdapterId());
                            }
                            finally { Marshal.ReleaseComObject(network); }
                        }
                        finally { Marshal.ReleaseComObject(c); }
                    }
                }
                finally { Marshal.ReleaseComObject(connections); }
            }
            finally { Marshal.ReleaseComObject(manager); }
            ids.ExceptWith(denied);
            return ids;
        }

        private static IPAddress TrustedAddress()
        {
            HashSet<Guid> ids;
            lock (profileLock) ids = PrivateAdapters();
            IPAddress fallback = null;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                Guid id;
                if (adapter.OperationalStatus != OperationalStatus.Up || !Guid.TryParse(adapter.Id, out id) || !ids.Contains(id) ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback || adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var props = adapter.GetIPProperties();
                foreach (var item in props.UnicastAddresses)
                {
                    if (!Private(item.Address) || item.IPv4Mask == null) continue;
                    if (props.GatewayAddresses.Count > 0) return item.Address;
                    if (fallback == null) fallback = item.Address;
                }
            }
            return fallback;
        }
    }
}
