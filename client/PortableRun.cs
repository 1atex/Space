using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal sealed class PortableRecord
    {
        public string Name { get; set; }
        public string Leaf { get; set; }
        public long Date { get; set; }
        public long Size { get; set; }
        public string Stage { get; set; }
        public string Digest { get; set; }
        public string Prefix { get; set; }
        public string Tag { get; set; }
    }

    internal static partial class PortableTransfer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdentity
        {
            public uint Attributes, CreatedLo, CreatedHi, AccessedLo, AccessedHi, WrittenLo, WrittenHi;
            public uint Volume, SizeHi, SizeLo, Links, IndexHi, IndexLo;
        }

        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileIdentity info);

        private static string Part(string target,PortableRecord r)
        {
            return Path.Combine(Path.GetDirectoryName(target),".space-"+r.Stage+".part");
        }

        private static string Hex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
        }

        private static string JournalPath(string src, string dst, string remote, PortableConflict mode, string scope)
        {
            string key = String.Join("\n",src,dst,remote,mode.ToString(),scope);
            using (var h=SHA256.Create())
                return Path.Combine(Program.Root, "Portable", Hex(h.ComputeHash(Encoding.UTF8.GetBytes(key)))+".log");
        }

        private static Dictionary<string,PortableRecord> ReadJournal(PortablePlan plan)
        {
            var records = new Dictionary<string,PortableRecord>(Names);
            if (plan.Zip || !File.Exists(plan.Journal)) return records;
            CheckPath(plan.Journal);
            if (new FileInfo(plan.Journal).Length > 128L*1024*1024)
                throw new IOException(Lang.T("Журнал переноса переполнен.", "Transfer journal is full."));
            var json = new JavaScriptSerializer();
            foreach (string line in File.ReadLines(plan.Journal))
            {
                if (line.Length == 0) continue;
                try
                {
                    PortableRecord r = json.Deserialize<PortableRecord>(line);
                    if (r != null && r.Name != null && !String.IsNullOrEmpty(r.Leaf) &&
                        r.Stage != null && r.Stage.Length==48 && r.Stage.Trim("0123456789abcdef".ToCharArray()).Length==0)
                        records[r.Name]=r;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            return records;
        }

        internal static PortableResult Run(PortablePlan plan, Action<PortableProgress> progress, CancellationToken token,
            Dav dav=null, string remotePath=null)
        {
            if (plan==null || !plan.CanRun || (plan.Import && (dav==null || plan.Remote!=remotePath)))
                throw new InvalidOperationException(Lang.T("Повторите проверку папок.", "Check the folders again."));
            token.ThrowIfCancellationRequested();
            var job = new Job(plan, progress, token, dav);
            return plan.Zip ? job.Zip() : job.Tree();
        }

        private sealed class Job
        {
            private readonly PortablePlan plan;
            private readonly Action<PortableProgress> report;
            private readonly CancellationToken token;
            private readonly Dav dav;
            private readonly JavaScriptSerializer json = new JavaScriptSerializer();
            private readonly Stopwatch timer = Stopwatch.StartNew();
            private readonly PortableResult result = new PortableResult();
            private readonly byte[] buffer;
            private StreamWriter journal;
            private long finished;
            private int processed;

            internal Job(PortablePlan p, Action<PortableProgress> progress, CancellationToken ct, Dav client)
            {
                plan=p;
                report=progress;
                token=ct;
                dav=client;
                result.Skipped=p.Skipped;
                buffer=new byte[p.Import ? 1024*1024 : 128*1024];
            }

            private void Update(PortableItem item, long current, bool force=false)
            {
                if (report==null || (!force && timer.ElapsedMilliseconds<180)) return;
                timer.Restart();
                report(new PortableProgress { Total=plan.Files, Completed=processed,
                    Bytes=finished+current, TotalBytes=plan.Bytes, Current=item.Name });
            }

            private static void CheckSource(PortableItem item, string path)
            {
                CheckPath(path);
                var f=new FileInfo(path);
                if (f.Length!=item.Size || f.LastWriteTimeUtc.Ticks!=item.Date)
                    throw new IOException(Lang.T("Файл изменился. Проверьте источник повторно.", "File changed. Check the source again."));
            }

            private static string WrongCopy()
            {
                return Lang.T("Копия не прошла проверку SHA-256.", "The SHA-256 verification failed.");
            }

            private string Copy(Stream source, Stream output, PortableItem item, long prefix=0,
                PortableRecord checkpoint=null)
            {
                using (var h=SHA256.Create())
                {
                    long pos=0;
                    // Reuse a verified local prefix after cancellation or a connection loss.
                    // After a crash without a checksum, re-read that prefix from the source.
                    if (prefix>0 && checkpoint!=null && checkpoint.Prefix!=null)
                    {
                        output.Position=0;
                        using (var check=SHA256.Create())
                        {
                            while (pos<prefix)
                            {
                                token.ThrowIfCancellationRequested();
                                int n=output.Read(buffer,0,(int)Math.Min(buffer.Length,prefix-pos));
                                if (n==0) throw new EndOfStreamException();
                                check.TransformBlock(buffer,0,n,null,0);
                                h.TransformBlock(buffer,0,n,null,0);
                                pos+=n;
                            }
                            check.TransformFinalBlock(buffer,0,0);
                            if (Hex(check.Hash)!=checkpoint.Prefix)
                            {
                                h.Initialize();
                                pos=0;
                            }
                            else source.Position=prefix;
                        }
                    }
                    bool verified=pos==prefix;
                    try
                    {
                        while (pos<item.Size)
                        {
                            token.ThrowIfCancellationRequested();
                            int n=source.Read(buffer,0,(int)Math.Min(buffer.Length,item.Size-pos));
                            if (n==0) throw new EndOfStreamException();
                            verified=false;
                            h.TransformBlock(buffer,0,n,null,0);
                            if (output!=null && pos+n>prefix)
                            {
                                int skip=(int)Math.Max(prefix-pos,0);
                                output.Write(buffer,skip,n-skip);
                            }
                            pos+=n;
                            verified=pos>=prefix;
                            if (output!=null) Update(item,pos,processed==0 && pos==n);
                        }
                        if (source.ReadByte()!=-1) throw new IOException(WrongCopy());
                    }
                    catch
                    {
                        if (checkpoint!=null && verified && pos>0 && pos==output.Length)
                        {
                            h.TransformFinalBlock(buffer,0,0);
                            checkpoint.Prefix=Hex(h.Hash);
                            Record(checkpoint);
                        }
                        throw;
                    }
                    h.TransformFinalBlock(buffer,0,0);
                    return Hex(h.Hash);
                }
            }

            private string Hash(string path, PortableItem item)
            {
                CheckPath(path);
                using (var stream=File.OpenRead(path)) return Copy(stream,null,item);
            }

            private static void Publish(string stage, string target, long size, long date)
            {
                CheckPath(Path.GetDirectoryName(target));
                if (size<0) { File.Move(stage,target); return; }
                CheckPath(target);
                var old=new FileInfo(target);
                if (old.Length!=size || old.LastWriteTimeUtc.Ticks!=date)
                    throw new IOException(Lang.T("Файл назначения изменился.", "Destination file changed."));
                File.Replace(stage,target,null);
            }

            private void Record(PortableRecord r)
            {
                journal.WriteLine(json.Serialize(r));
                journal.Flush();
            }

            private string Export(PortableItem item, PortableRecord r, string src, string dst)
            {
                string stage=Part(dst,r);
                long prefix=0;
                bool resume=item.Previous!=null && File.Exists(stage);
                if (resume)
                {
                    CheckPath(stage);
                    prefix=new FileInfo(stage).Length;
                    if (prefix>item.Size) throw new IOException(WrongCopy());
                }
                Record(r);
                string sha;
                using (var input=File.OpenRead(src))
                using (var output=new FileStream(stage, resume?FileMode.Open:FileMode.CreateNew,
                    FileAccess.ReadWrite,FileShare.None,4096,FileOptions.SequentialScan))
                {
                    FileIdentity identity;
                    if (resume && (!GetFileInformationByHandle(output.SafeFileHandle,out identity) || identity.Links!=1))
                        throw new IOException(Lang.T("Временная копия имеет другие ссылки.", "The partial copy has other links."));
                    if (output.Length!=prefix) throw new IOException(WrongCopy());
                    output.Position=prefix;
                    sha=Copy(input,output,item,prefix,r);
                    output.Flush(true);
                }
                CheckSource(item,src);
                if (Hash(stage,item)!=sha)
                {
                    File.Delete(stage);
                    throw new IOException(WrongCopy());
                }
                File.SetLastWriteTimeUtc(stage,new DateTime(item.Date,DateTimeKind.Utc));
                token.ThrowIfCancellationRequested();
                Publish(stage,dst,item.OldSize,item.OldDate);
                return sha;
            }

            private string Import(PortableItem item, PortableRecord r, string src)
            {
                string path=RemotePath(plan,item.Target);
                string conflict;
                bool done;
                using (var input=File.OpenRead(src))
                {
                    // A stored session may already contain an acknowledged prefix.
                    // Bind the entire source version before asking the server to resume.
                    string digest=Copy(input,null,item);
                    if (r.Prefix!=null && (r.Prefix!=digest || r.Tag!=item.Tag))
                    {
                        r.Stage=NewRecord(item).Stage;
                    }
                    r.Prefix=digest;
                    r.Tag=item.Tag;
                    Record(r);
                    token.ThrowIfCancellationRequested();
                    long offset=dav.BeginStage(r.Stage,path,item.Tag!=null,out done,item.Tag,out conflict);
                    if (offset<0 || offset>item.Size || (done && offset!=item.Size))
                        throw new IOException(Lang.T("Не удалось продолжить загрузку.", "Could not resume upload."));
                    input.Position=offset;
                    while (offset<item.Size)
                    {
                        token.ThrowIfCancellationRequested();
                        int n=input.Read(buffer,0,(int)Math.Min(buffer.Length,item.Size-offset));
                        if (n==0) throw new EndOfStreamException();
                        offset=dav.PushStage(r.Stage,offset,buffer,n,item.Size);
                        Update(item,offset,processed==0 && offset==n);
                    }
                    CheckSource(item,src);
                    while (!done)
                    {
                        token.ThrowIfCancellationRequested();
                        done=dav.FinishStage(r.Stage,item.Size,path,out conflict);
                        if (!done) token.WaitHandle.WaitOne(900);
                    }
                    if (!String.IsNullOrEmpty(conflict)) r.Leaf=Path.GetFileName(conflict);
                    return digest;
                }
            }

            private static PortableRecord NewRecord(PortableItem item)
            {
                byte[] key=new byte[24];
                using (var rng=RandomNumberGenerator.Create()) rng.GetBytes(key);
                return new PortableRecord { Name=item.Name, Date=item.Date, Size=item.Size,
                    Leaf=Path.GetFileName(item.Target), Stage=Hex(key) };
            }

            private void DirectoryItem(PortableItem item, string src, string dst)
            {
                CheckPath(src);
                if (plan.Import)
                {
                    if (item.OldSize<0) dav.Mkdir(RemotePath(plan,item.Target));
                    return;
                }
                CheckPath(Path.GetDirectoryName(dst));
                Directory.CreateDirectory(dst);
                CheckPath(dst);
            }

            private void Manifest(TextWriter writer, PortableItem item, string hash)
            {
                writer.WriteLine(json.Serialize(new { path=item.Target.Replace('\\','/'), directory=item.Directory,
                    size=item.Size, modifiedUtc=new DateTime(item.Date,DateTimeKind.Utc).ToString("o"), sha256=hash }));
            }

            private string TreeFile(PortableItem item, string src, string dst)
            {
                CheckSource(item,src);
                if (!plan.Import) CheckPath(Path.GetDirectoryName(dst));
                PortableRecord r=item.Previous ?? NewRecord(item);
                if (r.Digest!=null)
                {
                    if (Hash(src,item)!=r.Digest || Hash(dst,item)!=r.Digest)
                    {
                        Record(NewRecord(item));
                        throw new IOException(Lang.T("Ранее перенесённый файл изменился. Проверьте ещё раз.",
                            "A previously transferred file changed. Run preview again."));
                    }
                    return r.Digest;
                }
                string digest=plan.Import?Import(item,r,src):Export(item,r,src,dst);
                r.Digest=digest;
                Record(r);
                return digest;
            }

            internal PortableResult Tree()
            {
                var errors=new List<string>();
                string home=Path.GetDirectoryName(plan.Journal);
                Directory.CreateDirectory(home);
                CheckPath(home);
                if (File.Exists(plan.Journal)) CheckPath(plan.Journal);
                CheckPath(plan.Destination);
                string manifest=plan.Import?null:Path.Combine(plan.Destination,"Space-"+Guid.NewGuid().ToString("N")+".jsonl");
                using (journal=new StreamWriter(new FileStream(plan.Journal,FileMode.Append,FileAccess.Write,FileShare.None)))
                using (var writer=manifest==null?null:new StreamWriter(new FileStream(manifest,FileMode.CreateNew,FileAccess.Write,FileShare.Read)))
                {
                    journal.WriteLine();
                    foreach (PortableItem item in plan.Items)
                    {
                        token.ThrowIfCancellationRequested();
                        string src=Path.Combine(plan.Source,item.Name), dst=Path.Combine(plan.Destination,item.Target);
                        string hash=null;
                        try
                        {
                            if (item.Directory) DirectoryItem(item,src,dst);
                            else
                            {
                                Update(item,0);
                                hash=TreeFile(item,src,dst);
                                result.Completed++;
                            }
                            if (writer!=null) Manifest(writer,item,hash);
                        }
                        catch (Exception ex)
                        {
                            if (!Recoverable(ex)) throw;
                            result.Failed++;
                            if (errors.Count<10) errors.Add(item.Name+" · "+ex.Message);
                        }
                        if (!item.Directory)
                        {
                            processed++;
                            finished+=item.Size;
                            if (processed==plan.Files) Update(item,0,true);
                        }
                    }
                }
                if (!plan.Import)
                {
                    result.Manifest=manifest;
                    for (int i=plan.Items.Count-1;i>=0;i--)
                    {
                        PortableItem item=plan.Items[i];
                        if (!item.Directory || item.OldSize>=0) continue;
                        string dir=Path.Combine(plan.Destination,item.Target);
                        try { CheckPath(dir); Directory.SetLastWriteTimeUtc(dir,new DateTime(item.Date,DateTimeKind.Utc)); }
                        catch (Exception e) { if(!Recoverable(e)) throw; }
                    }
                }
                result.Errors=errors.ToArray();
                if (result.Failed==0) File.Delete(plan.Journal);
                return result;
            }

            private string EntryName(PortableItem f)
            {
                return f.Name.Replace('\\','/') + (f.Directory?"/":"");
            }

            internal PortableResult Zip()
            {
                var checksums=new List<string>();
                var names=new HashSet<string>(Names);
                string dest=plan.Destination;
                CheckPath(Path.GetDirectoryName(dest));
                string stage=Path.Combine(Path.GetDirectoryName(dest),".space-"+Guid.NewGuid().ToString("N")+".part");
                bool created=false;
                try
                {
                    using (var stream=new FileStream(stage,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                    {
                        created=true;
                        using (var zip=new ZipArchive(stream,ZipArchiveMode.Create,true,Encoding.UTF8))
                        {
                            foreach (PortableItem f in plan.Items)
                            {
                                token.ThrowIfCancellationRequested();
                                string name=EntryName(f),src=Path.Combine(plan.Source,f.Name);
                                names.Add(f.Name);
                                var entry=zip.CreateEntry(name,CompressionLevel.NoCompression);
                                var date=new DateTime(f.Date,DateTimeKind.Utc);
                                if (date.Year>=1980 && date.Year<=2107) entry.LastWriteTime=new DateTimeOffset(date);
                                if (f.Directory)
                                {
                                    CheckPath(src);
                                    checksums.Add(null);
                                    continue;
                                }
                                CheckSource(f,src);
                                using (var input=File.OpenRead(src))
                                using (var output=entry.Open())
                                    checksums.Add(Copy(input,output,f));
                                CheckSource(f,src);
                                processed++;
                                finished+=f.Size;
                                Update(f,0,processed==plan.Files);
                            }
                            string index="Space-SHA256.jsonl";
                            if (names.Contains(index)) index=Unique(index,names.Contains);
                            using (var writer=new StreamWriter(zip.CreateEntry(index).Open()))
                                for (int i=0;i<plan.Items.Count;i++) Manifest(writer,plan.Items[i],checksums[i]);
                        }
                        stream.Position=0;
                        using (var zip=new ZipArchive(stream,ZipArchiveMode.Read,true,Encoding.UTF8))
                        {
                            if (zip.Entries.Count!=plan.Items.Count+1) throw new IOException(WrongCopy());
                            for (int i=0;i<plan.Items.Count;i++)
                            {
                                token.ThrowIfCancellationRequested();
                                var item=plan.Items[i];
                                var entry=zip.Entries[i];
                                if (entry.FullName!=EntryName(item) || entry.Length!=item.Size) throw new IOException(WrongCopy());
                                if (!item.Directory) using (var input=entry.Open())
                                    if (Copy(input,null,item)!=checksums[i]) throw new IOException(WrongCopy());
                            }
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    Publish(stage,dest,plan.ZipSize,plan.ZipDate);
                    result.Completed=processed;
                    result.Manifest=dest;
                    return result;
                }
                finally { if(created && File.Exists(stage)) File.Delete(stage); }
            }
        }
    }
}
