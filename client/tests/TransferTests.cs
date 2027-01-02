using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace SpaceDrive {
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
        static void CaptureForm(Form f,string[] args,string name){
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
                Check(Eta(90,1)=="1 мин 30 с"&&Eta(200,0)=="","ETA");
                using(var f=new Transfers(null,null,null,null,null,null,null)){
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
