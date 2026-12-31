using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace SpaceDrive {
    // All keys are DAV paths. Re-resolve the current workspace view before
    // presenting a saved shortcut. The drive letter and project layout may change.
    internal sealed class WatchRule {
        public string Folder {get;set;}
        public string Mask {get;set;}
        public bool Recursive {get;set;}

        internal static bool ValidMask(string mask){
            if(String.IsNullOrWhiteSpace(mask)||mask.Length>255||mask.TrimEnd(' ','.')!=mask)return false;
            return !mask.Any(ch=>ch!='*'&&ch!='?'&&Array.IndexOf(Path.GetInvalidFileNameChars(),ch)>=0);
        }
        internal bool Same(WatchRule other){
            return other!=null&&Recursive==other.Recursive&&
                String.Equals(Folder,other.Folder,StringComparison.OrdinalIgnoreCase)&&
                String.Equals(Mask,other.Mask,StringComparison.OrdinalIgnoreCase);
        }
        // Literal filename with '*' and '?' only. No shell or regular expressions.
        internal bool Matches(string path){
            int n=Folder.Length;
            if(path==null||path.Length<=n+1||path[n]!='/'||!path.StartsWith(Folder,StringComparison.OrdinalIgnoreCase))return false;
            int slash=path.LastIndexOf('/');
            if(!Recursive&&slash!=n)return false;
            int i=slash+1,j=0,star=-1,from=0;
            while(i<path.Length){
                if(j<Mask.Length&&Mask[j]=='*'){star=j++;from=i;continue;}
                if(j<Mask.Length&&(Mask[j]=='?'||Char.ToUpperInvariant(Mask[j])==Char.ToUpperInvariant(path[i]))){i++;j++;continue;}
                if(star<0)return false;
                i=++from;j=star+1;
            }
            while(j<Mask.Length&&Mask[j]=='*')j++;
            return j==Mask.Length;
        }
    }

    internal sealed class Shortcuts {
        public string Scope {get;set;}
        public List<string> Favorites {get;set;}
        public List<WatchRule> Rules {get;set;}
        const int MaxFolders=16, MaxWatches=48;
        string file;
        static readonly StringComparer names=StringComparer.OrdinalIgnoreCase;

        internal static Shortcuts Load(string file){
            var scope=Path.GetFileName(file);
            var info=new FileInfo(file);
            if(!info.Exists)return new Shortcuts{file=file,Scope=scope,Favorites=new List<string>(),Rules=new List<WatchRule>()};
            if(info.Length>2*1024*1024)throw new InvalidDataException();
            var value=new JavaScriptSerializer{RecursionLimit=6}.Deserialize<Shortcuts>(Program.Reveal(File.ReadAllText(file)));
            if(value==null||value.Scope!=scope||value.Favorites==null||value.Favorites.Count>MaxFolders||
                value.Rules==null||value.Rules.Count>MaxWatches||
                value.Favorites.Any(x=>!ActivitySnapshot.Valid(x))||
                value.Rules.Any(r=>r==null||!ActivitySnapshot.Valid(r.Folder)||!WatchRule.ValidMask(r.Mask)))
                throw new InvalidDataException();
            value.file=file;
            return value;
        }
        void Commit(List<string> folders,List<WatchRule> rules){
            var json=new JavaScriptSerializer().Serialize(new Shortcuts{Scope=Scope,Favorites=folders,Rules=rules});
            string content=Program.Protect(json);
            if(content.Length>2*1024*1024)throw new IOException(Lang.T("Слишком длинные пути в списке. Удалите ненужные записи.", "Paths too long. Remove unused entries."));
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                File.WriteAllText(temp,content);
                if(File.Exists(file))File.Replace(temp,file,null);else File.Move(temp,file);
            }finally{if(File.Exists(temp))File.Delete(temp);}
            Favorites=folders;Rules=rules;
        }
        internal bool Has(string path){return Favorites.Contains(path,names);}
        internal bool Toggle(string path){
            if(!ActivitySnapshot.Valid(path))throw new IOException(Lang.T("Неверный путь.", "Invalid path."));
            var list=Favorites.Where(x=>!names.Equals(x,path)).ToList();
            bool add=list.Count==Favorites.Count;
            if(add){
                if(list.Count>=MaxFolders)throw new IOException(Lang.T("В избранном уже 16 папок. Сначала уберите одну из них.", "16 folders already in favorites. Remove one first."));
                list.Insert(0,path);
            }
            Commit(list,Rules);
            return add;
        }
        internal void Add(WatchRule item){
            if(!ActivitySnapshot.Valid(item.Folder)||!WatchRule.ValidMask(item.Mask))
                throw new IOException(Lang.T("Введите имя или маску файла без пути.", "Enter a file name or pattern without a path."));
            if(Rules.Any(x=>x.Same(item)))throw new IOException(Lang.T("Такая подписка уже есть.", "This alert already exists."));
            if(Rules.Count>=MaxWatches)throw new IOException(Lang.T("Уже есть 48 подписок. Сначала удалите ненужные.", "48 alerts already saved. Remove unused alerts first."));
            var list=new List<WatchRule>(Rules);list.Insert(0,item);
            Commit(Favorites,list);
        }
        internal void Remove(WatchRule rule){
            var list=Rules.Where(x=>!x.Same(rule)).ToList();
            Commit(Favorites,list);
        }
        internal bool Matches(ActivityEntry entry){
            if(entry.Dir||!(entry.Action=="create"||entry.Action=="replace"||entry.Action=="copy"||
                entry.Action=="move"||entry.Action=="restore"))return false;
            foreach(var r in Rules)if(r.Matches(entry.Destination))return true;
            return false;
        }
        internal static string Visible(string path,WorkspaceView view){
            if(view==null||!ActivitySnapshot.Valid(path))return null;
            var shown=view.Show(path);
            try{
                if(!ActivitySnapshot.Valid(shown)||!names.Equals(path,view.Resolve(shown)))return null;
            }catch(FileNotFoundException){return null;}
            return shown.TrimStart('/').Replace('/','\\');
        }
    }
}
