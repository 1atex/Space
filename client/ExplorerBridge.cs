using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SpaceDrive {
    // The native menu only asks this message-only window about one selected item.
    // No password, link, path list or upload session is written to the registry.
    internal sealed class ExplorerBridge : NativeWindow,IDisposable {
        // Explorer can cache class factories until sign-out. Give each release its
        // own menu classes, while keeping machine-wide overlay identifiers stable.
        internal static string MenuId(string prefix){
            var version=Assembly.GetExecutingAssembly().GetName().Version;
            return prefix+version.Major.ToString("X4")+version.Minor.ToString("X4")+version.Build.ToString("X4")+"}";
        }
        static readonly string ClassId=MenuId("{4FDE6D7E-9587-4ACC-BA72-");
        static readonly string PinId=MenuId("{D8F80FF4-1927-4750-93EA-");
        static readonly string DriveId=MenuId("{2698B95C-9861-46AA-9075-");
        static readonly string SendId=MenuId("{A6BFA1B0-E9D2-44C7-B063-");
        const string DriveCommand=@"Software\Classes\Drive\shell\SpaceDrive.Create";
        static readonly string DriveServer=@"Software\Classes\CLSID\"+DriveId+@"\InprocServer32";
        static readonly string SendServer=@"Software\Classes\CLSID\"+SendId+@"\InprocServer32";
        const string Settings=@"Software\SpaceDrive\Explorer";
        const string Command=@"Software\Classes\*\shell\SpaceDrive.Share";
        static readonly string Server=@"Software\Classes\CLSID\"+ClassId+@"\InprocServer32";
        const string PinCommand=@"Software\Classes\Directory\shell\SpaceDrive.Pin";
        static readonly string PinServer=@"Software\Classes\CLSID\"+PinId+@"\InprocServer32";
        readonly Storage storage;
        readonly SpaceFs volume;
        readonly string drive;
        internal enum Verb { Root, Invite, Link, Access, Request, Pin, Auto, Cloud, Free, History, Create, Favorite, Watch, Versions, Send, Web, Share, Properties, Badge, NotifyReady, NotifyFile, OpenApp, Delivery }
        const string SendCommand=@"Software\Classes\*\shell\SpaceDrive.Send";
        readonly Func<string,string> editor;
        readonly Func<string,bool> favorite;
        readonly Action<Verb,string,bool> run;
        readonly bool owner;
        Timer pending;
        const int Message=0x4A;
        [StructLayout(LayoutKind.Sequential)]struct Data {public IntPtr Type;public int Length;public IntPtr Bytes;}
        [DllImport("shell32.dll")]static extern void SHChangeNotify(uint type,uint flags,IntPtr one,IntPtr two);
        [DllImport("user32.dll")]static extern bool DestroyIcon(IntPtr h);
        static void StatusIcon(string file,int status){
            if(File.Exists(file))return;
            Color[] color={Color.Transparent,Color.FromArgb(54,128,220),Color.FromArgb(41,104,235),Color.FromArgb(201,123,17),Color.FromArgb(213,62,69),Color.FromArgb(102,116,146),Color.FromArgb(21,155,94),Color.FromArgb(132,86,218),Color.FromArgb(74,114,139)};
            using(var bitmap=new Bitmap(32,32))
            using(var g=Graphics.FromImage(bitmap))
            using(var disk=new SolidBrush(color[status]))
            using(var line=new Pen(Color.White,3.3f)){
                g.SmoothingMode=SmoothingMode.AntiAlias;
                line.StartCap=line.EndCap=LineCap.Round;line.LineJoin=LineJoin.Round;
                g.FillEllipse(disk,1,1,30,30);
                switch(status){
                    case 1:g.FillEllipse(Brushes.White,7,13,11,10);g.FillEllipse(Brushes.White,11,9,12,14);g.FillEllipse(Brushes.White,17,14,9,9);break;
                    case 6:g.DrawLines(line,new[]{new Point(9,16),new Point(14,21),new Point(23,11)});break;
                    case 7:g.DrawLine(line,10,22,22,10);g.DrawLine(line,10,22,13,21);break;
                    case 8:g.DrawEllipse(line,9,9,14,14);g.FillPie(Brushes.White,9,9,14,14,90,180);break;
                    case 2:g.DrawLine(line,16,23,16,9);g.DrawLines(line,new[]{new Point(10,15),new Point(16,9),new Point(22,15)});break;
                    case 3:g.DrawLine(line,12,10,12,22);g.DrawLine(line,20,10,20,22);break;
                    case 4:g.DrawLine(line,16,9,16,17);g.DrawLine(line,16,22,16,23);break;
                    default:for(int x=9;x<=23;x+=7)g.FillEllipse(Brushes.White,x-2,14,4,4);break;
                }
                IntPtr h=bitmap.GetHicon();
                try{using(var icon=Icon.FromHandle(h))using(var output=File.Open(file,FileMode.CreateNew,FileAccess.Write))icon.Save(output);}
                finally{DestroyIcon(h);}
            }
        }
        static string Extract(){
            string folder=Path.Combine(Program.Root,"Explorer",Installation.Version);
            Directory.CreateDirectory(folder);
            for(int i=1;i<=8;i++)StatusIcon(Path.Combine(folder,"status"+i+".ico"),i);
            string file=Path.Combine(folder,"SpaceMenu.dll");
            using(var src=Assembly.GetExecutingAssembly().GetManifestResourceStream("explorer-x64.dll"))
            using(var bytes=new MemoryStream()){
                src.CopyTo(bytes);
                var dll=bytes.ToArray();
                if(!File.Exists(file) || !System.Linq.Enumerable.SequenceEqual(dll,File.ReadAllBytes(file))){
                    string stage=file+"."+Guid.NewGuid().ToString("N")+".tmp";
                    File.WriteAllBytes(stage,dll);
                    if(File.Exists(file))File.Replace(stage,file,null);else File.Move(stage,file);
                }
            }
            return file;
        }
        static void Register(RegistryKey root,string dll,string serverKey,string command,string id){
            using(var server=root.CreateSubKey(serverKey)){
                server.SetValue("",dll);
                server.SetValue("ThreadingModel","Apartment");
            }
            if(command==null)return;
            using(var verb=root.CreateSubKey(command)){
                verb.SetValue("MultiSelectModel","Single");
                verb.SetValue("ExplorerCommandHandler",id);
            }
        }
        internal ExplorerBridge(string letter,Storage files,SpaceFs fs,bool isOwner,Action<Verb,string,bool> action,Func<string,bool> isFavorite=null,Func<string,string> getEditor=null){
            editor=getEditor;
            storage=files;volume=fs;drive=letter+@":\";run=action;owner=isOwner;favorite=isFavorite;
            string dll=Extract();
            CreateHandle(new CreateParams{Caption="SpaceDrive.Menu",Parent=new IntPtr(-3)});
            try{
                using(var root=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64)){
                    using(var key=root.CreateSubKey(Settings)){
                        key.SetValue("Window",Handle.ToInt32());
                        key.SetValue("Process",System.Diagnostics.Process.GetCurrentProcess().Id);
                        key.SetValue("Letter",(int)letter[0]);
                        key.SetValue("English",Lang.English?1:0);
                    }
                    Register(root,dll,Server,Command,ClassId);
                    Register(root,dll,PinServer,PinCommand,PinId);
                    Register(root,dll,DriveServer,DriveCommand,DriveId);
                    Register(root,dll,SendServer,SendCommand,SendId);
                    for(int i=1;i<=6;i++)Register(root,dll,OverlaySetup.Server(i),null,OverlaySetup.Id(i));
                }
                SHChangeNotify(0x08000000,0,IntPtr.Zero,IntPtr.Zero);
            }catch{Dispose();throw;}
        }
        internal void RefreshLanguage(){
            using(var root=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
            using(var key=root.CreateSubKey(Settings))
                key.SetValue("English",Lang.English?1:0);
            SHChangeNotify(0x08000000,0,IntPtr.Zero,IntPtr.Zero);
        }
        internal int State(string path,bool folder){
            int transfer=folder?1:storage.LinkState(path);
            if(transfer!=1)return transfer;
            if(editor!=null&&!String.IsNullOrEmpty(editor(path)))return 7;
            if(storage.Local!=null)switch(storage.Local.CacheState(path)){
                case 1:return 6;
                case 2:return 8;
                case 3:return 2;
                case 4:return 4;
            }
            return 1;
        }
        protected override void WndProc(ref Message msg){
            if(msg.Msg!=Message){base.WndProc(ref msg);return;}
            msg.Result=IntPtr.Zero;
            if(msg.LParam==IntPtr.Zero)return;
            try{
                var d=(Data)Marshal.PtrToStructure(msg.LParam,typeof(Data));
                int kind=d.Type.ToInt32();
                if((kind&~0xff)!=0x53503900)return;
                bool folder=(kind&0x40)!=0,invoke=(kind&0x80)!=0;
                var op=(Verb)(kind&0x3f);
                bool create=op==Verb.Create;
                bool send=op==Verb.Send;
                if(d.Bytes==IntPtr.Zero || d.Length<(create?6:folder||send?8:12) || d.Length>16384 || (d.Length&1)!=0)return;
                if((int)op>(int)Verb.Delivery||invoke&&(op==Verb.Root||op==Verb.Badge))return;
                if(!folder&&op!=Verb.Root&&op!=Verb.Link&&op!=Verb.History&&op!=Verb.Watch&&op!=Verb.Versions&&!send&&op!=Verb.Properties&&op!=Verb.OpenApp&&op!=Verb.Web&&op!=Verb.Badge&&op!=Verb.Share&&op!=Verb.NotifyFile)return;
                if(folder&&(op==Verb.Versions||send||op==Verb.Share||op==Verb.NotifyFile))return;
                if(!owner&&(op==Verb.History||op==Verb.Request))return;
                string path=Marshal.PtrToStringUni(d.Bytes,d.Length/2);
                if(send){
                    char letter=Char.ToUpperInvariant(path[0]);
                    if(letter<'A'||letter>'Z'||path[1]!=':'||path[2]!='\\'||path.StartsWith(drive,StringComparison.OrdinalIgnoreCase))return;
                }else if(!path.StartsWith(drive,StringComparison.OrdinalIgnoreCase)||(!folder&&path.IndexOf('\\',3)<0))return;
                string relative=null;
                if(create){
                    if(!String.Equals(path,drive,StringComparison.OrdinalIgnoreCase))return;
                }else{
                    foreach(string part in path.Substring(3).Split('\\'))
                        if(part.Length==0||part.TrimEnd(' ','.')!=part||part.IndexOfAny(Path.GetInvalidFileNameChars())>=0)return;
                    relative=send?path:volume.View.Resolve(path.Substring(2).Replace('\\','/'));
                    if(!send&&(WorkspaceView.Virtual(relative)||(!folder&&relative.LastIndexOf('/')<=0)))return;
                    // Delegation is scoped to an actual mount. Never widen a
                    // subfolder selection to its parent for an invite or ACL.
                    if((op==Verb.Invite||op==Verb.Access)&&relative.LastIndexOf('/')>0)return;
                }
                if((op==Verb.Delivery||op==Verb.Versions||op==Verb.NotifyReady||op==Verb.NotifyFile)&&(storage.Offline||!storage.CanWrite(relative)))return;
                int state=op==Verb.Root||op==Verb.Badge?State(relative,folder):folder||send?1:storage.LinkState(relative);
                if(op==Verb.Favorite&&favorite!=null&&favorite(relative))state=2;
                if(invoke && state>0){
                    if(pending!=null)return;
                    pending=new Timer{Interval=1};
                    pending.Tick+=delegate{
                        pending.Dispose();pending=null;
                        run(op,relative,folder);
                    };
                    pending.Start();
                }
                msg.Result=new IntPtr(state);
            }catch(Exception){msg.Result=IntPtr.Zero;}
        }
        public void Dispose(){
            if(pending!=null){pending.Dispose();pending=null;}
            try{
                using(var root=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64)){
                    root.DeleteSubKey(Command,false);
                    root.DeleteSubKey(SendCommand,false);
                    root.DeleteSubKey(SendServer,false);
                    for(int i=1;i<=6;i++)root.DeleteSubKey(OverlaySetup.Server(i),false);
                    root.DeleteSubKey(DriveCommand,false);
                    root.DeleteSubKey(DriveServer,false);
                    root.DeleteSubKey(PinCommand,false);
                    root.DeleteSubKey(PinServer,false);
                    root.DeleteSubKey(Settings,false);
                    root.DeleteSubKey(Server,false);
                }
            }catch(Exception){}
            if(Handle!=IntPtr.Zero)DestroyHandle();
        }
    }
}
