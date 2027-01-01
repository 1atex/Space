using System;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SpaceDrive {
    // Only the six fixed identifiers are machine-wide. COM servers belong to
    // the current user, using the same scoped lifetime as the Explorer menu.
    internal static class OverlaySetup {
        const string Path=@"Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\SpaceDrive.Status.";
        const string Enable="--enable-space-badges",Disable="--disable-space-badges";
        internal static string Id(int i){return "{A6BFA1B"+i+"-E9D2-44C7-B063-320B94E94134}";}
        internal static string Server(int i){return @"Software\Classes\CLSID\"+Id(i)+@"\InprocServer32";}
        internal static void Choose(){
            var choice=MessageBox.Show(Lang.T("Показывать состояние на значках файлов?\n\nДа — включить. Нет — убрать значки Veldisk. Для изменения списка обработчиков на этом компьютере Windows запросит подтверждение.\n\nЧисло значков в Проводнике ограничено. Состояние также видно в меню Veldisk.", "Show file status icons?\n\nChoose Yes to enable or No to remove Veldisk icons. Windows will ask for confirmation to update icon handlers on this PC.\n\nExplorer limits how many icons can appear. You can also check status in the Veldisk menu."),Lang.T("Значки Проводника", "Explorer icons"),MessageBoxButtons.YesNoCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button3);
            if(choice==DialogResult.Cancel)return;
            try{Process.Start(new ProcessStartInfo(Application.ExecutablePath,choice==DialogResult.Yes?Enable:Disable){UseShellExecute=true,Verb="runas"});}
            catch(Exception){MessageBox.Show(Lang.T("Изменения не применены.", "Changes were not applied."),"Veldisk");}
        }
        internal static bool Handle(string[] args){
            if(args.Length!=1||(args[0]!=Enable&&args[0]!=Disable))return false;
            try{
                if(!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))throw new UnauthorizedAccessException();
                using(var root=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64)){
                    for(int i=1;i<=6;i++){
                        using(var key=root.OpenSubKey(Path+i)){
                            if(key!=null&&(!String.Equals(key.GetValue("") as string,Id(i),StringComparison.OrdinalIgnoreCase)||key.SubKeyCount!=0||key.ValueCount!=1))
                                throw new InvalidOperationException();
                        }
                    }
                    for(int i=1;i<=6;i++){
                        if(args[0]==Enable){using(var key=root.CreateSubKey(Path+i))key.SetValue("",Id(i));}
                        else root.DeleteSubKey(Path+i,false);
                    }
                }
                MessageBox.Show(Lang.T("Настройки сохранены. Чтобы применить их, выйдите из учётной записи Windows и войдите снова.", "Settings saved. Sign out of Windows and sign in again to apply them."),"Veldisk");
            }catch(Exception){MessageBox.Show(Lang.T("Не удалось изменить список значков Проводника. Проверьте права администратора и настройки Windows.", "Could not update Explorer icons. Check administrator permissions and Windows settings."),"Veldisk");}
            return true;
        }
    }
}
