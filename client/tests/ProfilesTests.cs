using System;
using System.IO;
using System.Net;
using System.Text;
using System.Drawing;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace SpaceDrive {
    // All profile records and publisher resources are local fixtures.
    // No installation, registry access, live profiles, API calls or mount.
    static class ProfilesTests {
        static void Check(bool ok,string what){if(!ok)throw new InvalidOperationException(what);}
        static Profile Sample(string server,string login){
            return new Profile{server=server,username=login,drive="D",capacityBytes=12345,
                owner=true,secret=Program.Protect("test-"+login)};
        }
        static void Origin(){
            Check(AccountApi.Address(" HTTPS://One.example.test:443/space/#join=test ")=="one.example.test","invite origin");
            Check(AccountApi.Address("two.example.test:9443/")=="two.example.test:9443","port");
            foreach(string bad in new[]{"","http://one.example.test","https://guest@one.example.test","https://one.example.test\\other",
                "one.example.test?q=1","one.example.test:0","https://one.example.test/private","https://a.example.test#@b.example.test",
                "https://one.example.test:65536","https://a.example.test:9443/user/password","file:///tmp/x"}){
                try{AccountApi.Address(bad);throw new Exception("accepted "+bad);}catch(InvalidDataException){}
            }
            Check(Updater.ForServer("ONE.example.test")&&!Updater.ForServer("two.example.test")&&!Updater.ForServer("one.example.test:9443"),"publisher isolation");
            Check(Updater.Check("two.example.test")==null,"off-publisher request");
            Check(Updater.Group("00000019000000000000000000000000",false)=="25"&&
                Updater.Group("bad",false)=="99"&&Updater.Group("bad",true)=="pilot","rollout cohorts");
            Check(Updater.Channel("one.example.test")=="custom"&&Updater.Channel("other.test")=="manual","channel isolation");
            var first=Installation.Device("demo","one.example.test","jo");
            Check(first==Installation.Device("demo","ONE.example.test","jo")&&first!=Installation.Device("demo","one.example.test","li")&&
                first!=Installation.Device("demo","two.example.test","jo")&&first==Installation.Device("demo","one.example.test","jo"),"origin-based identity");
            Console.WriteLine("OK HTTPS origin, port, publisher and per-account installation identity");
        }
        static void IdleAllocations(){
            var sample=Encoding.UTF8.GetBytes("{\"name\":\"Общая " + new string('a',503) + "\"}");
            string text=Encoding.UTF8.GetString(sample);
            foreach(long size in new long[]{-1,0,1,sample.Length,sample.Length+3})
                using(var input=new MemoryStream(sample))
                    Check(AccountApi.ReadUtf8(input,size,8192,"limit")==text,"profile length handling");
            using(var input=new MemoryStream(new byte[0]))
                Check(AccountApi.ReadUtf8(input,0,32,"limit")=="","empty response");
            using(var input=new MemoryStream(new byte[8193]))
                Check(AccountApi.ReadUtf8(input,-1,8193,"limit").Length==8193,"bounded growth");
            foreach(long size in new long[]{-1,1,sample.Length-1,sample.Length})
                using(var input=new MemoryStream(sample)){
                    try{AccountApi.ReadUtf8(input,size,sample.Length-1,"limit");throw new Exception("response exceeded limit");}
                    catch(InvalidDataException){}
                }
            const int count=100;
            long mark=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<count;i++)
                using(var input=new MemoryStream(sample))
                    Check(AccountApi.ReadUtf8(input,sample.Length,2<<20,"limit")==text,"decoder");
            long bytes=GC.GetAllocatedBytesForCurrentThread()-mark;
            Check(bytes < count * 2500,"redundant profile buffers");
            Installation.Device("demo","one.example.test","jo");
            mark=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<count;i++)Installation.Device("demo","one.example.test","jo");
            long device=GC.GetAllocatedBytesForCurrentThread()-mark;
            Check(device==0,"identity cache hit allocations");
            Console.WriteLine("OK 100 reads of "+sample.Length+" bytes, "+bytes+" managed bytes, 100 cached device IDs "+device+" bytes");
        }
        static void Archive(string file,string images){
            var a=Sample("one.example.test","mira");var b=Sample("two.example.test:9443","alex");
            var c=Sample("one.example.test","ivan");var list=ProfileList.Read(file,a);
            ProfileList.Save(file,list,b);
            var saved=ProfileList.Read(file,b);
            Check(saved.Count==2&&saved[0]==b&&ProfileList.Same(saved[1],a)&&!saved[1].owner,"restoring active and untrusted roles");
            Check(Program.Reveal(saved[1].secret)=="test-mira"&&!Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(a.server),"encrypted records");
            using(var local=new OfflineStore(file+".cache",null)){
                var shortcuts=Shortcuts.Load(file+".favorites");
                shortcuts.Toggle("/Film/Демо");
                var prefs=PortableProfileData.Capture(b,local,shortcuts,saved.ToArray());
                var output=file+".space.json";
                prefs.Write(output);
                var doc=File.ReadAllText(output);
                Check(!doc.Contains(a.secret)&&!doc.Contains(b.secret)&&!doc.Contains("test-alex")&&!doc.Contains("secret")&&!doc.Contains("owner"),"settings leak");
                var back=PortableProfileData.Read(output);
                Check(back.Accounts[0].Matches(b)&&back.Accounts[1].Matches(a)&&back.Favorites[0]=="/Film/Демо","preferences round trip");
                if(images!=null){
                    Capture(new PortableProfilePicker(back),images,"import-settings");
                    Capture(new ProfileTransferWindow(b,local,shortcuts,delegate{}),images,"settings-transfer");
                }
                foreach(var invalid in new[]{doc.Replace(b.server,"https://wrong.invalid"),doc.Replace("/Film/Демо","/Film/../bad"),doc.Replace("space-preferences/1","space-preferences/2")}){
                    File.WriteAllText(output,invalid);
                    try{PortableProfileData.Read(output);throw new Exception("accepted invalid settings");}catch(InvalidDataException){}
                }
            }
            ProfileList.Save(file,saved,c);
            saved=ProfileList.Read(file,c);
            Check(saved.Count==3&&saved[0]==c,"new login");
            if(images!=null){
                Capture(new ServerChooser(file,saved),images,"profiles");
                Capture(new Welcome(new Profile{drive="D",server="two.example.test"},false,true),images,"connect");
            }
            ProfileList.Save(file,saved.Where(x=>!ProfileList.Same(x,a)).ToList(),c);
            Check(ProfileList.Read(file,c).Count==2,"forget");
            var data=File.ReadAllBytes(file);data[data.Length-1]^=1;File.WriteAllBytes(file,data);
            try{ProfileList.Read(file,b);throw new Exception("corrupted archive accepted");}catch(CryptographicException){}
            Console.WriteLine("OK encrypted account list, active profile, switch, forget and corrupted archive");
        }
        static void Capture(Form window,string dir,string name){
            using(window){
                window.Opacity=0;window.ShowInTaskbar=false;window.FormBorderStyle=FormBorderStyle.None;
                window.Show();window.PerformLayout();
                using(var bitmap=new Bitmap(window.Width,window.Height)){
                    window.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));
                    bitmap.Save(Path.Combine(dir,name+".png"));
                }
                window.Close();
            }
        }
        static ActivitySnapshot Read(HttpStatusCode code,byte[] body,ActivitySnapshot latest,long length=-1){
            string cursor;bool refresh=false;
            using(var src=new MemoryStream(body)){
                var result=ChangeFeed.ReadSnapshot(code,src,latest==null?"":latest.Cursor,latest,out cursor,ref refresh,length);
                Check(!refresh&&cursor==result.Cursor,"snapshot");return result;
            }
        }
        static void Feed(){
            foreach(var bad in new[]{"/","/a/","/a/.","/a/..","/a/../x","/a/file:stream","/a/trailing ","//a","/a\\b","/file."})
                Check(!ActivitySnapshot.Valid(bad),"invalid activity path");
            Check(ActivitySnapshot.Valid("/Team/Photo 2/Изображение.png"),"valid path");
            var notices=new NoticePage{items=Enumerable.Range(0,50).Select(x=>new Notice{id=50-x}).ToArray(),unread=38,muted=2};
            var summary=notices.Summary();
            Check(summary.items.Length==1&&summary.items[0].id==50&&summary.unread==38&&summary.muted==2&&summary.more&&notices.items.Length==50,"inbox retained");
            Check(summary.Revision=="0","legacy notice summary");
            summary.cursor=new string('x',64);
            Check(summary.Revision=="0","invalid notice cursor");
            summary.cursor=new string('b',64);
            Check(summary.Summary()==summary&&summary.Revision==summary.cursor,"compact notice reuse");
            var sample=new ActivitySnapshot{Cursor=new string('a',64),Policy=new string('b',64),Active=new ActivityEntry[0],Online=new[]{"mira"},
                Items=Enumerable.Range(1,40).Select(i=>new ActivityEntry{Path="/Team/Photos/Frame "+i+".png",User="mira",Action="create",Seq=i}).ToArray()};
            var body=Encoding.UTF8.GetBytes(Program.Json.Serialize(sample));
            var empty=new byte[0];
            var cached=Read(HttpStatusCode.OK,body,null);
            Check(Read(HttpStatusCode.OK,body,null,body.Length).Items.Length==40,"fixed-length feed");
            var marked=Encoding.UTF8.GetPreamble().Concat(body).ToArray();
            Check(Read(HttpStatusCode.OK,marked,null,marked.Length).Cursor==cached.Cursor,"fixed-length UTF-8 preamble");
            Check(cached.Display.Length==40&&cached==Read(HttpStatusCode.NoContent,empty,cached),"204 reuse");
            Check(cached.Display==cached.Items,"redundant idle display copy");
            sample.Active=new[]{new ActivityEntry{Path="/Team/upload.bin",Action="upload",User="anna"}};
            sample.Editing=new[]{null,new ActivityEntry{Path="/../bad",User="anna"},sample.Items[0]};
            var full=Read(HttpStatusCode.OK,Encoding.UTF8.GetBytes(Program.Json.Serialize(sample)),cached);
            Check(full.Editing.Length==1&&full.Display.Length==42&&full.Display[1].Sending,"full response from legacy server");
            Check(Read(HttpStatusCode.OK,body,full).Display.Length==40,"eco snapshot after full response");
            try{Read(HttpStatusCode.NoContent,empty,null);throw new Exception("204 initial state accepted");}catch(InvalidDataException){}
            AppDomain.MonitoringIsEnabled=true;
            var domain=AppDomain.CurrentDomain;
            long start=domain.MonitoringTotalAllocatedMemorySize;
            for(int i=0;i<30;i++)Read(HttpStatusCode.OK,body,cached);
            long normal=domain.MonitoringTotalAllocatedMemorySize-start;
            start=domain.MonitoringTotalAllocatedMemorySize;
            for(int i=0;i<30;i++)Read(HttpStatusCode.OK,body,cached,body.Length);
            long sized=domain.MonitoringTotalAllocatedMemorySize-start;
            start=domain.MonitoringTotalAllocatedMemorySize;
            for(int i=0;i<30;i++)Read(HttpStatusCode.NoContent,empty,cached);
            long quiet=domain.MonitoringTotalAllocatedMemorySize-start;
            Check(quiet<normal,"idle parsing");
            Console.WriteLine("OK 30 identical replies of 40 events each, cumulative managed allocations in decoder only: "+normal+" bytes with streamed 200, "+sized+" bytes with fixed-length 200, "+quiet+" with 204");
        }
        static void UpdateTiming(){
            var now=new DateTime(2027,1,1,13,22,0,DateTimeKind.Utc);
            var schedule=new UpdateSchedule();
            Check(schedule.Due(now,false),"check on startup");
            schedule.Complete(now,true);
            Check(Installation.NextCheck==new DateTimeOffset(now.AddHours(1)).ToUnixTimeMilliseconds().ToString(),"hourly diagnostic");
            Check(schedule.IdleLabel().Contains(Installation.Version) &&
                  schedule.IdleLabel().Contains(now.ToLocalTime().ToString("HH:mm")),"visible update time");
            Check(!schedule.Due(now.AddMinutes(59),false)&&schedule.Due(now.AddHours(1),false),"hourly check");
            Check(!schedule.Due(now.AddSeconds(299),true)&&schedule.Due(now.AddMinutes(5),true),"panel cooldown");
            Check(schedule.Due(now.AddMinutes(-3),false),"backward clock adjustment");
            schedule.Complete(now,false);
            Check(Installation.NextCheck==new DateTimeOffset(now.AddMinutes(5)).ToUnixTimeMilliseconds().ToString(),"retry diagnostic");
            Check(!schedule.Due(now.AddMinutes(4),false)&&schedule.Due(now.AddMinutes(5),false),"retry timing");
            Console.WriteLine("OK startup, hourly, panel, clock adjustment and retry checks");
        }
        [STAThread] static void Main(string[] args){
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            UpdateTiming();Origin();IdleAllocations();Archive(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"profiles.bin"),args.Length==0?null:args[0]);Feed();
        }
    }
}
