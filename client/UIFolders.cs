using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed class FolderChooser:Surface {
        internal string Chosen;
        internal FolderChooser(FolderQuota[] folders,WorkspaceView view,Func<string,bool> mutedFolder,Action<string,bool> mute):base(496){
            bool settings=mute!=null;
            Text=settings?Lang.T("Уведомления · Space", "Alerts · Space"):Lang.T("Пригласить в папку · Space", "Invite to folder · Space");
            LabelAt(settings?Lang.T("Уведомления по папкам", "Folder alerts"):Lang.T("Куда пригласить?", "Which folder?"),24,107,407,38,16,true);
            LabelAt(settings?Lang.T("Отметьте папки, для которых нужны уведомления Windows. События останутся в панели Space.", "Select folders for Windows notifications. Events will remain in the Space panel."):
                Lang.T("Выберите папку. Настроить права и скопировать приглашение можно на следующем шаге в браузере.", "Choose a folder. Set permissions and copy your invite in the browser in the next step."),26,146,396,47);
            string[] keys=folders.Select(f=>"/"+f.name).ToArray();
            ListBox box=settings?new CheckedListBox{CheckOnClick=true}:new ListBox();
            box.BackColor=secondary;box.ForeColor=ink;
            box.SetBounds(26,209,396,195);box.HorizontalScrollbar=true;
            box.AccessibleName=settings?Lang.T("Папки с уведомлениями", "Folders with alerts"):Lang.T("Папка для приглашения", "Invitation folder");
            box.IntegralHeight=false;box.BorderStyle=BorderStyle.FixedSingle;box.Font=Type(11);
            foreach(string k in keys){
                string name=(view==null?k:view.Show(k)).TrimStart('/').Replace('/','\\');
                if(settings)((CheckedListBox)box).Items.Add(name,!mutedFolder(k));
                else box.Items.Add(name);
            }
            Controls.Add(box);
            if(keys.Length>0)box.SelectedIndex=0;
            var cancel=Btn(Lang.T("Отмена", "Cancel"),26,428,160);
            cancel.DialogResult=DialogResult.Cancel;CancelButton=cancel;
            var submit=Btn(settings?Lang.T("Сохранить", "Save"):Lang.T("Продолжить", "Resume"),197,428,225,true);
            submit.Enabled=keys.Length!=0;AcceptButton=submit;
            submit.Click+=delegate{
                try{
                    if(settings){
                        for(int i=0;i<keys.Length;i++){
                            bool disabled=!((CheckedListBox)box).GetItemChecked(i);
                            if(mutedFolder(keys[i])!=disabled)mute(keys[i],disabled);
                        }
                    }else if(box.SelectedIndex>=0)Chosen=keys[box.SelectedIndex];else return;
                    DialogResult=DialogResult.OK;Close();
                }catch(Exception e){MessageBox.Show(this,e.Message,"Space");}
            };
            if(!settings)box.DoubleClick+=delegate{submit.PerformClick();};
        }
    }
}
