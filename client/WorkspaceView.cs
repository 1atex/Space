using System;
using System.Collections.Generic;
using System.IO;

namespace SpaceDrive {
    // The DAV path is the durable identity used by open handles, sessions and
    // recovery markers. Only the Explorer boundary sees the grouped namespace.
    internal sealed class WorkspaceView {
        static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
        readonly Dictionary<string,string> display=new Dictionary<string,string>(Names);
        readonly Dictionary<string,string> mount=new Dictionary<string,string>(Names);
        readonly Dictionary<string,List<string>> children=new Dictionary<string,List<string>>(Names);
        readonly HashSet<string> allowed;
        readonly DateTime stamp=DateTime.UtcNow;
        public static bool Virtual(string key){return key.Length>0 && key[0]==':';}
        static string Top(string path){
            int i=path.IndexOf('/',1);
            return i<0?path:path.Substring(0,i);
        }
        static void Validate(string name){
            if(String.IsNullOrEmpty(name)||name=="."||name==".."||name.Length>255||
               name.IndexOfAny(Path.GetInvalidFileNameChars())>=0||name.TrimEnd(' ','.')!=name)
                throw new InvalidDataException(Lang.T("Проверьте имя пространства.", "Check the workspace name."));
        }
        void Add(string parent,string branch,string key){
            Validate(branch);
            string label=parent+"/"+branch;
            if(mount.ContainsKey(label))throw new InvalidDataException(Lang.T("Повторяется имя папки пространства.", "Duplicate workspace folder name."));
            if(key==null){
                key=":"+label;
                children.Add(key,new List<string>());
            }
            display.Add(key,label);
            mount.Add(label,key);
            children[parent==""?"/":":"+parent].Add(key);
        }
        public WorkspaceView(FolderQuota[] folders,bool owner){
            children["/"]=new List<string>();
            if(folders==null)return;
            allowed=new HashSet<string>(Names);
            foreach(var f in folders){
                Validate(f.name);
                if(!allowed.Add("/"+f.name))throw new InvalidDataException(Lang.T("Повторяется имя раздела диска.", "Duplicate drive section name."));
            }
            var roots=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var f in folders){
                if(String.IsNullOrEmpty(f.workspaceId))continue;
                Validate(f.workspaceName);
                string root;
                if(!roots.TryGetValue(f.workspaceId,out root)){
                    string label=f.workspaceName;
                    for(int i=1;allowed.Contains("/"+label)||mount.ContainsKey("/"+label);i++)
                        label=f.workspaceName+Lang.DriveText(" (пространство", " (workspace")+(i==1?"":" "+i)+")";
                    Add("",label,null);
                    root="/"+label;
                    roots.Add(f.workspaceId,root);
                }
                string key="/"+f.name;
                if(f.kind=="ready")Add(root,Lang.DriveText("Готовое", "Ready"),key);
                else if(f.kind=="inbox"&&owner)Add(root,Lang.DriveText("Входящие", "Inbox"),key);
                else if(f.kind=="personal"){
                    if(!owner){Add(root,Lang.DriveText("Мои исходники", "My files"),key);continue;}
                    string team=root+Lang.DriveText("/Участники", "/Members");
                    if(!mount.ContainsKey(team))Add(root,Lang.DriveText("Участники", "Members"),null);
                    Validate(f.personalUser);
                    Add(team,"@"+f.personalUser,key);
                }else throw new InvalidDataException(Lang.T("Неизвестный тип папки пространства.", "Unknown workspace folder type."));
            }
        }
        public string Show(string key){
            if(key=="/")return key;
            if(Virtual(key))return key.Substring(1);
            string top=Top(key),label;
            if(display.TryGetValue(top,out label))return label+key.Substring(top.Length);
            return key;
        }
        public string Resolve(string path){
            if(path=="/"||allowed==null)return path;
            string top=Top(path), key;
            if(!mount.TryGetValue(top,out key)){
                if(!allowed.Contains(top)||display.ContainsKey(top))throw new FileNotFoundException();
                return path;
            }
            int end=top.Length;
            while(Virtual(key)&&end<path.Length){
                end=path.IndexOf('/',end+1);
                if(end<0)end=path.Length;
                if(!mount.TryGetValue(path.Substring(0,end),out key))throw new FileNotFoundException();
            }
            return key+path.Substring(end);
        }
        public Entry Group(string key){
            return children.ContainsKey(key)?new Entry{Path=key,Modified=stamp,IsDir=true}:null;
        }
        public IEnumerable<Entry> List(string key,Storage storage){
            if(key=="/"){
                foreach(Entry e in storage.List("/")){
                    if(!display.ContainsKey(e.Path)&&(allowed==null||allowed.Contains(e.Path)))yield return e;
                }
            }else if(!Virtual(key)){
                foreach(Entry e in storage.List(key))yield return e;
                yield break;
            }
            List<string> list;
            if(children.TryGetValue(key,out list))foreach(var id in list)
                yield return new Entry{Path=id,Modified=stamp,IsDir=true};
        }
        public IEnumerable<string> Changed(string[] paths){
            var set=new HashSet<string>(Names);
            foreach(var path in paths)set.Add(Show(path));
            foreach(string group in children.Keys)set.Add(Show(group));
            return set;
        }
    }
}
