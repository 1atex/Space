using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Text;
using System.Reflection;
using System.Drawing;
using System.Diagnostics;
using System.Windows.Forms;
using System.Threading;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
[assembly: AssemblyTitle("Veldisk")]
[assembly: AssemblyProduct("Veldisk Drive")]
[assembly: AssemblyVersion("0.26.0.0")]

namespace SpaceDrive {
    internal class Profile {
        public string server { get; set; }
        public string username { get; set; }
        [ScriptIgnore] public string DisplayName { get; private set; }
        public string drive { get; set; }
        public string secret { get; set; }
        public long capacityBytes { get; set; }
        // Never trust a locally cached role. Fetch it from the authenticated endpoint each run.
        [ScriptIgnore] public bool owner { get; set; }
        [ScriptIgnore] public FolderQuota[] folders { get; set; }
        public void Apply(AccountInfo info) {
            DisplayName=String.Equals(info.displayName, username, StringComparison.OrdinalIgnoreCase) ? info.displayName : username;
            owner=info.owner;
            folders=info.folders;
            capacityBytes=info.capacityBytes;
        }
        public void Validate() {
            AccountApi.Validate(server,username);
            if(capacityBytes<=0 || String.IsNullOrWhiteSpace(secret))
                throw new InvalidDataException(Lang.T("Не удалось прочитать сохранённый профиль Veldisk.", "Could not read the saved Veldisk profile."));
            drive=(drive??"").Trim().ToUpperInvariant();
            if(drive!="" && (drive.Length!=1 || drive[0]<'D' || drive[0]>'Z')) throw new InvalidDataException(Lang.T("Буква диска должна быть от D до Z.", "Choose a drive letter from D to Z."));
        }
        public string Cache() {
            using(var sha=SHA256.Create()) return Path.Combine(Program.Root,"cache", BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(server+"\n"+username))).Replace("-","").Substring(0,32));
        }
    }

    internal static class Program {
        internal static readonly string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SpaceDrive");
        internal static readonly string Exe=Path.Combine(Root,"Space.exe");
        internal static readonly string State=Path.Combine(Root,"profile.json");
        internal static readonly string Link=ShortcutPath(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        internal static string ShortcutPath(string programs) {
            var legacy=Path.Combine(programs,"Space.lnk");
            return File.Exists(legacy)?legacy:Path.Combine(programs,"Veldisk.lnk");
        }
        internal static readonly string Driver=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"WinFsp","bin","winfsp-msil.dll");
        internal static readonly JavaScriptSerializer Json=new JavaScriptSerializer();
        internal static bool Quiet;
        internal static bool BrowserRequested;
        internal static EventWaitHandle Signal;
        static string DefaultServer() {return Updater.Official ? "" : Updater.Publisher;}
        internal static string Protect(string password) {
            byte[] data=Encoding.UTF8.GetBytes(password);
            try {return Convert.ToBase64String(ProtectedData.Protect(data,null,DataProtectionScope.CurrentUser));}
            finally {Array.Clear(data,0,data.Length);}
        }
        internal static string Reveal(string secret) {
            byte[] data=ProtectedData.Unprotect(Convert.FromBase64String(secret),null,DataProtectionScope.CurrentUser);
            try {return Encoding.UTF8.GetString(data);}finally {Array.Clear(data,0,data.Length);}
        }
        internal static void Save(Profile p) {
            Directory.CreateDirectory(Root);
            var file=State+".new";
            File.WriteAllText(file,Json.Serialize(p));
            if(File.Exists(State)) File.Replace(file,State,null); else File.Move(file,State);
        }
        internal static void Auto(bool enabled) {
            using(RegistryKey k=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) {
                if(enabled)k.SetValue("SpaceDrive","\""+Exe+"\" --tray"); else k.DeleteValue("SpaceDrive",false);
            }
        }
        internal static bool Automatic() {
            using(RegistryKey k=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                return k!=null && k.GetValue("SpaceDrive")!=null;
        }
        static void InstallShortcut(){
            try {
                Type t=Type.GetTypeFromProgID("WScript.Shell");
                // A one-off COM call should not load the C# dynamic binder into the tray process.
                object shell=Activator.CreateInstance(t),link=null;
                try{
                    link=t.InvokeMember("CreateShortcut",BindingFlags.InvokeMethod,null,shell,new object[]{Link});
                    if(File.Exists(Link)){
                        var target=(string)link.GetType().InvokeMember("TargetPath",BindingFlags.GetProperty,null,link,null);
                        if(!String.Equals(target,Exe,StringComparison.OrdinalIgnoreCase))return;
                    }
                    Action<string,string> set=(name,value)=>link.GetType().InvokeMember(name,BindingFlags.SetProperty,null,link,new object[]{value});
                    set("TargetPath",Exe);set("IconLocation",Exe+",0");set("WorkingDirectory",Root);
                    set("Description",Lang.T("Открыть панель диска Veldisk", "Open Veldisk drive panel"));
                    link.GetType().InvokeMember("Save",BindingFlags.InvokeMethod,null,link,null);
                }finally{
                    if(link!=null)System.Runtime.InteropServices.Marshal.ReleaseComObject(link);
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
                }
            } catch { }
        }
        internal static void InstallDriver(){
            if(File.Exists(Driver))return;
            string file=Path.Combine(Root,"winfsp-2.2.msi");
            Directory.CreateDirectory(Root);
            using(var src=Assembly.GetExecutingAssembly().GetManifestResourceStream("winfsp.msi"))
            using(var dst=new FileStream(file,FileMode.Create,FileAccess.Write,FileShare.None))src.CopyTo(dst);
            using(var sha=SHA256.Create())
            using(var f=File.OpenRead(file))
                if(BitConverter.ToString(sha.ComputeHash(f)).Replace("-","").ToLowerInvariant()!="36ce01f9eedbbe6842b7fb4bedc79d7d4f71983e8aceb6877b46a07b331c7e19")
                    throw new InvalidDataException(Lang.T("Повреждён установщик WinFsp.", "WinFsp installer damaged."));
            var psi=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"msiexec.exe"),"/i \""+file+"\" /qn /norestart"){
                Verb="runas",UseShellExecute=true,WindowStyle=ProcessWindowStyle.Hidden};
            using(var child=Process.Start(psi)){
                child.WaitForExit();
                if(child.ExitCode==3010) throw new Exception(Lang.T("Перезагрузите Windows для завершения установки WinFsp.", "Restart Windows to finish installing WinFsp."));
                if(child.ExitCode!=0 || !File.Exists(Driver))throw new Exception(Lang.T("Установка WinFsp не завершена. Код ", "WinFsp installation incomplete. Code ")+child.ExitCode);
            }
            File.Delete(file);
        }
        internal static void Open(string target) { TryOpen(target); }
        internal static bool TryOpen(string target) {
            try {
                using(Process.Start(new ProcessStartInfo(target){UseShellExecute=true,WindowStyle=ProcessWindowStyle.Normal})){}
                return true;
            }
            catch(Exception e){ MessageBox.Show(e.Message,"Veldisk");return false; }
        }
        [STAThread] static void Main(string[] args) {
            Lang.Load(Root);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
#if APP_ONLY
            if (args.Length <= 1) DesktopApp.Standalone(args.Length == 1 ? args[0] : DefaultServer());
#else
#if DESKTOP_HOST
            if (args.Length == 1 && args[0] == "--desktop-host") { DesktopApp.Child(); return; }
            if (args.Length > 0 && args[0] == "--app") {
                if (args.Length <= 2) DesktopApp.Standalone(args.Length == 2 ? args[1] : DefaultServer());
                return;
            }
#endif
            if(args.Any(a=>a.StartsWith("--guest",StringComparison.OrdinalIgnoreCase))){
                if(args[0].Equals("--guest",StringComparison.OrdinalIgnoreCase) && args.Length<=2){
                    string address=args.Length==2?args[1]:DefaultServer();
                    using(var guest=new GuestSession(address,TryOpen))guest.ShowDialog();
                }
                return;
            }
            if(OverlaySetup.Handle(args))return;
            ServicePointManager.DefaultConnectionLimit=16;
            ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
            Quiet=args.Contains("--tray");
            if(args.Contains("--from-browser")){
                string domain=DefaultServer();
                if(File.Exists(State))try{domain=Json.Deserialize<Profile>(File.ReadAllText(State)).server;}catch{return;}
                if(!BrowserLogin.ValidLink(args,domain))return;
                BrowserRequested=true;
            }
            try{if(Updater.HandleArgs(args))return;}
            catch(Exception e){if(!Quiet)MessageBox.Show(e.Message,"Veldisk");return;}
            bool first;
            using(var mutex=new Mutex(true,@"Local\SpaceDrive-user-panel",out first)) {
                if(!first){if(!Quiet)try{using(var ev=EventWaitHandle.OpenExisting(@"Local\SpaceDrive-open"))ev.Set();}catch{}return;}
                Signal=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\SpaceDrive-open");
                AppDomain.CurrentDomain.AssemblyResolve+=delegate(object sender, ResolveEventArgs ev){
                    if(new AssemblyName(ev.Name).Name=="winfsp-msil" && File.Exists(Driver))return Assembly.LoadFrom(Driver);
                    return null;
                };
                try {
                    if(Updater.Recover())return;
                    bool local=String.Equals(Application.ExecutablePath,Exe,StringComparison.OrdinalIgnoreCase);
                    if(!local && File.Exists(Exe)){
                        Version current=null;
                        try {current=AssemblyName.GetAssemblyName(Exe).Version;}catch(BadImageFormatException){}
                        if(current!=null && current>Assembly.GetExecutingAssembly().GetName().Version)
                            throw new IOException(Lang.T("На компьютере уже установлена более новая версия Veldisk. Откройте её из меню «Пуск».", "A newer Veldisk version is already installed. Open it from the Start menu."));
                    }
                    bool installed=File.Exists(State);
                    if(Updater.Trial && (!installed || !File.Exists(Driver)))return;
                    Profile p=installed ? Json.Deserialize<Profile>(File.ReadAllText(State)) :
                        new Profile {server=DefaultServer(),username="",drive=""};
                    if(installed)p.Validate();
                    bool setup=!installed || !File.Exists(Driver) || args.Contains("--login");
                    if(setup) {
                        bool initialEnglish=Lang.English;
                        for(;;){
                            using(var login=new Welcome(p,installed,false,true)){
                                var result=login.ShowDialog();
                                if(result==DialogResult.Retry)continue;
                                if(result!=DialogResult.OK)return;
                                break;
                            }
                        }
                        p.Validate();
                        Save(p);
                        if(!installed&&Lang.English!=initialEnglish&&!Lang.Save(Root,Lang.English))
                            MessageBox.Show(Lang.T("Не удалось сохранить язык.","Could not save your language."),"Veldisk");
                    }
                    if(!local){
                        string stage=Path.Combine(Root,"setup-"+Guid.NewGuid().ToString("N")+".tmp");
                        try{
                            File.Copy(Application.ExecutablePath,stage,false);
                            if(File.Exists(Exe))File.Replace(stage,Exe,null);else File.Move(stage,Exe);
                        }finally{if(File.Exists(stage))File.Delete(stage);}
                    }
                    if(setup || !File.Exists(Link)) InstallShortcut();
                    BrowserLogin.Register();
                    if(!installed || args.Contains("--install"))Auto(true);
                    try { Run(p,setup); } finally { DesktopApp.Close(); }
                }catch(Exception e){
                    Directory.CreateDirectory(Root);
                    File.WriteAllText(Path.Combine(Root,"startup-error.txt"),DateTime.Now.ToString("s")+" "+e.GetType().Name+" "+e.Message);
                    if(!Quiet)MessageBox.Show(e.Message,"Veldisk",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                }
            }
#endif
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void Run(Profile p,bool open) {using(var ui=new Dashboard(p,open))Application.Run(ui);}
    }
}
