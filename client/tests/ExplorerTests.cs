using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Threading;
using System.Windows.Forms;
using Verb=SpaceDrive.ExplorerBridge.Verb;

namespace SpaceDrive {
    static class ExplorerTests {
        static void Check(bool success,string what){if(!success)throw new Exception(what);}
        static readonly FolderQuota[] mounts={
            new FolderQuota{name="Команда",role="write"},new FolderQuota{name="Архив",role="read"},
            new FolderQuota{name="WS · Готовое",workspaceId="test",workspaceName="WS",kind="ready",role="write"}};
        const string folder="/Команда/Монтаж";
        static Shortcuts Entries(string file){
            var s=Shortcuts.Load(file);
            Check(s.Toggle(folder)&&s.Has(folder.ToUpperInvariant()),"favorite");
            Check(!s.Toggle(folder.ToLowerInvariant())&&!s.Has(folder),"remove favorite");
            s.Toggle(folder);
            var view=new WorkspaceView(mounts,false);
            Check(Shortcuts.Visible("/WS · Готовое/Видео",view)==@"WS\Готовое\Видео","mapped");
            Check(Shortcuts.Visible("/Чужая/Заметки",view)==null&&Shortcuts.Visible("/Команда/../Обход",view)==null,"revoked");
            var r=new WatchRule{Folder=folder,Mask="Серия ??*.MOV"};
            s.Add(r);
            Check(r.Matches(folder+"/серия 01 - финал.mov")&&!r.Matches(folder+"/Серия 0.mov"),"wildcards");
            Check(!r.Matches(folder+"/Папка/Серия 01.mov")&&!r.Matches(folder+" 2/Серия 01.mov"),"boundaries");
            r=new WatchRule{Folder=folder,Mask="*.zip",Recursive=true};
            s.Add(r);
            Check(r.Matches(folder+"/Финал/f.zip")&&!r.Matches(folder+"/a.zip.tmp"),"nested match");
            bool rejected=false;
            try{s.Add(r);}catch(IOException){rejected=true;}
            Check(rejected,"duplicate");
            foreach(var bad in new[]{"","../*","a|b","a:b","N\\*","a.","*.zip "})
                Check(!WatchRule.ValidMask(bad),"invalid mask");
            var ev=new ActivityEntry{Action="move",Path="/Команда/new",To=folder+"/clip.zip"};
            Check(s.Matches(ev),"destination");
            ev.Dir=true;Check(!s.Matches(ev),"folder");
            ev.Dir=false;ev.Action="delete";Check(!s.Matches(ev),"delete");
            Check(!File.ReadAllText(file).Contains(folder),"plaintext path");
            var fresh=Shortcuts.Load(file);
            Check(fresh.Rules.Count==2&&fresh.Has(folder),"reload");
            File.Copy(file,file+"other");
            rejected=false;
            try{Shortcuts.Load(file+"other");}catch(InvalidDataException){rejected=true;}
            Check(rejected,"profile mix-up");
            fresh.Remove(r);
            Check(Shortcuts.Load(file).Rules.Count==1,"unsubscribe");
            fresh.Add(r);
            fresh.Add(new WatchRule{Folder="/WS · Готовое",Mask="Финал.mp4"});
            return fresh;
        }
        [StructLayout(LayoutKind.Sequential)]struct Data {public IntPtr Type;public int Length;public IntPtr Bytes;}
        const BindingFlags fields=BindingFlags.Instance|BindingFlags.NonPublic;
        static int Query(ExplorerBridge bridge,Verb op,string path,bool dir){
            var chars=Marshal.StringToHGlobalUni(path);
            var data=Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Data)));
            try{
                var d=new Data{Type=new IntPtr(0x53503900|(int)op|(dir?0x40:0)),Length=path.Length*2,Bytes=chars};
                Marshal.StructureToPtr(d,data,false);
                object[] args={Message.Create(IntPtr.Zero,0x4A,IntPtr.Zero,data)};
                typeof(ExplorerBridge).GetMethod("WndProc",fields).Invoke(bridge,args);
                return ((Message)args[0]).Result.ToInt32();
            }finally{Marshal.FreeHGlobal(chars);Marshal.FreeHGlobal(data);}
        }
        static void Bridge(string root,Shortcuts shortcuts){
            // Do not invoke the real bridge constructor or Dispose: those touch HKCU.
            var b=(ExplorerBridge)FormatterServices.GetUninitializedObject(typeof(ExplorerBridge));
            using(var storage=new Storage(null,Path.Combine(root,"fixture"))){
                storage.ChangedFolders(mounts);
                var volume=new SpaceFs(storage,1L<<30){View=new WorkspaceView(mounts,false)};
                Action<string,object> set=(name,value)=>typeof(ExplorerBridge).GetField(name,fields).SetValue(b,value);
                set("drive",@"X:\");set("volume",volume);set("storage",storage);
                set("favorite",new Func<string,bool>(shortcuts.Has));
                const string dir=@"X:\Команда\Монтаж",file=dir+@"\Отчёт.docx";
                Check(Query(b,Verb.Send,@"C:\x",false)==1&&Query(b,Verb.Send,file,false)==0,"Drop local only");
                foreach(var invalid in new[]{@"\\host\shared\file",@"D:\folder\..\file",@"C:\x:ads",@"D:\x."})
                    Check(Query(b,Verb.Send,invalid,false)==0,"invalid send path");
                Check(Query(b,Verb.Badge,file,false)==1&&Query(b,Verb.Web,file,false)==1&&Query(b,Verb.Properties,dir,true)==1,"cloud menu");
                set("editor",new Func<string,string>(x=>"alice"));
                Check(Query(b,Verb.Badge,file,false)==7&&Query(b,Verb.Root,file,false)==7,"active editor");
                Check(Query(b,Verb.OpenApp,file,false)==1&&Query(b,Verb.OpenApp,dir,true)==1,"open in Veldisk");
                Check(Query(b,Verb.Web,file,false)==1&&Query(b,Verb.Web,dir,true)==1,"explicit browser");
                Check(Query(b,Verb.OpenApp,@"X:\Чужая",true)==0&&Query(b,Verb.OpenApp,@"C:\local",true)==0,"scoped to drive");
                Check(Query(b,Verb.Share,file,false)==1&&Query(b,Verb.Share,dir,true)==0,"share file");
                Check(Query(b,Verb.Favorite,dir,true)==2,"favorite state");
                Check(Query(b,Verb.Favorite,dir+"а",true)==1,"add favorite");
                Check(Query(b,Verb.Favorite,file,false)==0&&Query(b,Verb.Versions,dir,true)==0,"file/folder");
                Check(Query(b,Verb.Watch,dir,true)==1&&Query(b,Verb.Watch,file,false)==1,"subscriptions");
                Check(Query(b,Verb.NotifyFile,file,false)==1&&Query(b,Verb.NotifyFile,dir,true)==0,"notify writable files only");
                Check(Query(b,Verb.NotifyFile,@"X:\Архив\Отчёт.docx",false)==0,"notify denies readers");
                Check(Query(b,Verb.Delivery,dir,true)==1&&Query(b,Verb.Delivery,file,false)==0,"Delivery only on folders");
                Check(Query(b,Verb.Delivery,@"X:\Архив",true)==0&&Query(b,Verb.Delivery,@"C:\local",true)==0,"Delivery respects grants");
                Check(Query(b,Verb.NotifyReady,dir,true)==1&&Query(b,Verb.NotifyReady,file,false)==0,"ready folders only");
                Check(Query(b,Verb.NotifyReady,@"X:\Архив",true)==0,"ready denies readers");
                Check(Query(b,Verb.Versions,file,false)==1&&Query(b,Verb.History,file,false)==0,"editor");
                Check(Query(b,Verb.Versions,@"X:\Архив\Отчёт.docx",false)==0,"reader");
                Check(Query(b,Verb.Watch,@"X:\Чужая",true)==0&&Query(b,Verb.Favorite,@"X:\WS",true)==0,"mount");
                Check(Query(b,Verb.Watch,@"X:\Команда\..\foo.zip",false)==0&&Query(b,Verb.Watch,@"C:\local",true)==0,"invalid path");
                storage.Offline=true;
                Check(Query(b,Verb.Versions,file,false)==0,"offline");
                Check(Query(b,Verb.NotifyFile,file,false)==0,"notify offline");
                Check(Query(b,Verb.Delivery,dir,true)==0,"Delivery offline");
                Check(Query(b,Verb.NotifyReady,dir,true)==0,"ready offline");
            }
        }
        static void Capture(Form form,string output,string filename,bool wait){
            using(form){
                form.Opacity=0;form.ShowInTaskbar=false;form.Show();form.PerformLayout();
                if(wait){
                    var list=form.Controls.OfType<ExplorerList>().Single();
                    for(int i=0;i<100&&list.Items.Count==0;i++){Thread.Sleep(10);Application.DoEvents();}
                    Check(list.Items.Count==2&&list.SelectedIndex==0,"version list");
                }
                if(output!=null)using(var bmp=new Bitmap(form.Width,form.Height)){
                    form.DrawToBitmap(bmp,new Rectangle(Point.Empty,bmp.Size));
                    bmp.Save(Path.Combine(output,filename+".png"));
                }
                if(output!=null){
                    form.FormBorderStyle=FormBorderStyle.None;
                    form.PerformLayout();
                    using(var bmp=new Bitmap(form.Width,form.Height)){
                        form.DrawToBitmap(bmp,new Rectangle(Point.Empty,bmp.Size));
                        bmp.Save(Path.Combine(output,filename+"-content.png"));
                    }
                }
                form.Close();
            }
        }
        [STAThread] static void Main(string[] args){
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string root=AppDomain.CurrentDomain.BaseDirectory;
            string output=args.Length==0?null:args[0];
            var store=Entries(Path.Combine(root,"demo.shortcuts"));
            Bridge(root,store);
            var inbox=new NotificationCenter();
            var demo=new NoticePage{unread=3,seen=3,more=true,items=new Notice[6]};
            var titles=new[]{"alex добавил файл","Скачали файл Space Drop","Вам открыт доступ","mira обновил файл","Заканчивается место","alex создал папку"};
            var detail=new[]{"Монтаж / Финал.mov","Съёмка.zip","Проект · Редактирование","Команда / Сценарий.docx","Архив · занято 90% или больше","Монтаж / Исходники"};
            for(int i=0;i<6;i++)demo.items[i]=new Notice{id=6-i,title=titles[i],detail=detail[i],at=DateTimeOffset.Now.AddMinutes(-11*i).ToUnixTimeMilliseconds()};
            inbox.Render(demo,false);
            Check(inbox.Controls.OfType<ExplorerList>().Single().Items.Count==6,"inbox");
            using(var prefs=new NoticeOptions(23,false))Check(prefs.Mask==23,"legacy notification mask");
            using(var prefs=new NoticeOptions(128)){
                Check(prefs.Mask==128,"personal alerts enabled by default");
                var bits=prefs.Controls.OfType<SpaceToggle>().ToArray();
                Check(bits.Length==8&&bits[0].Checked&&!bits[1].Checked,"file preference order");
                foreach(var bit in bits)bit.Checked=false;
                Check(prefs.Mask==255,"mute all alerts");
                bits[0].Checked=true;
                Check(prefs.Mask==191,"allow only personal file alerts");
            }
            Capture(inbox,output,"notifications",false);
            var view=new WorkspaceView(mounts,false);
            Capture(new WatchPanel(store,view,folder,true),output,"watch",false);
            Capture(new WatchPanel(store,view,null,true),output,"subscriptions",false);
            var versions=new[]{
                new VersionInfo{id="526",at=1798376432000,expiresAt=1800968432000,size=3571402,username="sasha",action="replace"},
                new VersionInfo{id="520",at=1798346520000,expiresAt=1800938520000,size=2927402,username="nikita",action="replace"}};
            var json=Program.Json.Serialize(new VersionApi.Page{items=versions});
            Check(Program.Json.Deserialize<VersionApi.Page>(json).items.All(v=>v.Valid()),"version payload");
            Check(VersionApi.Accepted(folder+"/Фильм.mov",new VersionApi.Result{ok=true,path=folder+"/Фильм (восстановлено).mov"}),"copy");
            foreach(string path in new[]{"/Чужая/Фильм.mov",folder+"/../Отчёт",folder+"/a\"b",null})
                Check(!VersionApi.Accepted(folder+"/Фильм.mov",new VersionApi.Result{ok=true,path=path}),"unsafe destination");
            Capture(new VersionPanel(@"Команда\Монтаж\Проект.psd",()=>versions,id=>null),output,"versions",true);
            Console.WriteLine("OK Explorer commands, grant isolation, per-profile favorites, subscriptions, version list and copy destination");
        }
    }
}
