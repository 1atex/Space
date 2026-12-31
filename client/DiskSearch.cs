using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed class DiskSearch:Surface{
        internal sealed class Hit{
            public string path{get;set;}
            public bool dir{get;set;}
            public long size{get;set;}
            internal string where,leaf;
            internal ActivityEntry Entry(){return new ActivityEntry{Path=path,Dir=dir,Action="search"};}
            public override string ToString(){return leaf+" · "+where;}
        }
        internal sealed class Reply{
            public Hit[] items{get;set;}
            public string cursor{get;set;}
            public bool partial{get;set;}
        }
        readonly Profile account;
        readonly WorkspaceView view;
        readonly Action<ActivityEntry> select;
        readonly TextBox query;
        readonly ListBox list;
        readonly Label summary;
        readonly Button run,show,more;
        readonly HashSet<string> shown=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Font headline=Type(10,true),details=Type(9);
        bool incomplete,busy;
        string cursor;
        int revision;
        internal DiskSearch(Profile profile,WorkspaceView projection,Action<ActivityEntry> locate):base(612){
            account=profile;view=projection;select=locate;Text=Lang.T("Поиск по диску · Space", "Search drive · Space");
            LabelAt(Lang.T("Поиск по диску", "Search drive"),23,99,390,40,16,true);
            query=new TextBox{AccessibleName=Lang.T("Имя файла или папки", "File or folder name"),MaxLength=120,Bounds=new Rectangle(26,151,280,30),Font=Type(12)};
            Controls.Add(query);
            run=Btn(Lang.T("Найти", "Search"),317,143,105,true);
            summary=LabelAt("",23,191,401,32,9);
            list=new ListBox{Bounds=new Rectangle(26,230,396,310),BorderStyle=BorderStyle.None,IntegralHeight=false,
                DrawMode=DrawMode.OwnerDrawFixed,ItemHeight=51,AccessibleName=Lang.T("Результаты", "Results"),HorizontalScrollbar=false};
            list.DrawItem+=PaintItem;
            list.SelectedIndexChanged+=delegate{show.Enabled=list.SelectedIndex>=0;};
            list.DoubleClick+=delegate{OpenHit();};
            list.KeyDown+=delegate(object s,KeyEventArgs e){if(e.KeyCode==Keys.Enter){e.SuppressKeyPress=true;OpenHit();}};
            Controls.Add(list);
            show=Btn(Lang.T("Показать в Проводнике", "Show in Explorer"),26,550,234,true);
            more=Btn(Lang.T("Искать дальше", "Search more"),270,550,152);
            query.TextChanged+=delegate{ClearResults();};
            more.Click+=delegate{Search(true);};run.Click+=delegate{Search(false);};
            show.Click+=delegate{OpenHit();};
            AcceptButton=run;
            KeyPreview=true;
            KeyDown+=delegate(object s,KeyEventArgs e){if(e.KeyCode==Keys.Escape){e.SuppressKeyPress=true;Close();}};
            Shown+=delegate{query.Focus();list.ItemHeight=Math.Max(51,list.Height/6);};
            ClearResults();
        }
        void ClearResults(){
            revision++;cursor=null;incomplete=false;shown.Clear();list.Items.Clear();
            more.Enabled=show.Enabled=false;run.Enabled=!busy&&query.Text.Trim().Length>=2;
            summary.Text=run.Enabled?Lang.T("Нажмите Enter для поиска во всех доступных папках", "Press Enter to search all accessible folders"):Lang.T("Введите хотя бы два символа имени", "Enter at least two characters");
        }
        async void Search(bool another){
            if(busy)return;
            if(!another)ClearResults();
            var q=query.Text.Trim();
            if(q.Length<2||another&&String.IsNullOrEmpty(cursor))return;
            int request=revision;
            busy=true;run.Enabled=more.Enabled=false;
            summary.Text=Lang.T("Ищем в доступных папках…", "Searching accessible folders…");
            try{
                var op="search?q="+Uri.EscapeDataString(q)+(another?"&cursor="+Uri.EscapeDataString(cursor):"");
                var reply=await Task.Run(()=>CollabApi.Call<Reply>(account,op));
                if(IsDisposed||revision!=request)return;
                AddPage(reply);
            }catch(Exception e){
                if(!IsDisposed&&revision==request){cursor=null;summary.Text=e.Message;}
            }finally{
                busy=false;
                if(!IsDisposed){
                    run.Enabled=query.Text.Trim().Length>=2;
                    more.Enabled=!String.IsNullOrEmpty(cursor);
                }
            }
        }
        internal void AddPage(Reply reply){
            if(reply==null||reply.items==null||reply.items.Length>64)throw new FormatException(Lang.T("Не удалось прочитать результаты.", "Could not read results."));
            int start=list.Items.Count;
            incomplete|=reply.partial;
            list.BeginUpdate();
            try{
                foreach(var item in reply.items){
                    if(item==null||item.Entry().LocalTarget(account.drive,view)==null){incomplete=true;continue;}
                    if(!shown.Add(item.path))continue;
                    var path=item.Entry().DisplayPath(view);
                    int split=path.LastIndexOf('\\');
                    item.leaf=path.Substring(split+1);
                    item.where=account.drive+@":\"+(split<0?"":path.Substring(0,split));
                    list.Items.Add(item);
                }
            }finally{list.EndUpdate();}
            cursor=reply.cursor;
            if(list.Items.Count>start){list.SelectedIndex=start;list.TopIndex=start;}
            more.Enabled=!String.IsNullOrEmpty(cursor);
            summary.Text=(list.Items.Count==0?(more.Enabled?Lang.T("Пока нет совпадений", "No matches so far"):Lang.T("Ничего не найдено", "No matches")):Lang.T("Найдено ", "Found ")+list.Items.Count)
                +(incomplete?Lang.T("  ·  Часть папок пропущена", "  ·  Some folders skipped"):more.Enabled?Lang.T("  ·  Можно продолжить поиск", "  ·  More to search"):"");
        }
        void OpenHit(){
            var hit=list.SelectedItem as Hit;if(hit!=null)select(hit.Entry());
        }
        void PaintItem(object sender,DrawItemEventArgs e){
            if(e.Index<0||e.Index>=list.Items.Count)return;
            var hit=(Hit)list.Items[e.Index];var r=e.Bounds;
            bool selected=(e.State&DrawItemState.Selected)!=0;
            using(var b=new SolidBrush(selected?Color.FromArgb(43,72,131):secondary))e.Graphics.FillRectangle(b,r);
            int pad=Math.Max(9,r.Height/5);
            const TextFormatFlags flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(e.Graphics,hit.leaf,headline,new Rectangle(r.Left+pad,r.Top+1,r.Width-10*pad,r.Height/2),ink,flags);
            TextRenderer.DrawText(e.Graphics,hit.dir?Lang.T("Папка", "Folder"):(hit.size>=1073741824?(hit.size/1073741824d).ToString("0.#")+Lang.T(" ГиБ", " GiB"):hit.size>=1048576?(hit.size/1048576d).ToString("0.#")+Lang.T(" МиБ", " MiB"):Math.Ceiling(hit.size/1024d)+Lang.T(" КиБ", " KiB")),
                details,new Rectangle(r.Right-9*pad,r.Top+1,8*pad,r.Height/2),accent,flags|TextFormatFlags.Right);
            TextRenderer.DrawText(e.Graphics,hit.where,details,new Rectangle(r.Left+pad,r.Top+r.Height/2-2,r.Width-2*pad,r.Height/2),muted,flags|TextFormatFlags.PathEllipsis);
        }
        protected override void Dispose(bool disposing){
            base.Dispose(disposing);
            if(disposing){headline.Dispose();details.Dispose();}
        }
    }
}
