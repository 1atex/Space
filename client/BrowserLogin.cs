using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace SpaceDrive {
    internal static class BrowserLogin {
        const string Prefix="space.device.v1.";
        internal static bool IsDevice(Profile p){
            if(p==null||String.IsNullOrEmpty(p.secret))return false;
            try{return Program.Reveal(p.secret).StartsWith(Prefix,StringComparison.Ordinal);}
            catch{return true;}
        }
        internal static void Register(){
            try {
                using(var root=Registry.CurrentUser.CreateSubKey(@"Software\Classes\space-drive")){
                    root.SetValue("","URL:Veldisk Drive");
                    root.SetValue("URL Protocol","");
                    using(var key=root.CreateSubKey(@"shell\open\command"))
                        key.SetValue("","\""+Program.Exe+"\" --from-browser \"%1\"");
                }
            }catch(UnauthorizedAccessException){}catch(IOException){}catch(System.Security.SecurityException){}
        }
        internal static bool ValidLink(string[] args,string domain){
            if(args.Length!=2||args[0]!="--from-browser"||String.IsNullOrEmpty(domain))return false;
            return String.Equals(args[1],"space-drive://connect/"+domain,StringComparison.OrdinalIgnoreCase);
        }
        private sealed class Reply{
            public string id{get;set;} public string proof{get;set;} public string code{get;set;}
            public bool waiting{get;set;} public string username{get;set;} public string credential{get;set;}
        }
        private static async Task<Reply> Ask(string server,string op,object data,CancellationToken cancel){
            var j=new JavaScriptSerializer{MaxJsonLength=8192,RecursionLimit=6};
            var request=(HttpWebRequest)WebRequest.Create("https://"+server+"/_space/api/device-"+op);
            request.Method="POST";request.ContentType="application/json";request.Headers["X-Space"]="1";
            request.Proxy=null;request.AllowAutoRedirect=false;
            byte[] body=Encoding.UTF8.GetBytes(j.Serialize(data));request.ContentLength=body.Length;
            using(var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel)){
                limit.CancelAfter(12000);
                using(limit.Token.Register(request.Abort)){
                    try{
                        using(var dst=await request.GetRequestStreamAsync())await dst.WriteAsync(body,0,body.Length,cancel);
                        using(var response=(HttpWebResponse)await request.GetResponseAsync())
                        using(var src=new StreamReader(response.GetResponseStream(),Encoding.UTF8)){
                            if(response.StatusCode!=HttpStatusCode.OK||response.ContentLength>8192)throw new IOException(Lang.T("Сервер не подтвердил подключение.", "The server did not confirm the connection."));
                            char[] chars=new char[8193];
                            int n=await src.ReadBlockAsync(chars,0,chars.Length);
                            if(n>8192)throw new InvalidDataException();
                            return j.Deserialize<Reply>(new string(chars,0,n));
                        }
                    }catch(WebException ex){
                        if(ex.Response!=null)ex.Response.Close();
                        cancel.ThrowIfCancellationRequested();
                        throw new IOException(Lang.T("Не удалось подключиться. Проверьте сеть и повторите вход.", "Could not connect. Check the network and sign in again."));
                    }
                }
            }
        }
        internal static async Task<AccountInfo> Connect(Profile p,string server,CancellationToken cancel,Action<string> code){
            AccountApi.Validate(server,"user");
            var start=await Ask(server,"start",new {},cancel);
            if(start==null||start.id==null||start.proof==null||start.code==null||
                !System.Text.RegularExpressions.Regex.IsMatch(start.id,@"\A[a-f0-9]{64}\z")||
                !System.Text.RegularExpressions.Regex.IsMatch(start.code,@"\A[0-9]{6}\z"))throw new InvalidDataException();
            cancel.ThrowIfCancellationRequested();
            code(start.code);
            Program.Open("https://"+server+"/space/connect.html"+Lang.WebQuery+"#"+start.id);
            var end=DateTime.UtcNow.AddMinutes(5);
            while(DateTime.UtcNow<end){
                await Task.Delay(1700,cancel);
                var result=await Ask(server,"poll",new {id=start.id,proof=start.proof},cancel);
                if(result.waiting)continue;
                if(String.IsNullOrWhiteSpace(result.username)||String.IsNullOrEmpty(result.credential)||
                   !result.credential.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException();
                if(!String.IsNullOrEmpty(p.username)&&result.username!=p.username)
                    throw new IOException(Lang.T("В браузере выполнен вход под другим логином. Выберите ", "A different account is signed in to the browser. Choose ")+p.username+".");
                var account=await Task.Run(delegate{
                    var profile=AccountApi.Fetch(server,result.username,result.credential,false);
                    new Dav(server,result.username,result.credential).List("/");
                    return profile;
                },cancel);
                cancel.ThrowIfCancellationRequested();
                p.server=server;p.username=result.username;p.secret=Program.Protect(result.credential);
                return account;
            }
            throw new IOException(Lang.T("Время подключения истекло. Повторите вход.", "Connection timed out. Sign in again."));
        }
    }
}
