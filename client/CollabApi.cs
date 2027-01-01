using System;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace SpaceDrive {
    internal static class CollabApi {
        sealed class Failure { public string error{get;set;} }
        internal static T Call<T>(Profile p,string op,object data=null,string noticeCursor=null,long readyAfter=-1) {
            var request=(HttpWebRequest)WebRequest.Create("https://"+p.server+"/_space/api/"+op);
            request.Proxy=null;request.AllowAutoRedirect=false;
            request.Timeout=request.ReadWriteTimeout=op=="recover-version"||op=="ready-folder"?600000:op=="editing"?10000:45000;
            request.Headers["X-Space"]="1";
            request.Headers["X-Space-Language"]=Lang.English?"en":"ru";
            if(noticeCursor!=null){
                request.Headers["X-Space-Compact"]="1";
                request.Headers["X-Space-Notice-Cursor"]=noticeCursor;
                if(readyAfter>=0){
                    var after=readyAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    request.Headers["X-Space-Ready-After"]=after;
                    request.Headers["X-Space-File-After"]=after;
                }
            }
            request.Headers[HttpRequestHeader.Authorization]="Basic "+Convert.ToBase64String(
                Encoding.UTF8.GetBytes(p.username+":"+Program.Reveal(p.secret)));
            var serializer=data==null?null:Serializer();
            try{
                if(data!=null){
                    var payload=op=="ready-folder" ? (byte[])data : Encoding.UTF8.GetBytes(serializer.Serialize(data));
                    if(op=="ready-folder")request.AllowWriteStreamBuffering=false;
                    request.Method="POST";request.ContentType="application/json";request.ContentLength=payload.Length;
                    using(var s=request.GetRequestStream())s.Write(payload,0,payload.Length);
                }
                using(var response=(HttpWebResponse)request.GetResponse()){
                    if(response.StatusCode==HttpStatusCode.NoContent&&noticeCursor!=null&&noticeCursor.Length==64)return default(T);
                    if(response.StatusCode!=HttpStatusCode.OK)throw new IOException(Lang.T("Сервер не подтвердил операцию.", "The server did not confirm the operation."));
                    return (serializer??Serializer()).Deserialize<T>(Read(response,2<<20));
                }
            }catch(WebException e){
                using(var error=e.Response as HttpWebResponse){
                    if(error==null)throw new IOException(Lang.T("Сервер не ответил. Проверьте подключение.", "No response from the server. Check your connection."),e);
                    if(error.StatusCode==HttpStatusCode.Gone && (op=="send/resume"||op=="send/revoke"))
                        throw new SendGoneException();
                    if(error.StatusCode==HttpStatusCode.Unauthorized||error.StatusCode==HttpStatusCode.Forbidden)
                        throw new IOException(Lang.T("Нет доступа к этой операции.", "You don't have permission to do that."));
                    string reason=null;
                    try{reason=(serializer??Serializer()).Deserialize<Failure>(Read(error,4096)).error;}catch(Exception){}
                    if(op=="ready-folder")throw new ReadyFailure(String.IsNullOrEmpty(reason)||reason.Length>1024?
                        Lang.T("Проверьте доступ и версию сервера.","Check permissions and server version."):reason,(int)error.StatusCode);
                    throw new IOException(String.IsNullOrEmpty(reason)||reason.Length>250?Lang.T("Сервер не выполнил запрос. Проверьте версию Veldisk и права.", "Request failed. Check your Veldisk version and permissions."):reason);
                }
            }catch(ArgumentException e){throw new IOException(Lang.T("Неверный ответ сервера.", "Invalid server response."),e);}
        }
        static JavaScriptSerializer Serializer(){return new JavaScriptSerializer{MaxJsonLength=2<<20,RecursionLimit=14};}
        static string Read(WebResponse r,int max){
            using(var s=r.GetResponseStream())using(var bytes=new MemoryStream()){
                var chunk=new byte[r.ContentLength>0&&r.ContentLength<8192?(int)r.ContentLength:8192];int n;
                while((n=s.Read(chunk,0,chunk.Length))>0){
                    if(bytes.Length+n>max)throw new IOException(Lang.T("Слишком большой ответ сервера.", "Server response too large."));
                    bytes.Write(chunk,0,n);
                }
                return Encoding.UTF8.GetString(bytes.GetBuffer(),0,(int)bytes.Length);
            }
        }
    }
}
