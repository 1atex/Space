using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed partial class Dashboard
    {
        private Dashboard(bool owner)
        {
            p=new Profile{server="demo.invalid",username="sample",drive="D",owner=owner};
        }

        internal static TrayEntry MenuFixture(bool owner)
        {
            var commands=new Dashboard(owner).TrayCommands(true);
            return commands;
        }
    }

    internal sealed partial class TrayMenu
    {
        static void Check(bool value,string label)
        {
            if (!value) throw new Exception(label);
        }

        void CaptureMenu(string[] args,string label)
        {
            if(args.Length==0)return;
            using(var bmp=new Bitmap(Width,Height)){
                DrawToBitmap(bmp,new Rectangle(Point.Empty,Size));
                bmp.Save(Path.Combine(args[0],label+(Lang.English?"-en":"")+".png"));
            }
        }

        internal static void Verify(string[] args)
        {
            var screen=new Rectangle(-1280,0,1280,720);
            var extent=new Size(342,464);
            foreach(Point pt in new[]{new Point(-1,719),new Point(-1280,0),new Point(-510,510)})
                Check(screen.Contains(new Rectangle(Placement(screen,pt,null,extent,8),extent)),"menu offscreen");
            Rectangle panel=new Rectangle(-840,220,398,390);
            Check(!panel.IntersectsWith(new Rectangle(Placement(screen,panel.Location,panel,extent,8),extent)),"panel overlap");
            var user=Dashboard.MenuFixture(false);
            Check(!user.Find("Time Machine").Any(),"owner entry");
            var owner=Dashboard.MenuFixture(true);
            Check(owner.Children.Count<=12 && owner.Find("Time Machine").Count()==1,"bounded owner menu");
            foreach(var key in new[]{"AutoSwarm","Veldisk Drop","Veldisk Delivery","English","Русский","Language",
                Lang.T("Проверить обновления","Check for updates"),Lang.T("Подключать при входе","Connect at sign-in"),
                Lang.T("Пароли","Passwords")})
                Check(owner.Find(key).Any(),key);
            foreach(var item in owner.Find(""))item.Enabled=true;
            bool ran=false;
            var settings=owner.Children.Single(i=>i.Glyph=="settings");

            using(var f=new TrayMenu(owner,Point.Empty,null)){
                f.Opacity=0;
                f.Show();
                f.PerformLayout();
                Check(f.list.Items.Count==owner.Children.Count-2,"short home");
                f.CaptureMenu(args,"menu");
                f.Pick(settings);
                Check(f.pages.Count==1 && f.back.Visible,"section");
                f.CaptureMenu(args,"settings");
                settings.Add("Fixture command","folder",delegate{ran=true;});
                f.search.Text=Lang.T("копии","backups");
                Check(f.list.Items.Cast<TrayEntry>().Any(i=>i.Label=="Time Machine"),"alias");
                f.search.Text="AutoSwarm";
                Check(f.list.Items.Count==1,"search across sections");
                var message=new Message();
                f.ProcessCmdKey(ref message, Keys.Escape);
                Check(f.search.Text=="" && f.pages.Count==1,"clear query");
                f.Back();
                Check(f.pages.Count==0 && !f.back.Visible,"home");
                f.search.Text="Fixture command";
                f.Pick((TrayEntry)f.list.SelectedItem);
                Check(ran&&f.IsDisposed,"invoke and release");
            }
        }
    }

    internal static class TrayMenuTests
    {
        [STAThread] public static int Main(string[] args){
            try{
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                TrayMenu.Verify(args);
                Lang.SwitchForSession();
                TrayMenu.Verify(args);
                Console.WriteLine("OK RU/EN tray actions, section navigation, search, roles, placement and disposal");
                return 0;
            }catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
    }
}
