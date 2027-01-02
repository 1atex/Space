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
        readonly Label totals,rates,detail,delta;
        long displayedDelta=-1;
        readonly Button toggle,all,hold,retry,priority,more,drop,migrate;
        readonly CheckBox group,power;
        readonly ListBox list;
        readonly QueuePower plan=new QueuePower();
        readonly Timer timer=new Timer{Interval=750};
        readonly Stopwatch clock=Stopwatch.StartNew();
        readonly Font head=Type(10,true),sub=Type(9);
        readonly HashSet<string> folded=new HashSet<string>();
        readonly ContextMenuStrip menu=Artwork.Menu();
        readonly ToolTip hint=new ToolTip();
        long sentBytes=TransferLimits.Upload.Bytes,readBytes=TransferLimits.Download.Bytes;
        long armedDownloads,countdownUploads;
        int armedReads;
        HashSet<string> expected;
        string notice="";
        bool history,paused;
        internal Action<string> NotifyReady;
        internal Action OpenMigration;
        internal Action OpenSwarm;
        internal Func<string> MigrationStatus;
        internal bool PowerArmed {get{return plan.Armed;}}

        internal Transfers(Storage s,SpaceFs fs,Action<string> shareFile,Action settings,
            Func<bool> safe,Action showSend,Func<string> status):base(704){
            storage=s;volume=fs;share=shareFile;canShutdown=safe;dropStatus=status;
            Text=Lang.T("Veldisk · Передачи", "Veldisk · Transfers");
            LabelAt(Lang.T("Передачи", "Transfers"),21,99,151,35,16,true);
            rates=LabelAt("",171,103,253,29,9,true);rates.ForeColor=accent;rates.TextAlign=ContentAlignment.MiddleRight;
            totals=LabelAt("",23,131,401,23,10);
            delta=LabelAt("",23,154,288,21,9);
            delta.ForeColor=accent;
            var swarm=new LinkLabel{
                Bounds=new Rectangle(315,154,109,21),Text="AutoSwarm  ›",Font=Type(9,true),
                LinkBehavior=LinkBehavior.HoverUnderline,TextAlign=ContentAlignment.MiddleRight,LinkColor=accent
            };
            swarm.Click+=delegate{plan.Cancel();if(OpenSwarm!=null)OpenSwarm();};
            Shown+=delegate{swarm.Visible=OpenSwarm!=null;};
            Controls.Add(swarm);
            hint.SetToolTip(delta,Lang.T("Данные, которые сервер использовал повторно с момента подключения диска. Служебные запросы не учитываются.", "Data reused by the server since the drive connected. Request overhead is excluded."));
            toggle=Btn(Lang.T("История", "History"),24,178,98);
            all=Btn(Lang.T("Пауза всем", "Pause all"),130,178,131,true);
            group=new SpaceToggle{Bounds=new Rectangle(283,183,145,32),Text=Lang.T("По папкам", "By folder"),Checked=true};
            Controls.Add(group);
            list=new ListBox{Bounds=new Rectangle(24,222,400,272),IntegralHeight=false,BorderStyle=BorderStyle.None,
                DrawMode=DrawMode.OwnerDrawFixed,ItemHeight=68,AccessibleName=Lang.T("Файлы и папки", "Files and folders")};
            Controls.Add(list);
            list.DrawItem+=PaintItem;
            list.SelectedIndexChanged+=delegate{if(list.Focused)notice="";UpdateButtons();};
            list.DoubleClick+=delegate{Fold();};
            list.KeyDown+=delegate(object o,KeyEventArgs e){if(e.KeyCode==Keys.Enter){Fold();e.Handled=true;}};
            detail=LabelAt("",23,495,403,30,9);
            hold=Btn(Lang.T("Пауза", "Pause"),24,527,112,true);retry=Btn(Lang.T("Повтор", "Retry"),143,527,89);
            priority=Btn(Lang.T("Приоритет", "Priority"),239,527,110);more=Btn(Lang.T("Ещё", "More"),356,527,68);
            power=new SpaceToggle{Bounds=new Rectangle(25,578,398,33),Text=Lang.T("Выключить ПК после отправки", "Shut down PC after upload")};
            Controls.Add(power);
            hint.SetToolTip(power,Lang.T("Только после завершения записи файлов. Пауза, ошибка, новая передача или закрытие этого окна отменяют выключение.", "Only after all writes finish. A pause, error, new transfer or closing this window cancels shutdown."));
            hint.SetToolTip(totals,Lang.T("Объём успешно отправленных файлов и чтений из сети на этом ПК. Не включает повторы отправки.", "Successful uploads and network reads on this PC. Retries excluded."));
            var limits=Btn(Lang.T("Скорость", "Speed"),24,633,102);
            migrate=Btn(Lang.T("Перенос", "Transfer files"),134,633,132);
            migrate.Click+=delegate{plan.Cancel();if(OpenMigration!=null)OpenMigration();};
            drop=Btn("Veldisk Drop  ↗",274,633,150);
            toggle.Click+=delegate{history=!history;list.ClearSelected();RefreshData();};
            all.Click+=delegate{
                plan.Cancel();
                if(history){
                    if(Confirm(Lang.T("Очистить локальную историю и счётчики за сегодня?", "Clear local history and today's counters?")))s.ClearRecords();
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
            retry.Click+=delegate{var row=Current;if(row==null)return;
                if(row.Group)Run(()=>s.RetryFolderErrors(row.Item.Path));
                else Run(()=>s.PlanUpload(row.Item.Path,null,null,true));};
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
            return MessageBox.Show(this,message,"Veldisk",MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
        }
        void Run(Action operation){
            try{operation();}catch(Exception ex){plan.Cancel();MessageBox.Show(this,ex.Message,"Veldisk");}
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
            if(power.Checked&&Confirm(Lang.T("После успешной отправки текущей очереди Veldisk начнёт отсчёт 60 секунд и выключит ПК. Сохраните работу. Чтобы отменить выключение, снимите галочку или закройте окно передач.\r\n\r\nВключить один раз?", "Once the current queue finishes uploading, Veldisk will start a 60-second countdown and shut down the PC. Save your work. Clear the checkbox or close Transfers to cancel.\r\n\r\nEnable once?"))){
                var items=storage.TransfersNow();
                if(Safe(items)&&items.Length>0){
                    expected=new HashSet<string>(items.Select(i=>i.Path));
                    armedReads=storage.TransferReads;
                    armedDownloads=TransferLimits.Download.Bytes;
                    plan.Arm(items.Length,storage.Completions,storage.TransferFaults);
                }else notice=Lang.T("Выключение отменено. Очередь изменилась.", "Shutdown canceled. Queue changed.");
            }
            RefreshData();
        }
        void FinishPower(){
            // Check for open files, including network reads that have not yet delivered a byte.
            if(!volume.ReserveUpdate()){notice=Lang.T("Выключение отменено. Закройте файлы на диске.", "Shutdown canceled. Close open files on the drive.");return;}
            try{
                var fresh=storage.TransfersNow();
                if(!Unchanged(fresh)||fresh.Length!=0||storage.Busy||TransferLimits.Upload.Bytes!=countdownUploads){
                    notice=Lang.T("Выключение отменено из-за новой активности.", "Shutdown canceled due to new activity.");return;
                }
                using(Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"shutdown.exe"),"/s /t 0"){
                    CreateNoWindow=true,UseShellExecute=false})){}
            }catch(Exception ex){notice=Lang.T("Не удалось выключить ПК. ", "Could not shut down PC. ")+ex.Message;}
            finally{volume.ReleaseUpdate();}
        }
        void CheckPower(TransferItem[] items){
            if(plan.Armed){
                bool counting=plan.Remaining>0;
                if(plan.Tick(Unchanged(items),items==null?0:items.Length,storage.Completions,storage.TransferFaults,DateTime.UtcNow)){
                    FinishPower();
                }else if(!plan.Armed)notice=Lang.T("Выключение отменено. Проверьте очередь.", "Shutdown canceled. Check queue.");
                else if(!counting&&plan.Remaining>0){
                    countdownUploads=TransferLimits.Upload.Bytes;
                    WindowState=FormWindowState.Normal;
                    Activate();
                }
            }
            if(!plan.Armed)expected=null;
            power.Checked=plan.Armed;
            power.Enabled=plan.Armed||(Safe(items)&&items.Length>0);
            power.Text=plan.Remaining==0?Lang.T("Выключить ПК после отправки", "Shut down PC after upload"):Lang.T("Выключение через ", "Shutting down in ")+plan.Remaining+Lang.T(" с  ·  Снять галочку для отмены", " s  ·  Uncheck to cancel");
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
                if(row!=null&&row.Group&&NotifyReady!=null&&row.Item.Path.Length>1){
                    menu.Items.Add(Lang.T("Сообщить о готовности","Notify when ready"),null,delegate{NotifyReady(row.Item.Path);});
                    if(!history)menu.Items.Add(Lang.T("Повторить только ошибки","Retry failed uploads"),null,
                        delegate{Run(()=>storage.RetryFolderErrors(row.Item.Path));});
                }
                if(row!=null&&!row.Group){
                    menu.Items.Add(Lang.T("Скопировать ссылку", "Copy link"),null,delegate{share(row.Item.Path);});
                    if(!history&&!row.Item.Final&&!row.Item.Cancel){
                        menu.Items.Add(Lang.T("Отменить отправку…", "Cancel upload…"),null,delegate{
                            plan.Cancel();
                            if(Confirm(Lang.T("Отменить отправку «", "Cancel upload of «")+row.Name+Lang.T("»? Локальная копия останется в папке отменённых.", "»? A local copy will stay in the canceled folder.")))
                                Run(()=>storage.CancelUpload(row.Item.Path));
                        });
                    }
                }
                string dir=Path.Combine(storage.CachePath,"Cancelled");
                menu.Items.Add(Lang.T("Открыть папку отменённых", "Open canceled folder"),null,delegate{Program.Open(dir);}).Enabled=Directory.Exists(dir);
            }
            Button anchor=priorities?priority:more;
            menu.Show(anchor,0,anchor.Height);
        }
        static string Level(int priority){return priority==0?Lang.T("Обычный", "Normal"):priority>0?Lang.T("Высокий", "High"):Lang.T("Низкий", "Low");}
        static string Bytes(long n){return VersionInfo.Bytes(n);}
        static string Eta(long size,long rate){
            if(size<=0||rate<=0)return "";
            long s=(long)Math.Ceiling((double)size/rate);
            if(s<60)return s+Lang.T(" с", " s");
            if(s<3600)return s/60+Lang.T(" мин ", " min ")+s%60+Lang.T(" с", " s");
            return s/3600+Lang.T(" ч ", " h ")+s/60%60+Lang.T(" мин", " min");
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
            hold.Text=folder?(folded.Contains(row.Key)?Lang.T("Развернуть", "Expand"):Lang.T("Свернуть", "Collapse")):t!=null&&t.Held?Lang.T("Продолжить", "Resume"):Lang.T("Пауза", "Pause");
            retry.Enabled=t!=null&&!history&&!t.Failed&&t.Error!=null;
            priority.Enabled=can;
            detail.ForeColor=t!=null&&t.Error!=null?error:muted;
            detail.Text=t!=null?(t.Error??row.Full):history?Lang.T("История чтений и отправок пока пуста", "No reads or uploads yet"):Lang.T("Нет активных отправок", "No active uploads");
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
                rates.Text="↑ "+Bytes((long)((up-sentBytes)/Math.Max(seconds,.5)))+Lang.T("/с     ↓ ", "/s     ↓ ")+Bytes((long)((down-readBytes)/Math.Max(seconds,.5)))+Lang.T("/с", "/s");
                sentBytes=up;readBytes=down;clock.Restart();
            }
            if(MigrationStatus!=null){
                string status=MigrationStatus();
                if(migrate.Text!=status)migrate.Text=status;
            }
            string activity=dropStatus();
            drop.Text=String.IsNullOrEmpty(activity)?"Veldisk Drop  ↗":activity;
            UpdateDelta(storage.DeltaSavedBytes);
            Render(history?log:items,sent,read,volume.View);
            if(storage.RecordError!="")detail.Text=storage.RecordError;
            if(notice!=""){detail.Text=notice;detail.ForeColor=error;}
            if(hint.GetToolTip(detail)!=detail.Text)hint.SetToolTip(detail,detail.Text);
        }
        void UpdateDelta(long saved){
            if(displayedDelta==saved)return;
            displayedDelta=saved;
            delta.Text=Lang.T("Delta   ·   Сэкономлено за сеанс ", "Delta   ·   Saved this session ")+Bytes(saved);
        }
        void Render(TransferItem[] items,long sent,long read,WorkspaceView view){
            totals.Text=Lang.T("Сегодня    ↑ ", "Today    ↑ ")+Bytes(sent)+Lang.T(" отправлено    ↓ ", " uploaded    ↓ ")+Bytes(read)+Lang.T(" прочитано", " read");
            toggle.Text=history?Lang.T("Очередь", "Queue"):Lang.T("История", "History");
            all.Text=history?Lang.T("Очистить", "Clear"):paused?Lang.T("Продолжить", "Resume"):Lang.T("Пауза всем", "Pause all");
            var rows=new List<Row>();
            IEnumerable<TransferItem> stream=history?items.AsEnumerable():items.OrderByDescending(x=>x.Active).ThenBy(x=>x.Held).ThenByDescending(x=>x.Priority);
            foreach(var t in stream){
                string full=Shortcuts.Visible(t.Path,view);
                if(full==null)continue;
                string eta=Eta(t.Size-t.Done,t.Rate);
                string info=history?t.Time.ToLocalTime().ToString("dd.MM  HH:mm")+"   ·   "+t.State:
                    (paused?Lang.T("Общая пауза", "All paused"):t.State)+(t.Priority!=0?"   ·   "+Level(t.Priority):"");
                if(!history&&!paused&&!t.Held&&t.Active&&eta!="")info+="   ·   "+Bytes(t.Rate)+Lang.T("/с   ·   ≈ ", "/s   ·   ≈ ")+eta;
                int percent=t.Size==0?0:(int)(100.0*t.Done/t.Size);
                rows.Add(new Row{Item=t,Name=Path.GetFileName(full),Full=full,Info=info,
                    Key=history?t.Time.Ticks+"/"+t.Path:t.Path,Summary=history?Bytes(t.Size):percent+"%   ·   "+Bytes(t.Size)});
            }
            var output=new List<Row>();
            if(group.Checked){
                foreach(var pack in rows.GroupBy(r=>Path.GetDirectoryName(r.Full),StringComparer.OrdinalIgnoreCase)){
                    string key="folder:"+pack.Key;
                    string name=String.IsNullOrEmpty(pack.Key)?Lang.T("Корень диска", "Drive root"):pack.Key;
                    long size=pack.Sum(r=>r.Item.Size),done=pack.Sum(r=>r.Item.Done);
                    output.Add(new Row{Key=key,Group=true,Name=(folded.Contains(key)?"▸  ":"▾  ")+name,
                        Full=name,Info=Lang.T("Файлов    ", "Files    ")+pack.Count(),Summary=history?Bytes(size):Bytes(done)+" / "+Bytes(size),
                        Item=new TransferItem{Size=size,Done=done,History=history,
                            Path=pack.First().Item.Path.Substring(0,pack.First().Item.Path.LastIndexOf('/')),
                            Error=pack.Any(x=>x.Item.Error!=null&&!x.Item.Failed&&!x.Item.Held&&!x.Item.Cancel)?
                                Lang.T("Повторить только ошибки","Retry failed uploads"):null}});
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
            Artwork.Row(g,b,chosen?selected:row.Group?secondary:card);
            var flags=TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix;
            int summary=TextRenderer.MeasureText(g,row.Summary,sub).Width;
            TextRenderer.DrawText(g,row.Summary,sub,new Rectangle(x+w-summary,b.Y+pad/2,summary,2*pad),accent,flags|TextFormatFlags.Right);
            TextRenderer.DrawText(g,row.Name,head,new Rectangle(x,b.Y+pad/2,Math.Max(1,w-summary-pad),2*pad),ink,
                flags|(row.Group?TextFormatFlags.PathEllipsis:TextFormatFlags.EndEllipsis));
            TextRenderer.DrawText(g,row.Info,sub,new Rectangle(x,b.Y+pad*5/2,w,2*pad),t.Error==null?muted:error,flags|TextFormatFlags.EndEllipsis);
            int h=Math.Max(2,pad/3),y=b.Bottom-pad;
            if(!t.History){
                Artwork.Fill(g,divider,x,y,w,h,h/2f);
                if(t.Size>0)Artwork.Fill(g,t.Error!=null?error:t.Held||paused?muted:primaryFill,x,y,(float)(w*((double)t.Done/t.Size)),h,h/2f);
            }
        }
    }
}
