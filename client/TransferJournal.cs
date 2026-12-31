using System;
using System.IO;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;

namespace SpaceDrive
{
    internal sealed class TransferItem
    {
        internal string Path,Error;
        internal long Done,Size,Rate;
        internal bool Active,Held,Final,Cancel,Writing,Failed,Incoming,History;
        internal int Priority;
        internal DateTime Time;

        internal string State
        {
            get {
                if(History)return Incoming?Lang.T("Чтение", "Reading"):Lang.T("Отправлено", "Uploaded");
                if(Failed)return Lang.T("Проверить файл", "Check file");
                if(Error!=null)return Lang.T("Ошибка", "Error");
                if(Cancel)return Lang.T("Отмена", "Cancel");
                if(Held)return Lang.T("Пауза", "Paused");
                if(Final)return Lang.T("Публикация", "Publishing");
                if(Active)return Lang.T("Отправка", "Uploading");
                return Writing?Lang.T("Запись на ПК", "Writing to PC"):Lang.T("В очереди", "Queued");
            }
        }
        internal TransferItem Copy(){return (TransferItem)MemberwiseClone();}
    }

    internal sealed partial class Storage
    {
        private sealed partial class Pending
        {
            internal volatile bool Held;
            internal bool Reconsider;
            internal int Priority;
            internal long Rate,Moved;
        }

        int completed,faults,reads;
        internal int Completions {get{return Volatile.Read(ref completed);}}
        internal int TransferFaults {get{return Volatile.Read(ref faults);}}
        internal int TransferReads {get{return Volatile.Read(ref reads);}}

        private bool HigherWaiting(Pending p){
            foreach(var other in pending.Values){
                if(other!=p && !other.Loading && !other.Rebuilding && !other.Held && !other.Uploading && other.AccessError==null &&
                   other.Next<=DateTime.UtcNow && (other.Cancelling ||
                    other.Priority>p.Priority && (other.Ready||Streamable(other))))return true;
            }
            return false;
        }
        internal string TransferState(string path){
            if(path==null||!Monitor.TryEnter(gate))return "";
            try {
                Pending item;
                if(!pending.TryGetValue(path,out item))return "";
                if(item.Problem!=null||item.TransferError!=null||item.AccessError!=null)return "error";
                if(paused||item.Held)return "paused";
                return item.Uploading||item.Finalizing?"uploading":"queued";
            }finally{Monitor.Exit(gate);}
        }

        // A null snapshot means the previous one should remain on screen for this tick.
        internal TransferItem[] TransfersNow(){
            if(!Monitor.TryEnter(gate,15))return null;
            try{
                var result=new List<TransferItem>(pending.Count);
                foreach(var p in pending.Values){
                    long n=p.Uploading?Interlocked.Read(ref p.Moved):p.Confirmed;
                    result.Add(new TransferItem{Path=p.Path,Done=Math.Max(0,Math.Min(p.Size,n)),
                        Size=p.Size,Rate=p.Uploading?Interlocked.Read(ref p.Rate):0,
                        Active=p.Uploading,Held=p.Held,Final=p.Finalizing,Cancel=p.Cancelling,
                        Failed=p.Problem!=null||p.AccessError!=null,Writing=!p.Ready,
                        Error=p.Problem??(p.Cancelling?null:p.AccessError)??p.TransferError,
                        Priority=p.Priority,Time=p.Modified});
                }
                return result.ToArray();
            }finally{Monitor.Exit(gate);}
        }

        internal void PlanUpload(string path,bool? hold,int? priority,bool retry){
            if(priority.HasValue&&(priority.Value< -1||priority.Value>1))throw new ArgumentOutOfRangeException();
            if(!Monitor.TryEnter(gate,125))throw new IOException(Lang.T("Повторите через несколько секунд.", "Try again in a few seconds."));
            try{
                Check();
                Pending p;
                if(!pending.TryGetValue(path,out p))throw new IOException(Lang.T("Файл уже отправлен.", "File already uploaded."));
                if(p.AccessError!=null)throw new IOException(p.AccessError);
                if(p.Loading||p.Rebuilding||p.Problem!=null)throw new IOException(p.Problem??Lang.T("Идёт подготовка файла.", "Preparing file."));
                if((p.Finalizing||p.Cancelling)&&!retry)throw new IOException(Lang.T("Дождитесь ответа сервера.", "Wait for the server to respond."));
                bool old=p.Held;
                int before=p.Priority;
                if(hold.HasValue)p.Held=hold.Value;
                if(priority.HasValue)p.Priority=priority.Value;
                if(retry)p.Held=false;
                try { Mark(p,p.Path,p.Fresh); }
                catch {p.Held=old;p.Priority=before;throw;}
                if(retry){p.Attempts=0;p.TransferError=null;p.Next=DateTime.MinValue;}
                foreach(var other in pending.Values)if(other.Uploading)other.Reconsider=true;
                UpdateStatus();wake.Set();Monitor.PulseAll(gate);
            }finally{Monitor.Exit(gate);}
        }

