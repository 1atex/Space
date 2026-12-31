using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;
namespace SpaceDrive {
    internal sealed partial class Storage {
        // Called synchronously by the shell. Never wait for DAV here.
        public int LinkState(string path){
            if(!Monitor.TryEnter(gate))return 5;
            try {
                Pending p;
                if(stopping)return 0;
                if(!pending.TryGetValue(path,out p))return 1;
                if(p.Problem!=null||p.Cancelling||p.TransferError!=null)return 4;
                if(paused||p.Held)return 3;
                return p.Uploading||p.Finalizing||p.Stream!=null?2:5;
            }finally{Monitor.Exit(gate);}
        }
        // Persist the same id used by v2 before a paused or not-yet-started upload.
        // Never silently fall back to a previously published file at this path.
        public string ReserveLink(string path,out long size){
            size=0;
            lock(gate){
                Check();
                Pending p;
                if(!pending.TryGetValue(path,out p))return "";
                if(p.Legacy||p.Loading||p.Cancelling||p.Rebuilding||p.Problem!=null)
                    throw new InvalidOperationException(Lang.T("Проверьте файл в очереди передач и повторите попытку.", "Check the file in the transfer queue and try again."));
                if(p.Session==null){
                    if(p.Uploading && p.Size<Early)throw new InvalidOperationException(Lang.T("Файл почти готов. Повторите после окончания отправки.", "File almost ready. Try again after the upload finishes."));
                    p.Session=NewSession();
                    try{Mark(p,p.Path,p.Fresh);}
                    catch{p.Session=null;throw;}
                }
                size=p.Ready||p.Size>p.Covered?p.Size:0;
                return p.Session;
            }
        }
    }

    internal static class QuickLink {
        public static string Create(string server,string login,string password,string path,string session,long size){
            AccountApi.Validate(server,login);
            var json=new JavaScriptSerializer{MaxJsonLength=65536,RecursionLimit=8};
            var body=Encoding.UTF8.GetBytes(json.Serialize(new {path=path,session=session,size=size,days=7}));
            var url=new Uri("https://"+server+"/_space/api/quick-link");
            var req=(HttpWebRequest)WebRequest.Create(url);
            req.Proxy=null;req.AllowAutoRedirect=false;
            req.Timeout=req.ReadWriteTimeout=20000;
            req.Method="POST";req.Headers["X-Space"]="1";
            req.ContentType="application/json";req.ContentLength=body.Length;
            Installation.Identify(req,login);
            byte[] raw=Encoding.UTF8.GetBytes(login+":"+password);
            try{req.Headers[HttpRequestHeader.Authorization]="Basic "+Convert.ToBase64String(raw);}
            finally{Array.Clear(raw,0,raw.Length);}
            try{
                using(var output=req.GetRequestStream())output.Write(body,0,body.Length);
                using(var result=(HttpWebResponse)req.GetResponse())
                using(var input=new StreamReader(result.GetResponseStream(),Encoding.UTF8)){
                    if(result.ResponseUri!=url || result.ContentLength>65536)throw new InvalidDataException();
                    char[] data=new char[65537];
                    int n=input.ReadBlock(data,0,data.Length);
                    var reply=json.Deserialize<System.Collections.Generic.Dictionary<string,object>>(new string(data,0,n));
                    var link=reply["url"] as string;
                    if(link==null||!Regex.IsMatch(link,@"\A/space/quick\.html#[a-f0-9]{64}\z"))throw new InvalidDataException();
                    return "https://"+server+link;
                }
            }catch(WebException e){
                using(var r=e.Response as HttpWebResponse){
                    int code=r==null?0:(int)r.StatusCode;
                    if(code==401||code==403)throw new InvalidOperationException(Lang.T("Проверьте права на эту папку и подключение диска.", "Check folder permissions and drive connection."));
                    if(code==404||code==409||code==410)throw new InvalidOperationException(Lang.T("Файл изменился или недоступен. Обновите папку и попробуйте ещё раз.", "File changed or unavailable. Refresh the folder and try again."));
                    throw new IOException(Lang.T("Сервис ссылок недоступен.", "Link service unavailable."));
                }
            }
        }
    }
    internal sealed partial class Dashboard {
        ExplorerBridge bridge;
        bool sharing;
        async void ShareFile(string path){
            if(storage==null||exiting||sharing)return;
            var files=storage;var profile=p;
            sharing=true;
            try {
                string link=await Task.Run(delegate {
                    long size;string id=files.ReserveLink(path,out size);
                    return QuickLink.Create(profile.server,profile.username,Program.Reveal(profile.secret),path,id,size);
                });
                if(exiting||files!=storage)return;
                try{Clipboard.SetDataObject(link,true,5,80);}
                catch{throw new InvalidOperationException(Lang.T("Буфер обмена занят. Откройте раздел «Ссылки» на сайте.", "Clipboard busy. Open Links on the website."));}
                Note(Lang.T("Ссылка скопирована", "Link copied"),Lang.T("На 7 дней для участников с доступом к папке. До конца загрузки виден прогресс.", "Valid for 7 days for people with folder access. They can see upload progress."));
            }catch(Exception e){
                if(!exiting)Note(Lang.T("Не удалось скопировать ссылку", "Could not copy link"),e is InvalidOperationException?e.Message:Lang.T("Проверьте подключение и повторите попытку.", "Check your connection and try again."));
            }finally{sharing=false;}
        }
    }
}
