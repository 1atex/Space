using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SpaceDrive {
    internal static class Backdrop {
        const int ImmersiveDarkMode=20, CornerPreference=33, SystemBackdropType=38;
        const int Round=2, None=1, MainWindow=2;

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd,int attribute,ref int value,int size);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("uxtheme.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern int SetWindowTheme(IntPtr hwnd,string app,string classes);

        internal static void Attach(Form form){
            var version=Environment.OSVersion.Version;
            if(version.Major<10||version.Build<19041)return;
            form.HandleCreated+=StyleFrame;
            form.SystemColorsChanged+=StyleFrame;
            if(form.IsHandleCreated)StyleFrame(form,EventArgs.Empty);
            form.ControlAdded+=delegate(object sender,ControlEventArgs e){WatchList(e.Control);};
            foreach(Control item in form.Controls)WatchList(item);
        }

        static void Set(IntPtr hwnd,int attribute,int value){
            DwmSetWindowAttribute(hwnd,attribute,ref value,sizeof(int));
        }

        static void StyleFrame(object sender,EventArgs e){
            var form=(Form)sender;
            if(!form.IsHandleCreated)return;
            bool dark=!SystemInformation.HighContrast;
            int build=Environment.OSVersion.Version.Build;
            try {
                Set(form.Handle,ImmersiveDarkMode,dark?1:0);
                if(build>=22000)Set(form.Handle,CornerPreference,dark?Round:0);
                // Only expose Mica in the native frame. WinForms paints an opaque GDI client.
                if(build>=22621&&form.FormBorderStyle!=FormBorderStyle.None)
                    Set(form.Handle,SystemBackdropType,dark?MainWindow:None);
            } catch(DllNotFoundException){} catch(EntryPointNotFoundException){}
        }

        static void WatchList(Control item){
            var list=item as ListBox;
            if(list==null||list.DrawMode==DrawMode.Normal)return;
            list.HandleCreated+=StyleList;
            list.SystemColorsChanged+=StyleList;
            if(list.IsHandleCreated)StyleList(list,EventArgs.Empty);
        }

        static void StyleList(object sender,EventArgs e){
            var list=(ListBox)sender;
            if(!list.IsHandleCreated)return;
            try {
                SetWindowTheme(list.Handle,SystemInformation.HighContrast?null:"DarkMode_Explorer",null);
            } catch(DllNotFoundException){} catch(EntryPointNotFoundException){}
        }
    }
}
