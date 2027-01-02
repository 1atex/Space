using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
namespace SpaceDrive {
    internal static class Installation {
        // A short code only. Never send local status text, paths or exceptions.
        internal static volatile string UpdateState="idle", NextCheck;
        internal static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        static readonly Lazy<string> salt=new Lazy<string>(delegate{
            Directory.CreateDirectory(Program.Root);
            string file=Path.Combine(Program.Root,"installation.id");
            if(File.Exists(file)){
                string id=File.ReadAllText(file);Guid valid;
                if(Guid.TryParseExact(id,"N",out valid))return id;
            }
            string value=Guid.NewGuid().ToString("N");
            File.WriteAllText(file,value);
            return value;
        });
        // Keep only one immutable identity tuple. A concurrent old connection
        // may replace the cache but cannot reuse a different account's ID.
        sealed class DeviceIdentity {
            internal string Install,Authority,Username,Value;
        }
        static volatile DeviceIdentity recent;
        internal static string Device(string install,string authority,string username){
            var value=recent;
            if(value!=null && value.Install==install && value.Username==username &&
                String.Equals(value.Authority,authority,StringComparison.OrdinalIgnoreCase))return value.Value;
            string key=install+"\n"+authority.ToLowerInvariant()+"\n"+username;
            using(var hash=SHA256.Create()){
                byte[] digest=hash.ComputeHash(Encoding.UTF8.GetBytes(key));
                value=new DeviceIdentity{Install=install,Authority=authority,Username=username,Value=BitConverter.ToString(digest,0,16).Replace("-","").ToLowerInvariant()};
                recent=value;
                return value.Value;
            }
        }
        static readonly string Agent="SpaceDrive/"+Version;
        internal static void Identify(HttpWebRequest req,string username){
            req.UserAgent=Agent;
            req.Headers["X-Space-Version"]=Version;
            req.Headers["X-Space-Language"]=Lang.English?"en":"ru";
            // A login probe may run while the old drive is still mounted.
            string host=req.RequestUri.Authority, channel=Updater.Channel(host);
            req.Headers["X-Space-Update-Channel"]=channel;
            string state=channel=="manual"?"manual":UpdateState;
            req.Headers["X-Space-Update-State"]=state;
            if(channel!="manual"){
                string latest=Updater.LastVerifiedVersion, next=NextCheck;
                if(latest!=null)req.Headers["X-Space-Update-Version"]=latest;
                if(next!=null&&(state=="idle"||state=="wave"||state=="failed"))req.Headers["X-Space-Update-Next"]=next;
                if(String.Equals(host,Updater.Publisher,StringComparison.OrdinalIgnoreCase)&&Updater.RolledBack.Value!=null)
                    req.Headers["X-Space-Update-Rejected"]=Updater.RolledBack.Value;
            }
            try{
                // Separate opaque IDs per site and login. No Windows account or hardware identifiers.
                req.Headers["X-Space-Device"]=Device(salt.Value,req.RequestUri.Authority,username);
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}
