using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using FileInfo=Fsp.Interop.FileInfo;
namespace SpaceDrive {
    internal sealed partial class Storage {
        internal bool EcoForTest { get { return eco; } }
    }

    static class WorkspaceTests {
        static void Assert(bool ok,string reason){if(!ok)throw new Exception(reason);}
        static FolderQuota Folder(string kind,string label,bool write=true){
            return new FolderQuota{name="Площадка · "+label,role=write?"write":"read",kind=kind,
                workspaceName="Площадка",workspaceId="a",personalUser=kind=="personal"?label:null};
        }
        static List<string> List(SpaceFs fs,string folder,string marker=null){
            object node,handle,context=null; FileInfo info; string name;
            Assert(fs.Open(folder,0,0,out node,out handle,out info,out name)==0,"open "+folder);
            var results=new List<string>();
            try{
                while(fs.ReadDirectoryEntry(node,handle,null,marker,ref context,out name,out info)){
                    if(name=="."||name=="..")continue;
                    string normalized;
                    Assert(fs.GetDirInfoByName(node,handle,name,out normalized,out info)==0 && normalized==name,"normalize "+name);
                    results.Add(name);
                }
            }finally{fs.Close(node,handle);}
            return results;
        }
        static void PassiveProbes(SpaceFs fs, Storage storage)
        {
            Assert(System.Threading.SpinWait.SpinUntil(storage.EnterEco, 2000), "idle mount refused Eco");
            object node, handle;
            string name;
            FileInfo info;
            Fsp.Interop.VolumeInfo volume;
            byte[] descriptor = null;
            uint attributes;
            for (int i = 0; i < 10; ++i)
            {
                Assert(fs.GetVolumeInfo(out volume) == 0, "volume information");
                Assert(fs.GetSecurityByName(@"\", out attributes, ref descriptor) == 0, "root security");
                Assert(fs.Open(@"\", 0, 0x81, out node, out handle, out info, out name) == 0, "root probe");
                try
                {
                    Assert(fs.GetFileInfo(node, handle, out info) == 0, "root attributes");
                    Assert(fs.GetDirInfoByName(node, handle, "Общая", out name, out info) == 0, "child probe");
                }
                finally { fs.Close(node, handle); }
            }
            Assert(!fs.RecentAccess && storage.EcoForTest, "passive probes woke Eco");
        }
        static void LargeDirectory(string root)
        {
            AppDomain.MonitoringIsEnabled = true;
            using (var storage = new Storage(new Dav { FileCount = 25000 }, Path.Combine(root, "large-folder")))
            {
                var fs = new SpaceFs(storage, 1L << 30);
                object node, handle;
                FileInfo info;
                string name;
                Assert(fs.Open(@"\Test", 0, 0, out node, out handle, out info, out name) == 0, "open large folder");
                try
                {
                    foreach (string marker in new string[] { null, "file18750" })
                    {
                        var times = new double[5];
                        var bytes = new long[5];
                        for (int pass = -1; pass < times.Length; pass++)
                        {
                            object context = null;
                            long before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
                            var watch = Stopwatch.StartNew();
                            for (int i = 0; i < 64; ++i)
                                Assert(fs.ReadDirectoryEntry(node, handle, null, marker, ref context, out name, out info),
                                    "short directory page");
                            watch.Stop();
                            if (pass < 0) continue;
                            times[pass] = watch.Elapsed.TotalMilliseconds;
                            bytes[pass] = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - before;
                            Assert(name == (marker == null ? "file00061" : "file18814"), "directory marker skipped entries");
                        }
                        Array.Sort(times);
                        Array.Sort(bytes);
                        Console.WriteLine("OK 64 entries from 25k files ({0}), median {1:F1} ms, {2:F0} KiB allocated",
                            marker ?? "start", times[2], bytes[2] / 1024.0);
                    }
                }
                finally { fs.Close(node, handle); }
            }
        }

        public static void Run(string root){
            LargeDirectory(root);
            var ordinary=new FolderQuota{name="Общая",role="write"};
            var all=new List<FolderQuota>{ordinary,Folder("ready","Готовое"),Folder("inbox","Входящие")};
            for(int i=1;i<=40;i++)all.Add(Folder("personal","client"+i));
            var dav=new Dav{Managed=all.ToArray()};
            using(var storage=new Storage(dav,Path.Combine(root,"workspaces"))){
                storage.ChangedFolders(dav.Managed);
                var fs=new SpaceFs(storage,1L<<30){View=new WorkspaceView(dav.Managed,true)};
                PassiveProbes(fs,storage);
                var roots=List(fs,@"\");
                Assert(fs.RecentAccess && !storage.EcoForTest, "directory enumeration did not wake Eco");
                Assert(roots.Count==2&&roots.Contains("Общая")&&roots.Contains("Площадка"),"owner groups");
                var group=List(fs,@"\Площадка");
                Assert(group.Count==3&&group.Contains("Участники")&&group.Contains("Входящие"),"group sections");
                var team=List(fs,@"\Площадка\Участники");
                Assert(team.Count==40&&team.Contains("@client40"),"individual folders");
                Assert(List(fs,@"\Площадка\Участники",team[33].ToUpperInvariant()).SequenceEqual(team.Skip(34)),
                    "case-insensitive directory continuation");
                string physical="/Площадка · client1/video.mp4";
                Assert(fs.View.Show(physical)=="/Площадка/Участники/@client1/video.mp4","owner path");
                dav.Managed=new[]{ordinary,Folder("ready","Готовое",false),Folder("personal","client1")};
                storage.ChangedFolders(dav.Managed);
                fs.View=new WorkspaceView(dav.Managed,false);
                var personal=List(fs,@"\Площадка");
                Assert(personal.Count==2&&personal.Contains("Мои исходники")&&personal.Contains("Готовое"),"member view");
                Assert(fs.View.Resolve("/Площадка/мои исходники/video.mp4")==physical,"member path");
                foreach(var hidden in new[]{"/Площадка · client1/video.mp4","/Площадка · client2/secret","/Площадка/Участники/@client2","/Площадка/Входящие"}){
                    try{fs.View.Resolve(hidden);throw new Exception("unexpected path "+hidden);}catch(FileNotFoundException){}
                }
                object n,h;FileInfo info;string actual;
                Assert(fs.Create(@"\Площадка\Готовое\video.mp4",0,2,0,null,0,out n,out h,out info,out actual)!=0,"read-only collection");
                storage.Paused=true;
                Assert(fs.Create(@"\Площадка\Мои исходники\video.mp4",0,2,0,null,0,out n,out h,out info,out actual)==0,"writable source");
                Assert(actual==@"\Площадка\Мои исходники\video.mp4","visible name");
                Assert(fs.EditingPaths().SequenceEqual(new[]{physical}),"edit presence");
                fs.Close(n,h);
                Assert(fs.EditingPaths().Length==0,"released presence");
                Assert(storage.UploadQueue().Contains(physical),"stable remote name in queue");
                Assert(!storage.EnterEco() && storage.UploadQueue().Contains(physical),"Eco interfered with queued upload");
            }
            Console.WriteLine("OK WinFsp callbacks: 40 members, private roots, owner inbox, read-only collection and queue");
        }
    }
}
