using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Linq;
using Fsp;

namespace SpaceDrive {
    internal class Surface: Form {
        protected internal static readonly Color ink=Color.FromArgb(241,245,255),muted=Color.FromArgb(171,184,207),
            blue=Color.FromArgb(56,102,232),secondary=Color.FromArgb(43,54,76),accent=Color.FromArgb(147,184,255),
            surface=Color.FromArgb(22,28,40),error=Color.FromArgb(255,154,151);
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr h,int id,ref int value,int size);
        internal static void DarkCaption(IntPtr h){
            try{int enabled=1;if(DwmSetWindowAttribute(h,20,ref enabled,4)!=0)DwmSetWindowAttribute(h,19,ref enabled,4);}
            catch(DllNotFoundException){}catch(EntryPointNotFoundException){}
        }
        protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);DarkCaption(Handle);}
        protected override void OnLoad(EventArgs e){
            ApplyPalette(this);base.OnLoad(e);
            var work=Screen.FromControl(this).WorkingArea;
            if(Height>work.Height-12||Width>work.Width-12){
                AutoScroll=true;
                Size=new Size(Math.Min(work.Width-10,Width+SystemInformation.VerticalScrollBarWidth+2),
                    Math.Min(work.Height-10,Height));
                CenterToScreen();
            }
        }
        static void ApplyPalette(Control parent){
            foreach(Control item in parent.Controls){
                var link=item as LinkLabel;
                if(link!=null){link.LinkColor=accent;link.ActiveLinkColor=Color.White;link.VisitedLinkColor=accent;}
                var box=item as ComboBox;
                if(box!=null)box.FlatStyle=FlatStyle.Flat;
                if(item is TextBoxBase||box!=null||item is ListBox||item is ListView||item is NumericUpDown){
                    item.BackColor=secondary;item.ForeColor=ink;
                }
                if(item.HasChildren)ApplyPalette(item);
            }
        }
        protected static Font Type(float size,bool strong=false) {return new Font(strong?"Segoe UI Semibold":"Segoe UI",size,GraphicsUnit.Point);}
        protected Surface(int h) {
            Font=Type(10); AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            Text="Space";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            BackColor=surface;ForeColor=ink;ClientSize=new Size(448,h);
            StartPosition=FormStartPosition.CenterScreen; FormBorderStyle=FormBorderStyle.FixedSingle;
            MaximizeBox=false;DoubleBuffered=true;
            var top=new Panel{Bounds=new Rectangle(0,0,448,92),BackColor=Color.FromArgb(17,30,61)};
            top.Paint+=delegate(object o,PaintEventArgs e) {
                var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;g.ScaleTransform(top.Width/448f,top.Height/92f);
                using(var grad=new LinearGradientBrush(new Rectangle(291,14,145,145),Color.FromArgb(99,191,255),Color.FromArgb(46,45,165),65f))
                    g.FillEllipse(grad,291,14,145,145);
                g.TranslateTransform(364,78);g.RotateTransform(-22);
                using(var pen=new Pen(Color.FromArgb(180,198,231,255),2))g.DrawArc(pen,-116,-25,232,50,-32,241);
                g.ResetTransform();
            };
            Controls.Add(top);
            var title=LabelAt("Space",26,13,205,40,22,true);title.Parent=top;title.BackColor=Color.Transparent;title.ForeColor=Color.White;
            var about=new LinkLabel{Bounds=new Rectangle(28,56,255,23),Text="О приложении и WinFsp  ↗",LinkColor=Color.FromArgb(191,211,255),BackColor=Color.Transparent,Font=Type(9),LinkBehavior=LinkBehavior.HoverUnderline};
            about.LinkClicked+=delegate{
                if(MessageBox.Show("Space "+Installation.Version+"   ·   MIT\r\n\r\nWinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos\r\nWinFsp 2.2   ·   GPLv3 с исключением для FLOSS\r\nhttps://github.com/winfsp/winfsp\r\n\r\nОткрыть страницу WinFsp?","О приложении",MessageBoxButtons.YesNo)==DialogResult.Yes) Program.Open("https://github.com/winfsp/winfsp");
            };top.Controls.Add(about);
        }
        protected Label LabelAt(string text,int x,int y,int w,int h,float size=10,bool strong=false) {
            var c=new Label{Bounds=new Rectangle(x,y,w,h),Text=text,Font=Type(size,strong),ForeColor=strong?ink:muted,TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false,AutoEllipsis=true};Controls.Add(c);return c;
        }
        protected Button Btn(string text,int x,int y,int w,bool primary=false) {
            var b=new OrbitButton{Bounds=new Rectangle(x,y,w,42),Text=text,Font=Type(10,true),Cursor=Cursors.Hand,BackColor=primary?blue:secondary,ForeColor=primary?Color.White:ink,FlatStyle=FlatStyle.Flat};
            b.FlatAppearance.BorderSize=0;Controls.Add(b);return b;
        }
        internal static string Letter(string desired) {
            var used=Environment.GetLogicalDrives().Select(d=>d.Substring(0,1).ToUpperInvariant()).ToList();
            using(var net=Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Network")) if(net!=null) used.AddRange(net.GetSubKeyNames());
            if(!String.IsNullOrEmpty(desired) && !used.Contains(desired))return desired;
            for(char c='D';c<='Z';c++)if(!used.Contains(c.ToString()))return c.ToString();
            throw new Exception("Нет свободной буквы диска.");
        }
    }

    internal sealed class Welcome:Surface {
        readonly System.Threading.CancellationTokenSource close=new System.Threading.CancellationTokenSource();
        TextBox Input(string caption, string value, int y, bool locked, bool masked) {
            LabelAt(caption,26,y,398,23,10,true);
            var field=new TextBox{Bounds=new Rectangle(28,y+25,391,31),Text=value??"",AccessibleName=caption,
                UseSystemPasswordChar=masked,Font=Type(12),ReadOnly=locked,TabStop=!locked,
                BackColor=secondary,ForeColor=ink};
            Controls.Add(field);
            return field;
        }
        public Welcome(Profile p, bool change=false,bool another=false):base(523){
            if(!change&&!another)p.drive=Letter(p.drive);
            LabelAt(change?"Войти заново":another?"Новое подключение":"Подключить диск "+p.drive+":",24,105,407,38,16,true);
            var server=Input(change?"Сервер":"Адрес сервера или ссылка Space",p.server,150,change,false);
            server.MaxLength=4096;
            var login=Input("Логин",p.username,215,change,false);
            var field=Input("Пароль","",279,false,true);
            var credentials=Controls.Cast<Control>().Where(c=>c.Top>=215&&c.Top<332).ToArray();
            const string explain="В браузере войдите в Space и подтвердите подключение этого компьютера.";
            var intro=LabelAt(explain,26,221,394,50,10);
            var code=LabelAt("",26,271,395,55,22,true);
            code.ForeColor=accent;
            var info=LabelAt("",26,340,398,60);
            var submit=Btn("",28,405,391,true);AcceptButton=submit;
            var toggle=new LinkLabel{Bounds=new Rectangle(27,456,change?395:222,26),LinkColor=accent,Font=Type(10),TextAlign=ContentAlignment.MiddleCenter};
            Controls.Add(toggle);
            var other=new LinkLabel{Bounds=new Rectangle(251,456,170,26),Text="Другой сервер",Visible=!change,LinkColor=accent,Font=Type(10),TextAlign=ContentAlignment.MiddleCenter};
            Controls.Add(other);
            LabelAt("Доступ сохраняется в вашем профиле Windows.",26,486,398,23,9);
            bool password=false,switchRequested=false,chooseServer=false;
            System.Threading.CancellationTokenSource attempt=null;
            Action show=delegate{
                foreach(var c in credentials)c.Visible=password;
                intro.Visible=code.Visible=!password;code.Text="";intro.Text=explain;
                submit.Text=password?"Подключить":"Войти через браузер";
                toggle.Text=password?"Войти через браузер":"Войти по логину и паролю";
                info.ForeColor=muted;
                info.Text=!File.Exists(Program.Driver)?"Windows попросит разрешить установку драйвера WinFsp.":
                    change?"Войдите под тем же логином. Изменится только способ входа на этом компьютере.":
                    another?"После входа Space переподключит диск. Можно вернуться через меню «Серверы и аккаунты».":"Диск будет подключаться при входе в Windows.";
            };
            show();
            Action clearServer=delegate{
                password=false;server.Clear();login.Clear();field.Clear();show();server.Focus();
            };
            other.LinkClicked+=delegate{
                if(attempt!=null){chooseServer=true;other.Enabled=toggle.Enabled=false;attempt.Cancel();return;}
                clearServer();
            };
            toggle.LinkClicked+=delegate{
                if(attempt!=null){switchRequested=true;other.Enabled=toggle.Enabled=false;attempt.Cancel();return;}
                password=!password;show();
                if(password){if(change)field.Focus();else login.Focus();}
                else{field.Clear();submit.Focus();}
            };
            FormClosed+=delegate{close.Cancel();close.Dispose();};
            submit.Click+=async delegate {
                string address;
                try{address=change?p.server:AccountApi.Address(server.Text);}
                catch(InvalidDataException e){info.ForeColor=error;info.Text=e.Message;server.Focus();return;}
                server.Text=address;
                string name=change?p.username:login.Text.Trim();
                string pw=field.Text;
                if(String.IsNullOrWhiteSpace(address)){server.Focus();return;}
                if(password&&String.IsNullOrWhiteSpace(name)){login.Focus();return;}
                if(password&&pw.Length==0){field.Focus();return;}
                server.Enabled=login.Enabled=field.Enabled=submit.Enabled=toggle.Enabled=other.Enabled=false;
                info.ForeColor=muted;info.Text=password?"Проверяем доступ…":"Открываем браузер…";
                var temp=new Profile{server=address,username=change?p.username:"",drive=p.drive};
                try{
                    AccountInfo account;
                    if(password){
                        account=await Task.Run(delegate{
                            var result=AccountApi.Fetch(address,name,pw,change && p.capacityBytes>0);
                            new Dav(address,name,pw).List("/");
                            return result;
                        });
                        temp.secret=Program.Protect(pw);temp.username=name;
                    }else{
                        using(var token=System.Threading.CancellationTokenSource.CreateLinkedTokenSource(close.Token)){
                            attempt=token;toggle.Enabled=other.Enabled=true;
                            try{
                                account=await BrowserLogin.Connect(temp,address,token.Token,delegate(string digits){
                                    if(IsDisposed||Disposing)return;
                                    intro.Text="Введите этот код в браузере на этом компьютере.";
                                    code.Text=digits;
                                    info.Text="Ждём подтверждения в браузере…";
                                });
                                token.Token.ThrowIfCancellationRequested();
                            }finally{attempt=null;if(!IsDisposed&&!Disposing)toggle.Enabled=other.Enabled=false;}
                        }
                        if(account==null||(change&&temp.username!=p.username))
                            throw new UnauthorizedAccessException("Войдите на сервер под тем же логином.");
                    }
                    if(IsDisposed||Disposing)return;
                    if(!File.Exists(Program.Driver)){
                        info.Text="Устанавливаем драйвер…";
                        await Task.Run(delegate{Program.InstallDriver();});
                    }
                    if(IsDisposed||Disposing)return;
                    p.secret=temp.secret;p.server=temp.server;p.username=temp.username;
                    if(account!=null)p.Apply(account);
                    field.Clear();DialogResult=DialogResult.OK;Close();
                }catch(Exception e){
                    if(IsDisposed||Disposing)return;
                    server.Enabled=login.Enabled=field.Enabled=submit.Enabled=toggle.Enabled=other.Enabled=true;
                    if(chooseServer){chooseServer=false;clearServer();return;}
                    if(switchRequested){
                        switchRequested=false;password=true;show();
                        if(change)field.Focus();else login.Focus();
                        return;
                    }
                    if(password&&e.Message==AccountApi.BrowserRequired){password=false;field.Clear();show();}
                    code.Text="";intro.Text=explain;info.ForeColor=error;info.Text=e.Message;
                    if(password){field.Focus();field.SelectAll();}else submit.Focus();
                }
            };
            Shown+=delegate{
                if(server.TextLength==0)server.Focus();
                else{submit.Focus();if(Program.BrowserRequested){Program.BrowserRequested=false;submit.PerformClick();}}
            };
        }
    }

    // Only the notification icon and message loop live for the lifetime of the mount.
    internal sealed partial class Dashboard:ApplicationContext {
        Profile p; Storage storage; SpaceFs fs; FileSystemHost host;
        NotifyIcon tray; ContextMenuStrip menu;
        ToolStripMenuItem passwords;
        DrivePanel panel; Transfers transfers;
        ChangeFeed feed;
        OfflineStore offline;
        LanShare lan;
        readonly Timer timer=new Timer{Interval=400};
        bool exiting,starting,firstOpen,wasBusy,editing;
        DateTime trimAfter=DateTime.UtcNow.AddSeconds(25);
        string mountedHint;
        DateTime retry=DateTime.MinValue;
        string warning="";
        internal Dashboard(Profile profile,bool showDisk){
            TransferLimits.Load(Program.Root);
            p=profile;firstOpen=showDisk;
            Installation.UpdateState=Updater.ForServer(p.server)?"idle":"manual";
            tray=new NotifyIcon{Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath),Text="Space",Visible=true};
            tray.MouseClick+=delegate(object sender,MouseEventArgs e){
                if(e.Button==MouseButtons.Left)ShowPanel();
                if(e.Button==MouseButtons.Right)ShowOptions();
            };
            tray.BalloonTipClicked+=delegate{if(!OpenActivity())ShowPanel();};
            timer.Tick+=delegate{Tick();};timer.Start();
            if(!Program.Quiet&&!firstOpen)ShowPanel();
        }
        void ShowTransfers(){
            WakeEco();
            if(storage==null){ShowPanel();return;}
            if(transfers==null||transfers.IsDisposed){
                var window=transfers=new Transfers(storage,fs,ShareFile,ShowLimits,
                    ()=>checking==null&&!Updater.RollbackRequested&&!SendingBusy&&!editing&&!starting&&!exiting&&host!=null&&!storage.Offline&&(offline==null||!offline.Busy)&&(lan==null||!lan.Active),
                    ()=>ShowSend(null),()=>SendQueue.Display);
                window.FormClosed+=delegate{if(transfers==window)transfers=null;};
            }
            transfers.Show();transfers.Activate();
        }
        void ShowLimits(){
            if(editing||exiting)return;
            editing=true;
            try{
                using(var dialog=new TransferSettings()){
                    if(dialog.ShowDialog()==DialogResult.OK && storage!=null)storage.ApplyCacheLimit();
                }
            }finally{editing=false;}
        }
        void ShowOffline(string path=null){
            if(storage==null||offline==null||lan==null){ShowPanel();return;}
            if(editing||exiting)return;
            editing=true;
            try{
                using(var dialog=new OfflinePanel(p.drive,fs,offline,lan,path))dialog.ShowDialog();
                if(storage!=null&&storage.Offline){
                    fs.View=new WorkspaceView(offline.Folders,offline.Owner);
                    storage.Refresh();
                }
            }finally{editing=false;}
        }
        void Pause(){
            if(storage==null)return;
            try{storage.Paused=!storage.Paused;}catch(Exception e){Note("Передачи",e.Message);}
        }
        void ShowOptions(){
            WakeEco();
            if(menu!=null)menu.Dispose();
            menu=new ContextMenuStrip();
            menu.Items.Add("Открыть диск",null,delegate{Explore();});
            menu.Items.Add("Space Drop · Отправить файл",null,delegate{ShowSend(null);}).Enabled=host!=null;
            menu.Items.Add("Центр уведомлений",null,delegate{ShowInbox();}).Enabled=host!=null;
            menu.Items.Add("Значки статуса в Проводнике",null,delegate{OverlaySetup.Choose();});
            AddFavoriteMenu(menu);
            menu.Items.Add("Поиск по диску",null,delegate{SearchDisk();}).Enabled=host!=null&&!storage.Offline;
            menu.Items.Add("Передачи",null,delegate{ShowTransfers();});
            menu.Items.Add("Скорость и кеш",null,delegate{ShowLimits();});
            menu.Items.Add("Кеш на диске",null,delegate{CacheSettings();}).Enabled=host!=null;
            menu.Items.Add("Офлайн и локальная сеть",null,delegate{ShowOffline();}).Enabled=host!=null;
            AddEcoOption();
            if(storage!=null&&(storage.Busy||storage.Paused))
                menu.Items.Add(storage.Paused?"Продолжить отправку":"Приостановить отправку",null,delegate{Pause();});
            menu.Items.Add("Пространства",null,delegate{Program.Open("https://"+p.server+"/space/#spaces");});
            menu.Items.Add("Файлы и ссылки",null,delegate{Web();});
            if(p.owner){
                menu.Items.Add("Корзина",null,delegate{Program.Open("https://"+p.server+"/space/#trash");});
                menu.Items.Add("История изменений",null,delegate{Program.Open("https://"+p.server+"/space/#history");});
            }
            menu.Items.Add("Создать общую папку",null,delegate{Go("shared-create");});
            menu.Items.Add("Пригласить",null,delegate{Invite();}).Enabled=host!=null;
            menu.Items.Add("Уведомления по папкам",null,delegate{Alerts();}).Enabled=host!=null;
            if(p.owner)menu.Items.Add("Участники диска",null,delegate{Go("people");});
            menu.Items.Add("Обновить папки",null,delegate{if(storage!=null)storage.Refresh();retry=DateTime.MinValue;});
            menu.Items.Add(new ToolStripSeparator());
            var auto=new ToolStripMenuItem("Подключать при входе"){Checked=Program.Automatic(),CheckOnClick=true};
            auto.Click+=delegate{Program.Auto(auto.Checked);};menu.Items.Add(auto);
            if(!BrowserLogin.IsDevice(p)){
                passwords=new ToolStripMenuItem("Пароли");menu.Items.Add(passwords);
                passwords.DropDownOpening+=delegate{LoadPasswords();};
                AddPassword("Мой пароль",p.secret);
            }
            menu.Items.Add((Updater.ForServer(p.server)?"Проверить обновления · ":"Обновления вручную · ")+Installation.Version,null,delegate{StartCheck(true);});
            menu.Items.Add("Серверы и аккаунты",null,delegate{Profiles();});
            menu.Items.Add("Войти заново на этом ПК",null,delegate{Login();});
            menu.Items.Add("Отключить и выйти",null,delegate{ExitDrive();});
            menu.Show(Cursor.Position);
        }
        protected override void Dispose(bool disposing){
            if(disposing){
                exiting=true;timer.Stop();timer.Dispose();
                tray.Visible=false;tray.Icon.Dispose();tray.Dispose();
                if(menu!=null)menu.Dispose();
                if(panel!=null)panel.Dispose();
                Unmount();
            }
            base.Dispose(disposing);
        }
        void LoadPasswords(){
            passwords.DropDownItems.Clear();
            AddPassword("Мой пароль",p.secret);
            if(!p.owner||!String.Equals(p.server,Updater.Publisher,StringComparison.OrdinalIgnoreCase))return;
            string access=Path.Combine(Program.Root,"access.json");
            if(!File.Exists(access))return;
            try {
                var old=Program.Json.Deserialize<Dictionary<string,string>>(File.ReadAllText(access));
                if(old!=null)foreach(var item in old)
                    if(!String.Equals(item.Key,p.username,StringComparison.OrdinalIgnoreCase))
                        AddPassword("Начальный пароль · "+item.Key.Replace("&","&&"),item.Value);
            } catch {Note("Пароли","Не удалось прочитать локальный архив.");}
        }
        void AddPassword(string name,string blob){
            passwords.DropDownItems.Add(name,null,delegate{
                try {Clipboard.SetText(Program.Reveal(blob));Note("Пароль скопирован","После использования очистите буфер обмена.");}
                catch{MessageBox.Show("Не удалось скопировать пароль.","Space");}
            });
        }
        void Login(){
            if(starting||editing){Note("Подождите","Сейчас проверяем подключение.");return;}
            if(storage!=null && storage.Busy){Note("Идёт отправка","Дождитесь её завершения.");return;}
            var next=Program.Json.Deserialize<Profile>(Program.Json.Serialize(p));
            editing=true;
            try{
                using(var f=new Welcome(next,true)){
                    if(f.ShowDialog()!=DialogResult.OK)return;
                    if(storage!=null && storage.Busy){Note("Идёт отправка","Повторите вход после отправки.");return;}
                    next.drive=p.drive;Program.Save(next);p=next;
                    if(panel!=null)panel.Close();
                    Unmount();retry=DateTime.MinValue;
                }
            }catch(Exception e){Note("Не удалось обновить пароль",e.Message);}
            finally{editing=false;}
        }
        void ShowPanel(){
            WakeEco();
            if(editing||exiting)return;
            if(panel==null||panel.IsDisposed){
                var window=panel=new DrivePanel(p);
                window.Search.Click+=delegate{SearchDisk();};
                window.Locate+=Locate;
                window.UpdateLink.LinkClicked+=delegate{StartCheck(true);};
                window.Options.Click+=delegate{ShowOptions();};
                window.OfflineButton.Click+=delegate{ShowOffline();};
                window.Explorer.Click+=delegate{Explore();};
                window.CreateFolder.Click+=delegate{Go("shared-create");};
                window.Invite.Click+=delegate{Invite();};
                window.Transfers.Click+=delegate{ShowTransfers();};
                window.Alerts.Click+=delegate{ShowInbox();};
                window.FormClosed+=delegate{if(panel==window)panel=null;};
                window.Deactivate+=delegate{
                    if(window.IsDisposed||window.Disposing||!window.IsHandleCreated||editing||exiting)return;
                    window.BeginInvoke((Action)delegate{
                        if(!window.IsDisposed&&window.CanDismiss&&!editing&&!window.ContainsFocus&&
                            (menu==null||!menu.Visible))window.Close();
                    });
                };
            }
            panel.Show();panel.WindowState=FormWindowState.Normal;panel.Place();panel.Activate();UpdatePanel();
        }
        void UpdatePanel(){
            if(panel==null||panel.IsDisposed||!panel.Visible)return;
            bool connected=host!=null&&storage!=null;
            string message=warning.Length>0?warning:storage==null?"Проверяем сервер":storage.Status;
            if(warning.Length==0&&storage!=null&&!storage.Busy&&offline!=null&&offline.Busy)
                message=offline.Status;
            panel.Badge(notices==null?0:notices.unread);
            panel.Render(connected,starting,connected&&storage.Offline,connected?storage.Used:0,
                message,connected&&storage.Busy?storage.Percent:-1,warning.Length>0,
                connected?DownloadRate():"",connected?Activity():null,connected?Online():null,
                fs==null?null:fs.View,Updater.ForServer(p.server)?updateStatus:"Обновления вручную");
        }
        void Go(string anchor,string path=null){
            if(path!=null)anchor+="/"+Uri.EscapeDataString(path.TrimStart('/'));
            Program.Open("https://"+p.server+"/space/#"+anchor);
        }
        void Invite(){
            var sources=(p.folders??new FolderQuota[0]).Where(f=>String.IsNullOrEmpty(f.workspaceId)).ToArray();
            if(sources.Length==0){Go(p.owner?"people":"files");return;}
            if(sources.Length==1){Go("shared-invite",sources[0].name);return;}
            if(editing||exiting)return;
            editing=true;
            try{
                using(var dialog=new FolderChooser(sources,fs==null?null:fs.View,null,null))
                    if(dialog.ShowDialog()==DialogResult.OK)Go("shared-invite",dialog.Chosen);
            }finally{editing=false;}
        }
        void Alerts(){
            if(editing||exiting||fs==null||p.folders==null)return;
            editing=true;
            try{
                using(var dialog=new FolderChooser(p.folders,fs.View,Muted,SetMuted))dialog.ShowDialog();
            }finally{editing=false;}
        }
        void Explore(){WakeEco();if(host!=null)Program.Open(p.drive+@":\");else ShowPanel();}
        void Web(){Program.Open("https://"+p.server+"/space/");}
        void Note(string title,string body){activityTarget=null;tray.ShowBalloonTip(3800,title,body,ToolTipIcon.Info);}
        void ExitDrive(){
            if(SendingBusy&&MessageBox.Show("Сейчас работает Space Drop. Прервать отправку и выйти?","Space",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            if(storage!=null && storage.Busy){
                if(!storage.Paused&&String.IsNullOrEmpty(storage.Error)){Note("Есть неотправленные файлы","Откройте Space и дождитесь завершения.");ShowPanel();return;}
                if(MessageBox.Show("На диске остались неотправленные изменения. Закройте открытые файлы. Готовые файлы останутся в очереди до следующего запуска. Выйти?","Space",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            }
            exiting=true;ExitThread();
        }
        void Unmount(){
            WakeEco();
            StopInbox();
            StopSending();
            ResetCollaboration();
            StopActivity();
            if(bridge!=null){bridge.Dispose();bridge=null;}
            if(feed!=null){feed.Dispose();feed=null;}
            if(lan!=null){lan.Dispose();lan=null;}
            if(transfers!=null){transfers.Close();transfers=null;}
            if(host!=null){host.Unmount();host.Dispose();host=null;}
            if(storage!=null){storage.Dispose();storage=null;}
            if(offline!=null){offline.Dispose();offline=null;}
            fs=null;
        }
        void Tick(){
            if(exiting)return;
            TransferLimits.Refresh();
            if(menu!=null&&!menu.Visible&&!editing){menu.Dispose();menu=null;passwords=null;}
            if(Updater.RollbackRequested && !starting && !editing && (fs==null||fs.ReserveUpdate())){
                exiting=true;ExitThread();return;
            }
            if(Program.Signal.WaitOne(0)){if(feed!=null)feed.RefreshNow();ShowPanel();}
            PollUpdates();
            PollActivity();
            PollCollaboration();
            PollInbox();
            if(exiting)return;
            if(host==null && !editing && !starting && DateTime.UtcNow>=retry){Mount();return;}
            if(host==null){UpdatePanel();return;}
            string err=storage.Error;
            if(err.Length==0)err=fs.LastError;
            if(err.Length==0&&feed!=null)err=feed.Error;
            bool busy=storage.Busy;
            bool visible=panel!=null&&!panel.IsDisposed&&panel.Visible;
            PollEco(visible);
            timer.Interval=busy||visible?400:eco.Sleeping?2000:1200;
            if(!busy&&DateTime.UtcNow>=trimAfter){
                storage.TrimIdle();
                if(fs!=null)fs.Buffers.Trim();
                trimAfter=DateTime.UtcNow.AddSeconds(25);
            }
            if(wasBusy && !busy && err.Length==0)Note("Очередь пуста","Обработка файлов завершена.");
            if(err.Length>0 && err!=warning)Note("Проверьте передачу",err);
            warning=err;wasBusy=busy;
            string hint=storage.Offline?"Space · Без сети · Только чтение":busy?"Space · "+storage.Status:eco.Sleeping?mountedHint+" · Экономичный режим":mountedHint;
            if(hint.Length>62)hint=hint.Substring(0,62);
            if(tray.Text!=hint)tray.Text=hint;
            UpdatePanel();
        }
        async void Mount(){
            starting=true;
            try {
                string password=Program.Reveal(p.secret);
                var dav=new Dav(p.server,p.username,password);
                string cache=p.Cache();
                var local=await Task.Run(()=>new OfflineStore(cache,dav));
                if(exiting){local.Dispose();return;}
                offline=local;
                bool disconnected=false;
                AccountInfo account=await Task.Run(delegate{
                    try{
                        var result=AccountApi.Fetch(p.server,p.username,password,true);
                        if(result!=null)local.Authorize(result.folders,result.owner);
                        dav.List("/");
                        return result;
                    }catch(UnauthorizedAccessException){local.RevokeAll();throw;}
                    catch(DavException e){
                        if(e.Code==401||e.Code==403)local.RevokeAll();
                        if(!Storage.TransportFailure(e)||local.Folders.Length==0)throw;
                        local.Disconnect();
                        disconnected=true;
                        return null;
                    }
                });
                if(exiting)return;
                if(account!=null){
                    bool changed=account.capacityBytes!=p.capacityBytes;
                    p.Apply(account);
                    if(changed)Program.Save(p);
                }
                warning="";
                string letter=Surface.Letter(p.drive);
                var roots=disconnected?local.Folders:p.folders;
                lan=new LanShare(p.server,p.username,password,local);
                storage=new Storage(dav,cache,local,disconnected);
                  storage.OnConflict=NotifyConflict;
                storage.ReadLan=lan.TryRead;
                storage.ChangedFolders(roots,disconnected);
                fs=new SpaceFs(storage,p.capacityBytes){View=new WorkspaceView(roots,disconnected?local.Owner:p.owner)};
                var mounted=fs;
                storage.OnDisconnected=folders=>mounted.View=new WorkspaceView(folders,local.Owner);
                host=new FileSystemHost(fs);
                int rc=host.Mount(letter+":",null,true,0);
                if(rc<0)throw new IOException("WinFsp не подключил том. Код "+rc.ToString("X8"));
                if(p.drive!=letter){p.drive=letter;Program.Save(p);}
                mountedHint="Space ("+letter+":)";
                if(Updater.Trial){
                    await Task.Run(delegate{Directory.GetFileSystemEntries(letter+@":\");});
                    if(exiting)return;
                    Updater.Healthy();
                }
                try{bridge=new ExplorerBridge(letter,storage,fs,p.owner,RunCommand,IsFavorite,EditorFor);}catch(Exception){Note("Меню Проводника недоступно","Откройте настройки Space через значок рядом с часами.");}
                feed=new ChangeFeed(p,storage,fs);
                StartActivity();
                StartSending();
                StartInbox();
                string log=Path.Combine(Program.Root,"mount-error.txt");
                try{File.Delete(log);}catch(IOException){}
                if(firstOpen){firstOpen=false;Explore();}
            } catch(Exception e) {
                if(exiting)return;
                Unmount();
                if(Updater.Trial){exiting=true;ExitThread();return;}
                retry=DateTime.UtcNow.AddSeconds(20);
                if(warning!=e.Message){Note("Space",e.Message);warning=e.Message;}
                File.WriteAllText(Path.Combine(Program.Root,"mount-error.txt"),DateTime.Now.ToString("s")+" "+e.Message);
            } finally {starting=false;}
        }
    }
}
