using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed partial class LanShare {
        internal LanShare(OfflineStore local) {
            offline=local;
            available=Lang.English?new[]{"Studio","Raw footage","Renders"}:new[]{"Студия","Исходники","Рендеры"};
            post=delegate{return new Reply{folders=available};};
            lanSent=144L<<20;
            lanPinned=72L<<20;
        }
        internal void TestSources(int count) {
            peers.Clear();
            for(int i=1;i<=count;i++) peers.Add(new Session{
                Name="192.168.1."+(20+i)+":40961", Bytes=i*12L*1024*1024, Speed=i*3145728L
            });
        }
    }

    internal sealed partial class OfflinePanel {
        internal static void TestSwarm(string[] args) {
            string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
            using(var store=new OfflineStore(root,new Dav("example.invalid","test","test")))
            using(var lan=new LanShare(store))
            using(var f=new OfflinePanel("X",null,store,lan)){
                f.Opacity=0;
                f.Show();
                f.timer.Stop();
                f.local.Visible=false;
                f.network.Visible=true;
                f.networkTab.BackColor=primaryFill;
                f.networkTab.ForeColor=onPrimary;
                f.localTab.BackColor=secondary;
                f.localTab.ForeColor=ink;
                f.addresses.Items.Add("192.168.1.12");
                f.addresses.SelectedIndex=0;
                f.RefreshLan();
                if(!f.noPeers.Visible||!f.host.Enabled||!f.join.Enabled)throw new Exception("initial Swarm state");
                lan.TestSources(3);
                f.RefreshLan();
                if(!f.peers.Visible||f.peers.Items.Count!=3||!f.host.Visible||!f.join.Enabled||!f.stop.Enabled)
                    throw new Exception("source list");
                f.peers.SelectedIndex=1;
                f.code.Text="1234";
                f.RefreshLan();
                if(f.peers.SelectedIndex!=1||f.code.Text!="1234")throw new Exception("refresh lost pairing state");
                f.code.Clear();
                Transfers.CaptureForm(f,args,Lang.English ? "swarm-en" : "swarm");
                using(var dialog=new AutoSwarmPanel(lan, store)) dialog.Exercise(args);
                lan.TestSources(8);
                f.RefreshLan();
                if(f.join.Enabled||!f.forgetPeer.Enabled)throw new Exception("source limit");
                lan.Forget((string)f.peers.SelectedItem);
                f.RefreshLan();
                if(!f.join.Enabled||f.peers.Items.Count!=7)throw new Exception("forget source");
                lan.Stop();
                f.RefreshLan();
                if(!f.noPeers.Visible||f.stop.Enabled||f.peers.Visible)throw new Exception("stop Swarm");
            }
        }
    }
    internal sealed partial class AutoSwarmPanel {
        internal void Exercise(string[] args) {
            Opacity=0;
            Show();
            timer.Stop();
            if(enabled.Checked||folders.Enabled||rate.Enabled||folders.Items.Count!=3)throw new Exception("Auto consent");
            enabled.Checked=true;
            if(!folders.Enabled||rate.Enabled||pause.Enabled)throw new Exception("receive only");
            folders.SetSelected(0,true);
            folders.SetSelected(1,true);
            rate.Value=16;
            if(!rate.Enabled||!pause.Enabled||!battery.Enabled||!apply.Enabled)throw new Exception("host settings");
            RefreshState();
            if(folders.SelectedItems.Count!=2||sources.Items.Count!=3)throw new Exception("persistence of choices");
            if(summary.Text.Contains("выключен")||summary.Text.Contains("is off"))throw new Exception("conflicting discovery state");
            Transfers.CaptureForm(this,args,Lang.English?"autoswarm-en":"autoswarm");
        }
    }
    internal sealed partial class Transfers {
        static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
        static void TestPower(){
            // Only exercise the state machine. Never invoke a system command.
            var time=DateTime.UtcNow;
            var p=new QueuePower();
            Check(!p.Tick(true,0,1,1,time),"unexpected default");
            p.Arm(1,0,0);
            Check(!p.Tick(true,1,0,0,time)&&p.Armed&&p.Remaining==0,"premature");
            Check(!p.Tick(true,0,1,0,time)&&p.Remaining==60,"no countdown");
            p.Cancel();
            Check(!p.Tick(true,0,1,0,time.AddMinutes(1)),"ignored cancellation");
            p.Arm(1,0,0);
            Check(!p.Tick(true,0,1,1,time)&&!p.Armed,"failure");
            p.Arm(1,0,0);
            Check(!p.Tick(true,0,0,0,time)&&!p.Armed,"abandoned transfer");
            p.Arm(1,0,0);
            Check(!p.Tick(true,2,0,0,time)&&!p.Armed,"unexpected files");
            p.Arm(1,0,0);p.Tick(true,0,1,0,time);
            Check(!p.Tick(false,0,1,0,time.AddSeconds(1))&&!p.Armed,"other transfers");
            p.Arm(1,0,0);p.Tick(true,0,1,0,time);
            Check(!p.Tick(true,0,1,0,time.AddSeconds(62))&&!p.Armed,"waking from sleep");
            p.Arm(1,0,0);
            for(int i=0;i<60;i++)Check(!p.Tick(true,0,1,0,time.AddSeconds(i)),"early");
            Check(p.Tick(true,0,1,0,time.AddSeconds(60))&&!p.Armed,"one-shot");
        }
        internal static void CaptureForm(Form f,string[] args,string name){
            if(args.Length==0)return;
            f.Opacity=0;f.Show();f.PerformLayout();
            using(var bmp=new Bitmap(f.ClientSize.Width,f.ClientSize.Height))
            using(var all=new Bitmap(f.Width,f.Height)){
                f.DrawToBitmap(all,new Rectangle(Point.Empty,all.Size));
                var origin=f.PointToScreen(Point.Empty);
                using(var g=Graphics.FromImage(bmp))g.DrawImageUnscaled(all,f.Left-origin.X,f.Top-origin.Y);
                bmp.Save(Path.Combine(args[0],name+".png"),System.Drawing.Imaging.ImageFormat.Png);
            }
        }
        [STAThread] public static int Main(string[] args){
            try{
                TestPower();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                OfflinePanel.TestSwarm(args);
                string locale=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
                try{
                    Check(Lang.Save(locale,true),"test language");
                    OfflinePanel.TestSwarm(args);
                } finally {
                    Lang.Save(locale,false);
                    File.Delete(Path.Combine(locale,"language.txt"));
                    Directory.Delete(locale);
                }
                Check(Eta(90,1)=="1 мин 30 с"&&Eta(200,0)=="","ETA");
                using(var f=new Transfers(null,null,null,null,null,null,null)){
                    f.OpenSwarm=delegate{};
                    const long m=1L<<20;
                    var items=new[]{
                        new TransferItem{Path="/Студия/Премьера/Монтаж.mov",Size=5120*m,Done=3180*m,Rate=16*m,Active=true,Priority=1},
                        new TransferItem{Path="/Студия/Премьера/Исходники.zip",Size=2350*m,Done=820*m,Held=true},
                        new TransferItem{Path="/Студия/Премьера/Заставка.mp4",Size=248*m}};
                    var view=new WorkspaceView(null,false);
                    f.rates.Text="↑ 16 МиБ/с     ↓ 1,2 МиБ/с";
                    f.Render(items,3510*m,820*m,view);
                    Check(f.list.Items.Count==4&&f.Current.Item.Active,"group");
                    f.UpdateDelta(0);
                    var empty=f.delta.Text;
                    f.UpdateDelta(3L*1024*m);
                    Check(f.delta.Text!=empty && f.delta.Text.Contains("Delta") && f.delta.Bottom<=f.toggle.Top,"session savings");
                    CaptureForm(f,args,"transfers");
                    f.list.SelectedIndex=0;f.Fold();
                    f.Render(items,3510*m,820*m,view);
                    Check(f.list.Items.Count==1,"fold");
                    f.group.Checked=false;
                    f.Render(items,3510*m,820*m,view);
                    Check(f.list.Items.Count==3,"flat");
                    f.history=true;
                    f.Render(new[]{new TransferItem{History=true,Incoming=true,Path="/Студия/Премьера/Заставка.mp4",Time=DateTime.UtcNow}},0,0,view);
                    Check(f.list.Items.Count==1&&!f.hold.Enabled&&!f.retry.Enabled,"history");
                }
                TransferLimits.StartMinute=9*60;TransferLimits.FinishMinute=18*60;
                TransferLimits.ScheduledUpload=2048;TransferLimits.ScheduledDownload=4096;
                using(var f=new TransferSettings())CaptureForm(f,args,"schedule");
                Console.WriteLine("OK transfers UI, grouping, history, ETA and simulated shutdown checks");
                return 0;
            }catch(Exception e){Console.WriteLine(e);return 1;}
        }
    }
}
