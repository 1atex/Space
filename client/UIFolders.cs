using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed class FolderChooser:Surface {
        internal string Chosen;
        static int VisibleHeight(FolderQuota[] folders){return 39*Math.Max(1,Math.Min(5,folders.Length));}
        internal FolderChooser(FolderQuota[] folders,WorkspaceView view,Func<string,bool> mutedFolder,Action<string,bool> mute):base(301+VisibleHeight(folders)){
            bool settings=mute!=null;
            Text=settings?Lang.T("Уведомления · Veldisk", "Alerts · Veldisk"):Lang.T("Пригласить в папку · Veldisk", "Invite to folder · Veldisk");
            LabelAt(settings?Lang.T("Уведомления по папкам", "Folder alerts"):Lang.T("Куда пригласить?", "Which folder?"),24,107,407,38,16,true);
            LabelAt(settings?Lang.T("Отметьте папки, для которых нужны уведомления Windows. События останутся в панели Veldisk.", "Select folders for Windows notifications. Events will remain in the Veldisk panel."):
                Lang.T("Выберите папку. Настроить права и скопировать приглашение можно на следующем шаге в браузере.", "Choose a folder. Set permissions and copy your invite in the browser in the next step."),26,146,396,47);
            string[] keys=folders.Select(f=>"/"+f.name).ToArray();
            var caption=settings?Lang.T("Папки с уведомлениями", "Folders with alerts"):Lang.T("Папка для приглашения", "Invitation folder");
            int height=VisibleHeight(folders);
            var box=Choices(caption,new Rectangle(26,209,396,height+18),39,settings);
            box.HorizontalScrollbar=true;
            foreach(string k in keys){
                string name=(view==null?k:view.Show(k)).TrimStart('/').Replace('/','\\');
                int index=box.Items.Add(name);
                if(settings&&!mutedFolder(k))box.SetSelected(index,true);
            }
            if(!settings&&keys.Length>0)box.SelectedIndex=0;
            var cancel=Btn(Lang.T("Отмена", "Cancel"),26,233+height,160);
            cancel.DialogResult=DialogResult.Cancel;CancelButton=cancel;
            var submit=Btn(settings?Lang.T("Сохранить", "Save"):Lang.T("Продолжить", "Continue"),197,233+height,225,true);
            submit.Enabled=keys.Length!=0;AcceptButton=submit;
            submit.Click+=delegate{
                try{
                    if(settings){
                        for(int i=0;i<keys.Length;i++){
                            bool disabled=!box.GetSelected(i);
                            if(mutedFolder(keys[i])!=disabled)mute(keys[i],disabled);
                        }
                    }else if(box.SelectedIndex>=0)Chosen=keys[box.SelectedIndex];else return;
                    DialogResult=DialogResult.OK;Close();
                }catch(Exception e){MessageBox.Show(this,e.Message,"Veldisk");}
            };
            if(!settings)box.DoubleClick+=delegate{submit.PerformClick();};
        }
    }
}
