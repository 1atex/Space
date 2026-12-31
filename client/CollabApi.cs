using System;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace SpaceDrive {
    internal static class CollabApi {
        sealed class Failure { public string error{get;set;} }
        internal static T Call<T>(Profile p,string op,object data=null,string noticeCursor=null) {
            var request=(HttpWebRequest)WebRequest.Create("https://"+p.server+"/_space/api/"+op);
            request.Proxy=null;request.AllowAutoRedirect=false;
            request.Timeout=request.ReadWriteTimeout=op=="recover-version"?600000:op=="editing"?10000:45000;
            request.Headers["X-Space"]="1";
            if(noticeCursor!=null){
                request.Headers["X-Space-Compact"]="1";
                request.Headers["X-Space-Notice-Cursor"]=noticeCursor;
            }
            request.Headers[HttpRequestHeader.Authorization]="Basic "+Convert.ToBase64String(
                Encoding.UTF8.GetBytes(p.username+":"+Program.Reveal(p.secret)));
            var serializer=data==null?null:Serializer();
            try{
                if(data!=null){
                    var payload=Encoding.UTF8.GetBytes(serializer.Serialize(data));
                    request.Method="POST";request.ContentType="application/json";request.ContentLength=payload.Length;
                    using(var s=request.GetRequestStream())s.Write(payload,0,payload.Length);
                }
                using(var response=(HttpWebResponse)request.GetResponse()){
                    if(response.StatusCode==HttpStatusCode.NoContent&&noticeCursor!=null&&noticeCursor.Length==64)return default(T);
                    if(response.StatusCode!=HttpStatusCode.OK)throw new IOException("Сервер не подтвердил операцию.");
                    return (serializer??Serializer()).Deserialize<T>(Read(response,2<<20));
                }
            }catch(WebException e){
                using(var error=e.Response as HttpWebResponse){
                    if(error==null)throw new IOException("Сервер не ответил. Проверьте подключение.",e);
                    if(error.StatusCode==HttpStatusCode.Unauthorized||error.StatusCode==HttpStatusCode.Forbidden)
                        throw new IOException("Нет доступа к этой операции.");
                    string reason=null;
                    try{reason=(serializer??Serializer()).Deserialize<Failure>(Read(error,4096)).error;}catch(Exception){}
                    throw new IOException(String.IsNullOrEmpty(reason)||reason.Length>250?"Сервер не выполнил запрос. Проверьте версию Space и права.":reason);
                }
            }catch(ArgumentException e){throw new IOException("Неверный ответ сервера.",e);}
        }
        static JavaScriptSerializer Serializer(){return new JavaScriptSerializer{MaxJsonLength=2<<20,RecursionLimit=14};}
        static string Read(WebResponse r,int max){
            using(var s=r.GetResponseStream())using(var bytes=new MemoryStream()){
                var chunk=new byte[r.ContentLength>0&&r.ContentLength<8192?(int)r.ContentLength:8192];int n;
                while((n=s.Read(chunk,0,chunk.Length))>0){
                    if(bytes.Length+n>max)throw new IOException("Слишком большой ответ сервера.");
                    bytes.Write(chunk,0,n);
                }
                return Encoding.UTF8.GetString(bytes.GetBuffer(),0,(int)bytes.Length);
            }
        }
    }
}
