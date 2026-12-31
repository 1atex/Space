using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FileInfo = Fsp.Interop.FileInfo;

namespace SpaceDrive
{
    internal static partial class OfflineTests
    {
        private const string Visible = @"\Studio\Готовое\Album";
        private const string Photo = Visible + @"\Day\a.jpg";

        // Optional end-to-end check on a temporary drive. The DAV fixture
        // and original OfflineStore are both closed before mounting.
        private static void TestTemporaryDrive(string root)
        {
            string dir = Path.Combine(root, "temporary-drive");
            Directory.CreateDirectory(dir);
            Dav dav;
            using (var server = new Fixture())
            {
                dav = new Dav(server.Port);
                using (var copy = new OfflineStore(dir, dav))
                {
                    copy.Authorize(Grants, true);
                    copy.Pin(Pin);
                    Wait(copy);
                    Check(Content(copy) == "v1", "fixture incomplete");
                }
            }
            string drive = "ZYXWVUTSRQPONMLKJIHGFE".Select(c => c + ":").First(letter =>
                !Environment.GetLogicalDrives().Contains(letter + @"\",StringComparer.OrdinalIgnoreCase));
            using (var copy = new OfflineStore(dir, dav))
            using (var storage = new Storage(dav,dir,copy,true))
            {
                storage.ChangedFolders(copy.Folders,true);
                var fs = new SpaceFs(storage,1L<<30) { View=new WorkspaceView(copy.Folders,copy.Owner) };
                using (var host = new Fsp.FileSystemHost(fs))
                {
                    int status = host.Mount(drive,null,true,0);
                    Check(status>=0,"mount failed " + status.ToString("X8"));
                    try
                    {
                        Check(new DriveInfo(drive).DriveType == DriveType.Fixed, "drive type");
                        Check(File.ReadAllText(drive + Photo) == "v1", "Win32 offline file contents");
                        Check(File.GetAttributes(drive + Photo).HasFlag(FileAttributes.ReadOnly), "Win32 read only");
                        bool blocked=false;
                        try { using (File.Create(drive + Visible + @"\write.tmp")) { } }
                        catch (UnauthorizedAccessException) { blocked=true; }
                        catch (IOException) { blocked=true; }
                        Check(blocked, "Win32 offline write unexpectedly allowed");
                        Console.WriteLine("OK real WinFsp drive {0} cold offline file via Win32, write refused",drive);
                    }
                    finally { host.Unmount(); }
                }
            }
        }

        private static List<string> Children(SpaceFs fs, string path)
        {
            object node, handle, cursor = null;
            string name;
            FileInfo info;
            Check(fs.Open(path, 0, 0, out node, out handle, out info, out name) == 0, "directory " + path);
            var result = new List<string>();
            try
            {
                while (fs.ReadDirectoryEntry(node, handle, null, null, ref cursor, out name, out info))
                {
                    if (name == "." || name == "..") continue;
                    string actual;
                    Check(fs.GetDirInfoByName(node, handle, name, out actual, out info) == 0 && actual == name,
                        "directory lookup " + name);
                    result.Add(name);
                }
            }
            finally { fs.Close(node, handle); }
            return result;
        }

        private static void ReadPhoto(SpaceFs fs, int version, bool readOnly)
        {
            object node, handle;
            FileInfo info;
            string name;
            Check(fs.Open(Photo, 0, 1, out node, out handle, out info, out name) == 0, "open pinned photo");
            IntPtr target = Marshal.AllocHGlobal(16);
            try
            {
                Check(info.FileSize == 2 && (((FileAttributes)info.FileAttributes & FileAttributes.ReadOnly) != 0) == readOnly,
                    "photo size/attributes");
                uint transferred;
                Check(fs.Read(node, handle, target, 0, 16, out transferred) == 0 && transferred == 2 &&
                    Marshal.ReadByte(target) == 'v' && Marshal.ReadByte(target, 1) == ('0' + version), "read pinned photo");
                Check(fs.Read(node, handle, target, 1, 1, out transferred) == 0 && transferred == 1 &&
                    Marshal.ReadByte(target) == ('0' + version), "offset read");
            }
            finally { Marshal.FreeHGlobal(target); fs.Close(node, handle); }
        }

        private static void TestMount(string root, Dav dav, Fixture server)
        {
            string mount = Path.Combine(root, "mount");
            Directory.CreateDirectory(mount);
            string id = Path.Combine(mount, Guid.NewGuid().ToString("N"));
            string queued = Pin + "/pending.txt";
            File.WriteAllText(id + ".queue", "+" + queued);
            File.WriteAllText(id + ".data", "local bytes");
            server.Version = 7;
            using (var online = new OfflineStore(mount, dav))
            {
                online.Authorize(Grants, true);
                online.Pin(Pin);
                Wait(online);
            }
            int before = server.Requests;
            server.Code = 503;
            using (var cache = new OfflineStore(mount, dav))
            using (var storage = new Storage(dav, mount, cache, true))
            {
                storage.ReadLan = (entry, offset, bytes, count) => { throw new Exception("local copy bypassed"); };
                storage.ChangedFolders(cache.Folders, true);
                var fs = new SpaceFs(storage, 1L << 30) { View = new WorkspaceView(cache.Folders, cache.Owner) };
                Check(!fs.RecentAccess && !storage.EnterEco(), "offline transfer queue was ignored");
                ReadPhoto(fs, 7, true);
                Check(fs.RecentAccess, "direct offline file access did not wake the drive");
                Check(Children(fs, @"\").Single() == "Studio" && Children(fs, @"\Studio").Single() == "Готовое", "hidden mounts");
                Check(Children(fs, @"\Studio\Готовое").Single() == "Album" && Children(fs, Visible).Count == 2,
                    "offline projection leaked pending data");
                object node, handle;
                FileInfo info;
                string path;
                Check(fs.Open(Photo, 0, 2, out node, out handle, out info, out path) != 0, "opened for writing offline");
                Check(fs.Create(Visible + @"\new.txt", 0, 2, 0, null, 0, out node, out handle, out info, out path) != 0,
                    "created file offline");
                Thread.Sleep(150);
                Check(storage.UploadQueue().Contains(queued) && server.Requests == before, "network traffic during offline startup");
                storage.Paused = true;
                server.Code = 0;
                server.Version = 8;
                cache.Authorize(Grants, true);
                Wait(cache);
                storage.ChangedFolders(Grants);
                fs.View = new WorkspaceView(Grants, true);
                Check(!storage.Offline && Children(fs, @"\").Contains("Other") && Children(fs, Visible).Contains("pending.txt"),
                    "online mounts or pending file missing");
                ReadPhoto(fs, 8, false);
                Check(fs.Open(Photo, 0, 2, out node, out handle, out info, out path) == 0, "write access not restored");
                fs.Close(node, handle);
                server.Code = 503;
                storage.Refresh();
                Check(storage.List("/").Single().Path == "/Shared" && storage.Offline, "automatic fallback on 503");
                ReadPhoto(fs, 8, true);
                cache.Clear();
                Check(storage.UploadQueue().Contains(queued) && File.ReadAllText(id + ".data") == "local bytes" &&
                    File.Exists(id + ".queue"), "clearing offline cache affected pending upload");
            }
            Console.WriteLine("OK WinFsp: cold start without network, read-only views, preserved queue, reconnect and fallback");
        }
    }
}
