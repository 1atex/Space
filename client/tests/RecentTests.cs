using System;
using System.IO;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;

namespace SpaceDrive {
    internal sealed partial class DrivePanel {
        static void Check(bool success,string what){
            if(!success)throw new Exception(what);
        }
        static void BuffersTest(){
            var pool=new SpaceFs.IoPool();
            uint[] sizes={4096,16384,65536,1048576};
            var leased=new HashSet<byte[]>();
            Parallel.For(0,2000,i=>{
                uint count=sizes[i%sizes.Length];
                var b=pool.Rent(count);
                lock(leased)Check(leased.Add(b),"buffer shared during use");
                Check(b.Length==Math.Min(count,131072u),"buffer too small");
                b[0]=(byte)i;b[b.Length-1]=(byte)(i+1);
                if(i%53==0)pool.Trim();
                Thread.Yield();
                Check(b[0]==(byte)i&&b[b.Length-1]==(byte)(i+1),"crossed writes");
                lock(leased)leased.Remove(b);
                pool.Return(b);
            });
            pool.Trim();
            var burst=Enumerable.Range(0,32).Select(i=>pool.Rent(sizes[i%sizes.Length])).ToList();
            foreach(var b in burst)pool.Return(b);
            var held=Enumerable.Range(0,32).Select(i=>pool.Rent(sizes[i%sizes.Length])).ToArray();
            Check(held.Distinct().Count()==32,"duplicate rentals");
            Check(held.Where(burst.Contains).Sum(b=>b.Length)==424*1024,"pool retention");
            foreach(var b in held)pool.Return(b);
            pool.Trim();
            Check(!held.Contains(pool.Rent(1))&&!held.Contains(pool.Rent(131072)),"pool not released");
            Console.WriteLine("OK 2000 concurrent rentals, burst retains 424 KiB, idle trim");
        }
        static void CheckCenter(Rectangle area,Rectangle panel){
            Check(area.Contains(panel),"panel outside work area");
            Check(Math.Abs((panel.Left-area.Left)-(area.Right-panel.Right))<=1 &&
                Math.Abs((panel.Top-area.Top)-(area.Bottom-panel.Bottom))<=1,"panel not centered");
        }
        void Snapshot(string directory,string name){
            CheckCenter(work,Bounds);
            if(String.IsNullOrEmpty(directory))return;
            using(var bmp=new Bitmap(Width,Height)){
                DrawToBitmap(bmp,new Rectangle(Point.Empty,bmp.Size));
                bmp.Save(Path.Combine(directory,name+".png"));
            }
        }
        private void RunTests(string output){
            CheckCenter(work,Bounds);
            var leftScreen=new Rectangle(-1920,-137,1871,1041);
            CheckCenter(leftScreen,CenteredBounds(leftScreen,W,Body));
            var small=new Rectangle(1440,48,360,400);
            var clipped=CenteredBounds(small,W,H);
            CheckCenter(small,clipped);
            Check(clipped.Size==new Size(340,380),"panel must fit above taskbar");
            var view=new WorkspaceView(profile.folders,false);
            var now=DateTimeOffset.UtcNow;
            using(var disk=new DiskSearch(profile,view,delegate{})){
                disk.Opacity=0;disk.Show();disk.PerformLayout();
                disk.Controls.OfType<TextBox>().First().Text="Май";
                disk.AddPage(new DiskSearch.Reply{items=new[]{
                    new DiskSearch.Hit{path="/Общая/Май 2026",dir=true},
                    new DiskSearch.Hit{path="/Работа · Готовое/Камера/Майский день.mov",size=5379111241L},
                    new DiskSearch.Hit{path="/Общая/Выезды/май.mp4",size=8724152L},
                    new DiskSearch.Hit{path="/Общая/Майский проект.psd",size=175112192L},
                    new DiskSearch.Hit{path="/Скрыто/Май 2026"},
                    new DiskSearch.Hit{path="/Общая/Майский проект.psd"}}});
                Check(disk.Controls.OfType<ListBox>().Single().Items.Count==4,"search scope and duplicate");
                if(!String.IsNullOrEmpty(output))using(var bmp=new Bitmap(disk.ClientSize.Width,disk.ClientSize.Height)){
                    using(var all=new Bitmap(disk.Width,disk.Height)){
                        disk.DrawToBitmap(all,new Rectangle(Point.Empty,all.Size));
                        using(var g=Graphics.FromImage(bmp))g.DrawImageUnscaled(all,disk.Left-disk.PointToScreen(Point.Empty).X,disk.Top-disk.PointToScreen(Point.Empty).Y);
                    }
                    bmp.Save(Path.Combine(output,"search.png"));
                }
                disk.Close();
            }
            var files=new[]{"Монтаж/Съёмка 12.mov","Исходники","Первый проект/Сцена 2.psd","Финал/Демо.zip","Кадры/Маяк.jpg","Аудио/Ветер.wav","Обложка.png","Финал/Титры.srt","Бриф.docx"};
            var users=new[]{"nikita","sasha","artem","ivan"};
            var items=files.Select((s,i)=>new ActivityEntry{Path="/Общая/"+s,At=now.AddMinutes(-11*i).ToUnixTimeMilliseconds(),
                User=users[i%4],Action=i==0?"upload":i==1?"mkdir":i==2?"replace":"create",Done=43,Total=100}).ToArray();
            items[7].User="artem";
            items[2].Action="edit";
            UpdateLink.Enabled=true;
            var move=new ActivityEntry{Path="/Общая/old",To="/Работа · Готовое/Съёмка.mov",Action="move",User="anna"};
            Check(move.LocalTarget("D",view)==@"D:\Работа\Готовое\Съёмка.mov","virtual folder mapping");
            Check(move.Matches("работа/готовое",view)&&move.Matches("ANNA",view),"search");
            var snap=new ActivitySnapshot{Items=items,Active=new ActivityEntry[0],Online=users,Policy=new string('a',64),Cursor=new string('b',64)};
            snap.Prepare();Check(snap.Display.Length==9,"legacy feed");
            snap.Editing=new[]{move};snap.Prepare();Check(snap.Display[0]==move,"editor missing");
            foreach(string path in new[]{"/Общая/../file","/Общая/c:foo","/Скрытая/a","/Общая/a\\b","//host/file","/Общая/foo\".lnk"}){
                move.To=path;
                Check(move.LocalTarget("D",view)==null,"invalid navigation");
            }
            Render(true,false,false,43L<<30,"Отправка archive.zip · 74% · 12,4 МиБ/с",74,false,"1,3 МиБ/с",items,users,view,null);
            Snapshot(output,"panel");
            int activeHeight=Height;
            Render(false,false,false,0,"Disconnected",-1,false,"",null,null,null,null);
            Check(!Explorer.Enabled&&OpenApp.Enabled,"app is independent of drive mount");
            Render(true,false,false,0,Lang.T("Подключено","Connected"),-1,false,"",null,new[]{"ivan"},view,null);
            Check(Height<activeHeight && !UpdateLink.Visible && !queue.Expanded,"idle panel");
            Check(ClientSize.Height==(int)Math.Round(Body*PanelScale),"unexpected space below empty feed");
            Check(!queue.AccessibleDescription.Contains("↓"),"zero speed shown");
            var schedule=new UpdateSchedule();
            schedule.Complete(DateTime.UtcNow,true);
            Render(true,false,false,0,Lang.T("Подключено","Connected"),-1,false,"",null,new[]{"ivan"},view,schedule.IdleLabel());
            Check(UpdateLink.Visible&&UpdateLink.Text.Contains(Installation.Version),"idle update control");
            Check(TextRenderer.MeasureText(UpdateLink.Text,UpdateLink.Font).Width<=UpdateLink.Width,"update status fits");
            Snapshot(output,"empty");
            ShowRecent();Check(noMatch.Visible,"no activity");HideRecent();
            Render(true,false,false,0,"Upload failed",-1,true,"",null,new[]{"ivan"},view,"Update failed");
            Check(UpdateLink.Visible&&queue.Expanded,"errors must remain visible");
            Snapshot(output,"error");
            Render(true,false,false,43L<<30,"Отправка archive.zip · 74% · 12,4 МиБ/с",74,false,"1,3 МиБ/с",items,users,view,null);
            ShowRecent();PerformLayout();
            Check(next.Enabled&&!prev.Enabled&&results[0].Entry==items[0],"initial page");
            Snapshot(output,"recent");
            next.PerformClick();
            Check(!next.Enabled&&prev.Enabled&&results[1].Entry==items[8]&&!results[2].Visible,"second page");
            find.Text="ФИНАЛ";
            Check(filtered.Length==2&&offset==0,"filename filter");
            others.PerformClick();
            Check(filtered.Length==1&&results[0].Entry==items[7],"other users filter");
            find.Text="ivan";
            Check(filtered.Length==0&&noMatch.Visible,"no results");
            find.Text="SASHA";
            Check(filtered.Length==2,"user filter");
            Render(true,false,true,0,"",-1,false,"",items,users,view,"");
            Check(noMatch.Visible&&results.All(r=>!r.Visible),"offline clear");
            HideRecent();Check(!CreateFolder.Enabled&&!OpenApp.Enabled&&OfflineButton.Enabled,"offline buttons");
            Render(true,false,false,0,"",-1,false,"",items,users,view,"");
            ShowRecent();Check(filtered.Length==2&&results[0].Visible,"return to search");
            HideRecent();Check(rows[0].Visible&&CreateFolder.Enabled&&OpenApp.Enabled,"return to home");
            CheckCenter(work,Bounds);
            Console.WriteLine("OK centered tray panel on open, transfer, idle, error, activity and return");
            Console.WriteLine("OK live activity, search, pagination, membership and offline state");
        }
        [STAThread] public static void Main(string[] args){
            BuffersTest();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var p=new Profile{server="drive.example.org",username="ivan",capacityBytes=140L<<30,drive="D",
                folders=new[]{new FolderQuota{name="Общая"},new FolderQuota{name="Работа · Готовое",workspaceId="test",workspaceName="Работа",kind="ready"}}};
            using(var form=new DrivePanel(p)){
                form.Opacity=0;form.Show();form.PerformLayout();
                form.RunTests(args.Length==1?args[0]:null);form.Close();
            }
        }
    }
}
