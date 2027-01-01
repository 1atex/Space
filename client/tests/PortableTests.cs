using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace SpaceDrive
{
    internal static class Program
    {
        internal static readonly string Root=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture","app");
    }

    internal sealed class Entry
    {
        internal string Path, ETag;
        internal bool IsDir;
        internal long Size;
    }

    internal sealed class Dav
    {
        internal readonly Dictionary<string,byte[]> Files = new Dictionary<string,byte[]>();
        private readonly Dictionary<string,MemoryStream> sessions = new Dictionary<string,MemoryStream>();
        internal long Sent;
        internal bool Replaced;
        internal List<Entry> List(string parent)
        {
            var result=new List<Entry>();
            foreach (var item in Files)
                if (item.Key.Substring(0,item.Key.LastIndexOf('/'))==parent)
                    result.Add(new Entry{Path=item.Key,IsDir=item.Value==null,Size=item.Value==null?0:item.Value.Length,ETag="v1"});
            return result;
        }
        internal void Mkdir(string path) { Files.Add(path,null); }
        internal long BeginStage(string id,string path,bool replace,out bool done,string tag,out string conflict)
        {
            if (replace!=(tag=="v1") || replace!=Files.ContainsKey(path)) throw new Exception("Unsafe write");
            Replaced=replace;
            if (!sessions.ContainsKey(id)) sessions.Add(id,new MemoryStream());
            done=false;
            conflict=null;
            return sessions[id].Length;
        }
        internal long PushStage(string id,long offset,byte[] bytes,int n,long size)
        {
            if (offset!=sessions[id].Length || offset+n>size) throw new Exception("Wrong offset");
            sessions[id].Write(bytes,0,n);
            Sent+=n;
            return offset+n;
        }
        internal bool FinishStage(string id,long length,string path,out string conflict)
        {
            if (length!=sessions[id].Length) throw new Exception("Wrong final size");
            Files[path]=sessions[id].ToArray();
            conflict=null;
            return true;
        }
    }

    internal static class PortableTests
    {
        private static readonly CancellationToken None=CancellationToken.None;
        private static void Expect(bool condition,string label)
        {
            if (!condition) throw new Exception(label);
        }

        private static void Test(string root)
        {
            string src=Directory.CreateDirectory(Path.Combine(root,"src")).FullName;
            string dest=Directory.CreateDirectory(Path.Combine(root,"dest")).FullName;
            string file=Path.Combine(src,"данные.bin");
            byte[] data=new byte[3*1024*1024+417];
            new Random(11).NextBytes(data);
            File.WriteAllBytes(file,data);
            string output=Path.Combine(dest,Path.GetFileName(file));
            File.WriteAllText(output,"keep");
            bool blocked=false;
            try { PortableTransfer.Preview(src,src,false,false,PortableConflict.Skip,None); }
            catch(IOException) { blocked=true; }
            Expect(blocked,"Recursive transfer");
            var p=PortableTransfer.Preview(src,dest,false,false,PortableConflict.Skip,None);
            Expect(!p.CanRun && p.Skipped==1 && p.Conflicts==1,"Skip");
            p=PortableTransfer.Preview(src,dest,false,false,PortableConflict.Rename,None);
            Expect(p.Files==1 && p.CanRun && p.Conflicts==1,"Rename preview");
            var cancel=new CancellationTokenSource();
            bool cancelled=false;
            try { PortableTransfer.Run(p,x=>cancel.Cancel(),cancel.Token); }
            catch(OperationCanceledException) { cancelled=true; }
            Expect(cancelled && Directory.GetFiles(dest,"*.part").Length==1,"Keep partial");
            p=PortableTransfer.Preview(src,dest,false,false,PortableConflict.Rename,None);
            Expect(p.Items[0].Previous.Prefix!=null,"Missing prefix digest");
            var other=PortableTransfer.Preview(src,dest,false,false,PortableConflict.Rename,None,null,null,"other-account");
            Expect(other.Items[0].Previous==null,"Journal leaked across account scopes");
            var result=PortableTransfer.Run(p,null,None);
            Expect(result.Completed==1 && result.Failed==0 && File.ReadAllText(output)=="keep","Keep both");
            Expect(File.ReadAllText(result.Manifest).Contains("sha256") &&
                File.Exists(Path.Combine(dest,"данные (2).bin")) && !File.Exists(p.Journal),"Rename recovery");
            p=PortableTransfer.Preview(src,dest,false,false,PortableConflict.Replace,None);
            File.WriteAllText(output,"unexpected change");
            Expect(PortableTransfer.Run(p,null,None).Failed==1 && File.ReadAllText(output)=="unexpected change","Replace race");
            p=PortableTransfer.Preview(src,dest,false,false,PortableConflict.Replace,None);
            result=PortableTransfer.Run(p,null,None);
            Expect(result.Failed==0 && File.ReadAllBytes(output).Length==data.Length,"Replace");
            Directory.CreateDirectory(Path.Combine(src,"Пусто","Empty"));
            string zip=Path.Combine(dest,"archive.zip");
            var z=PortableTransfer.Preview(src,zip,false,true,PortableConflict.Skip,None);
            Expect(z.Files==1 && z.Folders==2 && z.Bytes==data.Length,"Preview");
            Expect(PortableTransfer.Run(z,null,None).Completed==1,"Archive");
            using(var archive=new ZipArchive(File.OpenRead(zip),ZipArchiveMode.Read))
            {
                Expect(archive.GetEntry("Пусто/Empty/")!=null,"Missing directory");
                Expect(archive.GetEntry("данные.bin").Length==data.Length && archive.GetEntry("Space-SHA256.jsonl")!=null,"Missing file");
            }
            File.WriteAllText(Path.Combine(src,"Пусто","folder.txt"),"Test");
            var dav=new Dav();
            var ip=PortableTransfer.Preview(src,dest,true,false,PortableConflict.Skip,None,dav,"/Drive");
            cancelled=false;
            cancel=new CancellationTokenSource();
            try { PortableTransfer.Run(ip,x=>{ if (x.TotalBytes>x.Bytes && x.Bytes>0) cancel.Cancel(); },cancel.Token,dav,"/Drive"); }
            catch(OperationCanceledException) { cancelled=true; }
            Expect(cancelled && dav.Sent>0 && dav.Sent<data.Length,"Pause upload");
            ip=PortableTransfer.Preview(src,dest,true,false,PortableConflict.Skip,None,dav,"/Drive");
            result=PortableTransfer.Run(ip,null,None,dav,"/Drive");
            Expect(result.Completed==2 && result.Failed==0 && dav.Sent==data.Length+4 && dav.Files.ContainsKey("/Drive/Пусто/Empty") &&
                dav.Files.ContainsKey("/Drive/Пусто/folder.txt"),"Resume");
            ip=PortableTransfer.Preview(src,dest,true,false,PortableConflict.Replace,None,dav,"/Drive");
            Expect(PortableTransfer.Run(ip,null,None,dav,"/Drive").Failed==0 && dav.Replaced,"Guarded replace");
            p=PortableTransfer.Preview(src,dest,false,false,PortableConflict.Skip,None);
            Expect(p.Folders==2 && p.Skipped==1 && PortableTransfer.Run(p,null,None).Failed==0 &&
                Directory.Exists(Path.Combine(dest,"Пусто","Empty")),"Directory merge");
            z=PortableTransfer.Preview(src,zip,false,true,PortableConflict.Replace,None);
            File.AppendAllText(file,"change");
            bool changed=false;
            try { PortableTransfer.Run(z,null,None); }
            catch(IOException) { changed=true; }
            Expect(changed && File.Exists(zip),"Source changed");
            Console.WriteLine("OK tree, manifest, empty folders, ZIP, guarded overwrite, conflict and resume");
        }

        public static void Main()
        {
            string dir=Directory.CreateDirectory(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture")).FullName;
            Test(dir);
            Directory.Delete(dir,true);
        }
    }
}