        // Small bounded local log. No keys, URLs or server credentials.
        const int HistoryLimit=200;
        readonly object recordGate=new object();
        readonly List<TransferItem> records=new List<TransferItem>();
        DateTime date=DateTime.Today,saveAt;
        bool dirty;
        long delivered,received;
        string RecordFile {get{return cache+".traffic";}}
        internal volatile string RecordError="";

        void NewDay(){
            var today=DateTime.Today;
            if(date==today)return;
            date=today;delivered=received=0;
        }
        void ChangedRecords(){
            if(dirty)return;
            dirty=true;
            saveAt=DateTime.UtcNow.AddSeconds(5);
            wake.Set();
        }
        internal void ClearRecords(){
            lock(recordGate){records.Clear();delivered=received=0;ChangedRecords();saveAt=DateTime.MinValue;wake.Set();}
        }
        void RecordComplete(string path,long bytes){
            lock(recordGate){
                NewDay();
                delivered+=bytes;
                records.Insert(0,new TransferItem{Path=path,History=true,Size=bytes,Done=bytes,Time=DateTime.UtcNow});
                if(records.Count>HistoryLimit)records.RemoveAt(HistoryLimit);
                ChangedRecords();
            }
        }
        private void RecordIncoming(string path,long bytes){
            if(bytes<=0||stopping)return;
            Interlocked.Increment(ref reads);
            lock(recordGate){
                NewDay();received+=bytes;
                var now=DateTime.UtcNow;
                TransferItem current=null;
                for(int i=0;i<records.Count;i++){
                    var row=records[i];
                    if((now-row.Time).TotalSeconds>30)break;
                    if(!Names.Equals(row.Path,path))continue;
                    if(row.Incoming&&row.Time.ToLocalTime().Date==date){
                        current=row;records.RemoveAt(i);
                    }
                    break;
                }
                if(current==null)current=new TransferItem{Path=path,History=true,Incoming=true};
                current.Time=now;current.Size+=bytes;current.Done=current.Size;
                records.Insert(0,current);
                if(records.Count>HistoryLimit)records.RemoveAt(HistoryLimit);
                ChangedRecords();
            }
        }
        internal TransferItem[] History(out long sent,out long read,bool includeRows=true){
            lock(recordGate){
                NewDay();sent=delivered;read=received;
                return includeRows?records.ConvertAll(r=>r.Copy()).ToArray():null;
            }
        }
        private void LoadRecords(){
            try{
                var f=new FileInfo(RecordFile);
                if(!f.Exists)return;
                if(f.Length>2<<20)throw new InvalidDataException();
                var raw=ProtectedData.Unprotect(File.ReadAllBytes(RecordFile),Utf8.GetBytes(cache),DataProtectionScope.CurrentUser);
                using(var b=new BinaryReader(new MemoryStream(raw),Utf8)){
                    if(b.ReadInt32()!=1)throw new InvalidDataException();
                    date=new DateTime(b.ReadInt64());delivered=b.ReadInt64();received=b.ReadInt64();
                    int count=b.ReadInt32();
                    if(count<0||count>HistoryLimit||delivered<0||received<0)throw new InvalidDataException();
                    for(int i=0;i<count;i++){
                        string p=b.ReadString();
                        DateTime t=new DateTime(b.ReadInt64(),DateTimeKind.Utc);
                        bool incoming=b.ReadBoolean();
                        long n=b.ReadInt64();
                        if(n<0||p.Length>4096||!p.StartsWith("/")||p.Contains("\\")||p.Contains("/../"))
                            throw new InvalidDataException();
                        records.Add(new TransferItem{History=true,Path=p,Incoming=incoming,Time=t,Size=n,Done=n});
                    }
                    NewDay();
                }
            }catch(Exception){records.Clear();delivered=received=0;RecordError=Lang.T("Не удалось прочитать локальную историю.", "Could not read local history.");}
        }
        // Only the upload worker writes the snapshot. No disk I/O under gate.
        private int FlushRecords(bool final){
            string temp=RecordFile+".tmp";
            try{
                byte[] raw;
                lock(recordGate){
                    if(!dirty)return -1;
                    if(!final&&DateTime.UtcNow<saveAt)return Math.Max(1,(int)Math.Min(5000,Math.Ceiling((saveAt-DateTime.UtcNow).TotalMilliseconds)));
                    using(var s=new MemoryStream())using(var b=new BinaryWriter(s,Utf8)){
                        b.Write(1);b.Write(date.Ticks);b.Write(delivered);b.Write(received);b.Write(records.Count);
                        foreach(var r in records){b.Write(r.Path);b.Write(r.Time.Ticks);b.Write(r.Incoming);b.Write(r.Size);}
                        b.Flush();raw=s.ToArray();
                    }
                    dirty=false;
                }
                var encrypted=ProtectedData.Protect(raw,Utf8.GetBytes(cache),DataProtectionScope.CurrentUser);
                File.WriteAllBytes(temp,encrypted);
                if(File.Exists(RecordFile))File.Replace(temp,RecordFile,null);else File.Move(temp,RecordFile);
                RecordError="";
            }catch(Exception){
                RecordError=Lang.T("Не удалось сохранить историю передач.", "Could not save transfer history.");
                lock(recordGate){dirty=true;saveAt=DateTime.UtcNow.AddSeconds(30);}
                return 30000;
            }
            return -1;
        }
    }
}
