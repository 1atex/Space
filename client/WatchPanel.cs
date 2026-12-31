using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive {
    // Shared keyboard-accessible, two-line list for subscriptions and versions.
    internal sealed class ExplorerList:ListBox {
        internal readonly Func<object,string> Title,Subtitle;
        readonly Font strong;
        internal ExplorerList(string label,int top,int height,Func<object,string> title,Func<object,string> details){
            Title=title;Subtitle=details;
            AccessibleName=label;Font=new Font("Segoe UI",9);strong=new Font("Segoe UI Semibold",10);
            DrawMode=DrawMode.OwnerDrawFixed;BorderStyle=BorderStyle.None;IntegralHeight=false;
            BackColor=Surface.secondary;ForeColor=Surface.ink;
            Bounds=new Rectangle(26,top,396,height);ItemHeight=54;
        }
        protected override void OnHandleCreated(EventArgs e){
            base.OnHandleCreated(e);ItemHeight=Math.Max(54,Font.Height+strong.Height+14);
        }
        protected override void OnDrawItem(DrawItemEventArgs e){
            if(e.Index<0||e.Index>=Items.Count)return;
            var selected=(e.State&DrawItemState.Selected)!=0;
            using(var bg=new SolidBrush(selected?Color.FromArgb(42,72,135):BackColor))e.Graphics.FillRectangle(bg,e.Bounds);
            const TextFormatFlags flags=TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis;
            var r=e.Bounds;
            var top=new Rectangle(r.X+10,r.Y+2,r.Width-20,r.Height/2);
            var bottom=new Rectangle(r.X+10,r.Y+r.Height/2-2,r.Width-20,r.Height/2);
            var data=Items[e.Index];
            TextRenderer.DrawText(e.Graphics,Title(data),strong,top,Surface.ink,flags);
            TextRenderer.DrawText(e.Graphics,Subtitle(data),Font,bottom,selected?Color.FromArgb(214,227,255):Surface.muted,flags|TextFormatFlags.PathEllipsis);
            e.DrawFocusRectangle();
        }
        protected override void Dispose(bool disposing){
            if(disposing)strong.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class WatchPanel:Surface {
        readonly Shortcuts store;
        readonly WorkspaceView view;
        readonly string folder;
        readonly ExplorerList list;
        readonly Button remove;
        readonly Label state;
        readonly CheckBox nested;
        readonly TextBox mask;
        internal WatchPanel(Shortcuts data,WorkspaceView current,string path,bool directory):base(path==null?532:624){
            store=data;view=current;
            Text=Lang.T("Подписки на файлы · Space", "File alerts · Space");
            LabelAt(path==null?Lang.T("Подписки на файлы", "File alerts"):Lang.T("Уведомлять о файлах", "Notify about files"),24,101,400,40,16,true);
            if(path!=null){
                int slash=path.LastIndexOf('/');
                folder=directory?path:path.Substring(0,slash);
                LabelAt(Shortcuts.Visible(folder,view),26,141,396,25);
                mask=new TextBox{AccessibleName=Lang.T("Имя или маска файла", "File name or pattern"),MaxLength=255,Font=Type(12),Bounds=new Rectangle(27,178,392,30),
                    Text=directory?"*.zip":path.Substring(slash+1)};
                Controls.Add(mask);
                LabelAt(Lang.T("Например, Итог.pdf или *.zip. Знак ? заменяет один символ.", "For example, Final.pdf or *.zip. Use ? for one character."),25,210,397,24,9);
                nested=new CheckBox{Bounds=new Rectangle(27,244,218,40),Text=Lang.T("Включая подпапки", "Include subfolders"),ForeColor=ink};
                Controls.Add(nested);
                var add=Btn(Lang.T("Подписаться", "Subscribe"),252,244,170,true);
                add.Click+=delegate{Subscribe();};AcceptButton=add;
                LabelAt(Lang.T("Подписки на этом ПК", "Alerts on this PC"),25,298,396,26,10,true);
                Shown+=delegate{mask.Select();mask.SelectAll();};
            }else{
                LabelAt(Lang.T("Чтобы добавить подписку, нажмите правой кнопкой на файл или папку в Проводнике и выберите Space → Уведомлять о файлах.", "To add an alert, right-click a file or folder in Explorer and choose Space → Notify about files."),26,140,396,68);
            }
            int y=path==null?218:332;
            int height=path==null?216:162;
            list=new ExplorerList(Lang.T("Подписки", "File alerts"),y,height,
                value=>{var r=(WatchRule)value;return Shortcuts.Visible(r.Folder,view)==null?Lang.T("Папка без доступа", "Folder access denied"):r.Mask+(r.Recursive?Lang.T("  ·  с подпапками", "  ·  including subfolders"):"");},
                value=>Shortcuts.Visible(((WatchRule)value).Folder,view)??Lang.T("Можно удалить подписку", "You can remove this alert"));
            Controls.Add(list);
            state=LabelAt("",26,y+height+6,396,path==null?27:50,9);
            remove=Btn(Lang.T("Отписаться", "Unsubscribe"),26,path==null?475:560,192);
            remove.Click+=delegate{Unsubscribe();};
            list.SelectedIndexChanged+=delegate{remove.Enabled=list.SelectedItem!=null;};
            var close=Btn(Lang.T("Готово", "Ready"),230,path==null?475:560,192,path==null);
            close.DialogResult=DialogResult.OK;CancelButton=close;
            Reload(null);
        }
        void Reload(string text){
            list.BeginUpdate();
            try{
                list.Items.Clear();
                foreach(var rule in store.Rules)list.Items.Add(rule);
                if(list.Items.Count>0)list.SelectedIndex=0;
            }finally{list.EndUpdate();}
            remove.Enabled=list.SelectedItem!=null;
            state.ForeColor=muted;
            state.Text=text??(list.Items.Count==0?Lang.T("Пока нет подписок.", "No alerts yet."):folder==null?Lang.T("Для новых и изменённых файлов от других людей.", "For new and changed files from other people."):
                Lang.T("При подключённом диске вы узнаете о новых файлах и изменениях от других людей даже в тихой папке.", "While connected, get alerts about other people's files and changes even in a muted folder."));
        }
        void Failed(Exception e){
            state.ForeColor=error;state.Text=e is IOException?e.Message:Lang.T("Не удалось сохранить подписки на этом ПК.", "Could not save alerts on this PC.");
        }
        void Subscribe(){
            try{
                store.Add(new WatchRule{Folder=folder,Mask=mask.Text,Recursive=nested.Checked});
                Reload(Lang.T("Готово. Уведомления от других людей включены на этом ПК.", "Done. Alerts for other people's changes enabled on this PC."));
            }catch(Exception e){Failed(e);}
        }
        void Unsubscribe(){
            var rule=list.SelectedItem as WatchRule;
            if(rule==null)return;
            try{store.Remove(rule);Reload(Lang.T("Подписка удалена.", "Alert removed."));}catch(Exception e){Failed(e);}
        }
    }
}
