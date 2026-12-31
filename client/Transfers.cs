using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive {
    // Lives only with this window. Never schedule an OS shutdown until the last check passes.
    internal sealed class QueuePower {
        internal bool Armed {get;private set;}
        internal int Remaining {get;private set;}
        long target;
        int faults;
        DateTime deadline;
        internal void Cancel(){Armed=false;Remaining=0;}
        internal void Arm(int count,int completed,int failures){
            Cancel();
            if(count<=0)return;
            deadline=DateTime.MinValue;target=(long)count+completed;faults=failures;Armed=true;
        }
        internal bool Tick(bool safe,int count,int completed,int failures,DateTime now){
            if(!Armed)return false;
            if(!safe||failures!=faults||completed+((long)count)!=target){Cancel();return false;}
            if(count!=0)return false;
            if(deadline==DateTime.MinValue)deadline=now.AddSeconds(60);
            double left=(deadline-now).TotalSeconds;
            // Do not turn the machine off on wake or after a long UI stall.
            if(left>60||Remaining>0&&Remaining-left>5){Cancel();return false;}
            if(left<=0){Cancel();return true;}
            Remaining=(int)Math.Ceiling(left);
            return false;
        }
    }

    internal sealed partial class Transfers:Surface {
        readonly Storage storage;
        readonly SpaceFs volume;
        readonly Action<string> share;
        readonly Func<bool> canShutdown;
        readonly Func<string> dropStatus;
        readonly Label totals,rates,detail;
        readonly Button toggle,all,hold,retry,priority,more,drop;
        readonly CheckBox group,power;
        readonly ListBox list;
        readonly QueuePower plan=new QueuePower();
        readonly Timer timer=new Timer{Interval=750};
        readonly Stopwatch clock=Stopwatch.StartNew();
        readonly Font head=Type(10,true),sub=Type(9);
        readonly HashSet<string> folded=new HashSet<string>();
        readonly ContextMenuStrip menu=new ContextMenuStrip();
        readonly ToolTip hint=new ToolTip();
        long sentBytes=TransferLimits.Upload.Bytes,readBytes=TransferLimits.Download.Bytes;
        long armedDownloads,countdownUploads;
        int armedReads;
        HashSet<string> expected;
        string notice="";
        bool history,paused;
        internal bool PowerArmed {get{return plan.Armed;}}

        internal Transfers(Storage s,SpaceFs fs,Action<string> shareFile,Action settings,
            Func<bool> safe,Action showSend,Func<string> status):base(704){
            storage=s;volume=fs;share=shareFile;canShutdown=safe;dropStatus=status;
            Text="Space · Передачи";
            LabelAt("Передачи",21,99,151,35,16,true);
            rates=LabelAt("",171,103,253,29,9,true);rates.ForeColor=accent;rates.TextAlign=ContentAlignment.MiddleRight;
            totals=LabelAt("",23,135,401,24,10);
            toggle=Btn("История",24,169,98);
            all=Btn("Пауза всем",130,169,131,true);
            group=new CheckBox{Bounds=new Rectangle(283,174,145,32),Text="По папкам",Checked=true};
            Controls.Add(group);
            list=new ListBox{Bounds=new Rectangle(24,222,400,272),IntegralHeight=false,BorderStyle=BorderStyle.None,
                DrawMode=DrawMode.OwnerDrawFixed,ItemHeight=68,AccessibleName="Файлы и папки"};
            Controls.Add(list);
            list.DrawItem+=PaintItem;
            list.SelectedIndexChanged+=delegate{if(list.Focused)notice="";UpdateButtons();};
            list.DoubleClick+=delegate{Fold();};
            list.KeyDown+=delegate(object o,KeyEventArgs e){if(e.KeyCode==Keys.Enter){Fold();e.Handled=true;}};
            detail=LabelAt("",23,495,403,30,9);
            hold=Btn("Пауза",24,527,112,true);retry=Btn("Повтор",143,527,89);
            priority=Btn("Приоритет",239,527,110);more=Btn("Ещё",356,527,68);
            power=new CheckBox{Bounds=new Rectangle(25,578,398,33),Text="Выключить ПК после отправки"};
            Controls.Add(power);
            hint.SetToolTip(power,"Только после завершения записи файлов. Пауза, ошибка, новая передача или закрытие этого окна отменяют выключение.");
            hint.SetToolTip(totals,"Объём успешно отправленных файлов и чтений из сети на этом ПК. Не включает повторы отправки.");
            var limits=Btn("Скорость и кеш",24,633,177);
            drop=Btn("Space Drop  ↗",209,633,215);
            toggle.Click+=delegate{history=!history;list.ClearSelected();RefreshData();};
            all.Click+=delegate{
                plan.Cancel();
                if(history){
                    if(Confirm("Очистить локальную историю и счётчики за сегодня?"))s.ClearRecords();
                }else Run(()=>s.Paused=!s.Paused);
                RefreshData();
            };
            group.CheckedChanged+=delegate{RefreshData();};
            hold.Click+=delegate{
                Row row=Current;
                if(row==null)return;
                if(row.Group){Fold();return;}
                plan.Cancel();Run(()=>s.PlanUpload(row.Item.Path,!row.Item.Held,null,false));
            };
            retry.Click+=delegate{var row=Current;if(row!=null)Run(()=>s.PlanUpload(row.Item.Path,null,null,true));};
            priority.Click+=delegate{OpenMenu(true);};
            more.Click+=delegate{OpenMenu(false);};
            power.Click+=delegate{ArmPower();};
            limits.Click+=delegate{plan.Cancel();settings();RefreshData();};
            drop.Click+=delegate{plan.Cancel();showSend();RefreshData();};
            timer.Tick+=delegate{RefreshData();};
            if(s!=null){RefreshData();timer.Start();}
        }

        protected override void OnLoad(EventArgs e){
            base.OnLoad(e);
            list.ItemHeight=list.ClientSize.Height/4;
        }
        protected override void Dispose(bool disposing){
            if(disposing){plan.Cancel();timer.Dispose();menu.Dispose();hint.Dispose();head.Dispose();sub.Dispose();}
            base.Dispose(disposing);
        }
        bool Confirm(string message){
            return MessageBox.Show(this,message,"Space",MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
        }
        void Run(Action operation){
            try{operation();}catch(Exception ex){plan.Cancel();MessageBox.Show(this,ex.Message,"Space");}
            RefreshData();
        }

        bool Safe(TransferItem[] items){
            return items!=null&&!storage.Paused&&String.IsNullOrEmpty(storage.Error)&&
                !items.Any(i=>i.Held||i.Error!=null||i.Failed||i.Cancel||i.Writing)&&canShutdown();
        }
        bool Unchanged(TransferItem[] items){
            return Safe(items)&&storage.TransferReads==armedReads&&TransferLimits.Download.Bytes==armedDownloads&&
                (plan.Remaining==0||TransferLimits.Upload.Bytes==countdownUploads)&&items.All(i=>expected.Contains(i.Path));
        }
        void ArmPower(){
            plan.Cancel();
            notice="";
            if(power.Checked&&Confirm("После успешной отправки текущей очереди Space начнёт отсчёт 60 секунд и выключит ПК. Сохраните работу. Чтобы отменить выключение, снимите галочку или закройте окно передач.\r\n\r\nВключить один раз?")){
                var items=storage.TransfersNow();
                if(Safe(items)&&items.Length>0){
                    expected=new HashSet<string>(items.Select(i=>i.Path));
                    armedReads=storage.TransferReads;
                    armedDownloads=TransferLimits.Download.Bytes;
                    plan.Arm(items.Length,storage.Completions,storage.TransferFaults);
                }else notice="Выключение отменено. Очередь изменилась.";
            }
            RefreshData();
        }
        void FinishPower(){
            // Check for open files, including network reads that have not yet delivered a byte.
            if(!volume.ReserveUpdate()){notice="Выключение отменено. Закройте файлы на диске.";return;}
            try{
                var fresh=storage.TransfersNow();
                if(!Unchanged(fresh)||fresh.Length!=0||storage.Busy||TransferLimits.Upload.Bytes!=countdownUploads){
                    notice="Выключение отменено из-за новой активности.";return;
                }
                using(Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"shutdown.exe"),"/s /t 0"){
                    CreateNoWindow=true,UseShellExecute=false})){}
            }catch(Exception ex){notice="Не удалось выключить ПК. "+ex.Message;}
            finally{volume.ReleaseUpdate();}
        }
        void CheckPower(TransferItem[] items){
            if(plan.Armed){
                bool counting=plan.Remaining>0;
                if(plan.Tick(Unchanged(items),items==null?0:items.Length,storage.Completions,storage.TransferFaults,DateTime.UtcNow)){
                    FinishPower();
                }else if(!plan.Armed)notice="Выключение отменено. Проверьте очередь.";
                else if(!counting&&plan.Remaining>0){
                    countdownUploads=TransferLimits.Upload.Bytes;
                    WindowState=FormWindowState.Normal;
                    Activate();
                }
            }
            if(!plan.Armed)expected=null;
            power.Checked=plan.Armed;
            power.Enabled=plan.Armed||(Safe(items)&&items.Length>0);
            power.Text=plan.Remaining==0?"Выключить ПК после отправки":"Выключение через "+plan.Remaining+" с  ·  Снять галочку для отмены";
            power.ForeColor=plan.Armed?error:ink;
        }

        void OpenMenu(bool priorities){
            if(plan.Armed){plan.Cancel();RefreshData();}
            menu.Items.Clear();
            Row row=Current;
            if(priorities){
                if(row==null||row.Group)return;
                foreach(int value in new[]{1,0,-1}){
                    var choice=new ToolStripMenuItem(Level(value)){Checked=value==row.Item.Priority};
                    choice.Click+=delegate{Run(()=>storage.PlanUpload(row.Item.Path,null,value,false));};
                    menu.Items.Add(choice);
                }
            }else{
                if(row!=null&&!row.Group){
                    menu.Items.Add("Скопировать ссылку",null,delegate{share(row.Item.Path);});
                    if(!history&&!row.Item.Final&&!row.Item.Cancel){
                        menu.Items.Add("Отменить отправку…",null,delegate{
                            plan.Cancel();
                            if(Confirm("Отменить отправку «"+row.Name+"»? Локальная копия останется в папке отменённых."))
                                Run(()=>storage.CancelUpload(row.Item.Path));
                        });
                    }
                }
                string dir=Path.Combine(storage.CachePath,"Cancelled");
                menu.Items.Add("Открыть папку отменённых",null,delegate{Program.Open(dir);}).Enabled=Directory.Exists(dir);
            }
            Button anchor=priorities?priority:more;
            menu.Show(anchor,0,anchor.Height);
        }
        static string Level(int priority){return priority==0?"Обычный":priority>0?"Высокий":"Низкий";}
        static string Bytes(long n){return VersionInfo.Bytes(n);}
        static string Eta(long size,long rate){
            if(size<=0||rate<=0)return "";
            long s=(long)Math.Ceiling((double)size/rate);
            if(s<60)return s+" с";
            if(s<3600)return s/60+" мин "+s%60+" с";
            return s/3600+" ч "+s/60%60+" мин";
        }
        sealed class Row {
            internal string Name,Key,Info,Summary,Full;
            internal bool Group;
            internal TransferItem Item;
            public override string ToString(){return Name+" "+Summary+" "+Info;}
        }
        Row Current {get{return list.SelectedItem as Row;}}
        void Fold(){
            Row row=Current;
            if(row==null||!row.Group)return;
            if(!folded.Add(row.Key))folded.Remove(row.Key);
            RefreshData();
        }
        void UpdateButtons(){
            Row row=Current;
            bool folder=row!=null&&row.Group;
            var t=row==null?null:row.Item;
            bool can=t!=null&&!folder&&!history&&!t.Failed&&!t.Final&&!t.Cancel;
            hold.Enabled=folder||can;
            hold.Text=folder?(folded.Contains(row.Key)?"Развернуть":"Свернуть"):t!=null&&t.Held?"Продолжить":"Пауза";
            retry.Enabled=t!=null&&!history&&!folder&&!t.Failed&&t.Error!=null;
            priority.Enabled=can;
            detail.ForeColor=t!=null&&t.Error!=null?error:muted;
            detail.Text=t!=null?(t.Error??row.Full):history?"История чтений и отправок пока пуста":"Нет активных отправок";
        }

        void RefreshData(){
            if(storage==null||IsDisposed||(WindowState==FormWindowState.Minimized&&!plan.Armed))return;
            var items=storage.TransfersNow();
            CheckPower(items);
            if(items==null||WindowState==FormWindowState.Minimized)return;
            long sent,read;
            var log=storage.History(out sent,out read,history);
            paused=storage.Paused;
            long up=TransferLimits.Upload.Bytes,down=TransferLimits.Download.Bytes;
            double seconds=clock.Elapsed.TotalSeconds;
            if(seconds>=0.5||rates.Text.Length==0){
                rates.Text="↑ "+Bytes((long)((up-sentBytes)/Math.Max(seconds,.5)))+"/с     ↓ "+Bytes((long)((down-readBytes)/Math.Max(seconds,.5)))+"/с";
                sentBytes=up;readBytes=down;clock.Restart();
            }
            string activity=dropStatus();
            drop.Text=String.IsNullOrEmpty(activity)?"Space Drop  ↗":activity;
            Render(history?log:items,sent,read,volume.View);
            if(storage.RecordError!="")detail.Text=storage.RecordError;
            if(notice!=""){detail.Text=notice;detail.ForeColor=error;}
            if(hint.GetToolTip(detail)!=detail.Text)hint.SetToolTip(detail,detail.Text);
        }
        void Render(TransferItem[] items,long sent,long read,WorkspaceView view){
            totals.Text="Сегодня    ↑ "+Bytes(sent)+" отправлено    ↓ "+Bytes(read)+" прочитано";
            toggle.Text=history?"Очередь":"История";
            all.Text=history?"Очистить":paused?"Продолжить":"Пауза всем";
            var rows=new List<Row>();
            IEnumerable<TransferItem> stream=history?items.AsEnumerable():items.OrderByDescending(x=>x.Active).ThenBy(x=>x.Held).ThenByDescending(x=>x.Priority);
            foreach(var t in stream){
                string full=Shortcuts.Visible(t.Path,view);
                if(full==null)continue;
                string eta=Eta(t.Size-t.Done,t.Rate);
                string info=history?t.Time.ToLocalTime().ToString("dd.MM  HH:mm")+"   ·   "+t.State:
                    (paused?"Общая пауза":t.State)+(t.Priority!=0?"   ·   "+Level(t.Priority):"");
                if(!history&&!paused&&!t.Held&&t.Active&&eta!="")info+="   ·   "+Bytes(t.Rate)+"/с   ·   ≈ "+eta;
                int percent=t.Size==0?0:(int)(100.0*t.Done/t.Size);
                rows.Add(new Row{Item=t,Name=Path.GetFileName(full),Full=full,Info=info,
                    Key=history?t.Time.Ticks+"/"+t.Path:t.Path,Summary=history?Bytes(t.Size):percent+"%   ·   "+Bytes(t.Size)});
            }
            var output=new List<Row>();
            if(group.Checked){
                foreach(var pack in rows.GroupBy(r=>Path.GetDirectoryName(r.Full),StringComparer.OrdinalIgnoreCase)){
                    string key="folder:"+pack.Key;
                    string name=String.IsNullOrEmpty(pack.Key)?"Корень диска":pack.Key;
                    long size=pack.Sum(r=>r.Item.Size),done=pack.Sum(r=>r.Item.Done);
                    output.Add(new Row{Key=key,Group=true,Name=(folded.Contains(key)?"▸  ":"▾  ")+name,
                        Full=name,Info="Файлов    "+pack.Count(),Summary=history?Bytes(size):Bytes(done)+" / "+Bytes(size),
                        Item=new TransferItem{Size=size,Done=done,History=history}});
                    if(!folded.Contains(key))output.AddRange(pack);
                }
            }else output=rows;
            var selected=Current;
            int top=list.TopIndex;
            bool same=list.Items.Count==output.Count;
            for(int i=0;same&&i<output.Count;i++)same=((Row)list.Items[i]).Key==output[i].Key;
            if(same){
                for(int i=0;i<output.Count;i++){
                    var row=(Row)list.Items[i];var next=output[i];
                    row.Item=next.Item;row.Summary=next.Summary;row.Name=next.Name;row.Full=next.Full;row.Info=next.Info;
                }
                list.Invalidate();
            }else{
                list.BeginUpdate();
                try{
                    list.Items.Clear();list.Items.AddRange(output.ToArray());
                    int index=selected==null?output.FindIndex(r=>!r.Group):output.FindIndex(r=>r.Key==selected.Key);
                    list.SelectedIndex=index;
                    if(top>=0&&top<output.Count)list.TopIndex=top;
                }finally{list.EndUpdate();}
            }
            UpdateButtons();
        }
        void PaintItem(object sender,DrawItemEventArgs e){
            if(e.Index<0||e.Index>=list.Items.Count)return;
            var row=(Row)list.Items[e.Index];
            var t=row.Item;
            var b=e.Bounds;
            bool chosen=(e.State&DrawItemState.Selected)!=0;
            int pad=Math.Max(4,b.Height/6),x=b.X+pad,w=b.Width-2*pad;
            var g=e.Graphics;
            using(var bg=new SolidBrush(chosen?Color.FromArgb(42,65,112):row.Group?Color.FromArgb(30,40,59):Color.FromArgb(17,23,34)))g.FillRectangle(bg,b);
            var flags=TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix;
            int summary=TextRenderer.MeasureText(g,row.Summary,sub).Width;
            TextRenderer.DrawText(g,row.Summary,sub,new Rectangle(x+w-summary,b.Y+pad/2,summary,2*pad),accent,flags|TextFormatFlags.Right);
            TextRenderer.DrawText(g,row.Name,head,new Rectangle(x,b.Y+pad/2,Math.Max(1,w-summary-pad),2*pad),ink,
                flags|(row.Group?TextFormatFlags.PathEllipsis:TextFormatFlags.EndEllipsis));
            TextRenderer.DrawText(g,row.Info,sub,new Rectangle(x,b.Y+pad*5/2,w,2*pad),t.Error==null?muted:error,flags|TextFormatFlags.EndEllipsis);
            int h=Math.Max(2,pad/3),y=b.Bottom-pad;
            if(!t.History){
                using(var track=new SolidBrush(secondary))g.FillRectangle(track,x,y,w,h);
                if(t.Size>0)using(var bar=new SolidBrush(t.Error!=null?error:t.Held||paused?muted:accent))
                    g.FillRectangle(bar,x,y,(int)(w*((double)t.Done/t.Size)),h);
            }
            if(chosen)using(var marker=new SolidBrush(accent))g.FillRectangle(marker,b.Left,b.Top,h,b.Height);
        }
    }
}
