using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace SpaceDrive {
    internal static class SendTests {
        static void Check(bool success,string what){
            if(!success)throw new Exception(what);
        }
        [STAThread] public static void Main(string[] args){
            var p=new Profile{server="demo.invalid",username="test",drive="Z"};
            string dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
            string test=Path.Combine(dir,"Кадры.zip");
            try{
                File.WriteAllText(test,"data");
                var f=SendQueue.Inspect(p,test);
                Check(f.Length==4,"length");
                foreach(var path in new[]{@"\\share\file",@"C:\x\..\other.txt",test+":Zone.Identifier",@"Z:\File.txt","",null})
                    Check(!SendQueue.Local(p,path),"accepted "+path);
                var item=new SendItem{id=new string('a',64),size=35L<<30,name=f.Name,offset=1L<<33,@protected=true};
                var json=new JavaScriptSerializer();
                item=json.Deserialize<SendItem>(json.Serialize(item));
                Check(item.Valid()&&item.@protected&&item.Description().Contains("Пароль"),"metadata");
                Check(item.Link(p)=="https://demo.invalid/space/send.html#"+item.id,"link");
                item.ready=true;Check(!item.Valid(),"premature completion");
                item.offset=item.size;Check(item.Valid(),"complete");
                item.id="../"+item.id;Check(!item.Valid(),"malformed token");
                Application.EnableVisualStyles();
                using(var panel=new SendPanel(null,f)){
                    panel.Opacity=0;panel.Show();panel.PerformLayout();
                    foreach(Control control in panel.Controls)
                        Check(control.Bottom<=panel.ClientSize.Height&&control.Right<=panel.ClientSize.Width,"clipped "+control.Name);
                    if(args.Length>0)using(var bmp=new Bitmap(panel.Width,panel.Height)){
                        panel.DrawToBitmap(bmp,new Rectangle(Point.Empty,bmp.Size));
                        bmp.Save(Path.Combine(args[0],"sender.png"));
                    }
                    panel.Close();
                }
            }finally{File.Delete(test);Directory.Delete(dir);}
            Console.WriteLine("OK Space Drop local source, 35 GiB metadata, validation and sender dialog");
        }
    }
}
