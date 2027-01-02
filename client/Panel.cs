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
        protected internal static readonly Color ink=Color.FromArgb(250,250,250),muted=Color.FromArgb(198,198,198),
            primaryFill=Color.FromArgb(96,205,255),secondary=Color.FromArgb(52,52,52),accent=Color.FromArgb(117,215,255),
            success=Color.FromArgb(149,219,167),onPrimary=Color.FromArgb(0,19,29),selected=Color.FromArgb(55,61,65),
            surface=Color.FromArgb(32,32,32),card=Color.FromArgb(39,39,39),error=Color.FromArgb(255,153,164),
            divider=Color.FromArgb(61,61,61),hoverFill=Color.FromArgb(63,63,63),disabled=Color.FromArgb(159,159,159),
            primaryHover=Color.FromArgb(87,189,235),primaryPressed=Color.FromArgb(80,169,209);
        readonly Panel top;
        bool styled;
        protected float ScaleFactor {get{return top.Width/448f;}}
        protected override void OnLoad(EventArgs e){
            if(!styled){
                styled=true;
                SuspendLayout();
                int shift=(int)Math.Round(24*ScaleFactor);
                foreach(Control item in Controls)if(item!=top)item.Top-=shift;
                ClientSize=new Size(ClientSize.Width,ClientSize.Height-shift);
                ApplyPalette(this);
                ResumeLayout();
            }
            base.OnLoad(e);
            var work=Screen.FromControl(this).WorkingArea;
            if(Height>work.Height-12||Width>work.Width-12){
                AutoScroll=true;
                Size=new Size(Math.Min(work.Width-10,Width+SystemInformation.VerticalScrollBarWidth+2),
                    Math.Min(work.Height-10,Height));
                CenterToScreen();
            }
        }
        void ApplyPalette(Control parent){
            foreach(Control item in parent.Controls){
                var link=item as LinkLabel;
                if(link!=null){link.LinkColor=accent;link.ActiveLinkColor=ink;link.VisitedLinkColor=accent;link.DisabledLinkColor=disabled;}
                var box=item as ComboBox;
                if(box!=null)box.FlatStyle=FlatStyle.Flat;
                if(item is TextBoxBase||box!=null||item is ListBox||item is ListView||item is NumericUpDown){
                    var list=item as ListBox;
                    item.BackColor=list==null?secondary:list.DrawMode==DrawMode.Normal?card:surface;item.ForeColor=ink;
                }
                var input=item as TextBox;
                if(input!=null&&parent==this&&!input.Multiline){
                    input.BorderStyle=BorderStyle.None;input.BackColor=secondary;
                    int pad=(int)(12*ScaleFactor);
                    input.SetBounds(input.Left+pad,input.Top+(int)(4*ScaleFactor),input.Width-pad*2,input.Height);
                    input.Enter+=RefreshInput;input.Leave+=RefreshInput;input.VisibleChanged+=RefreshInput;
                }
                if(item.HasChildren)ApplyPalette(item);
            }
        }
        void RefreshInput(object sender,EventArgs e){
            var input=(TextBox)sender;
            input.BackColor=input.Focused?card:secondary;
            var r=input.Bounds;
            r.Inflate((int)(16*ScaleFactor),(int)(10*ScaleFactor));
            Invalidate(r);
        }
        protected override void OnPaint(PaintEventArgs e){
            base.OnPaint(e);
            var g=e.Graphics;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            float s=ScaleFactor;
            foreach(Control item in Controls){
                var field=item as TextBox;
                if(field==null||!field.Visible||field.Multiline)continue;
                var r=(RectangleF)field.Bounds;
                r.Inflate(12*s,7*s);
                Artwork.Field(g,r,s,field.BackColor,field.Focused);
            }
        }
        protected static Font Type(float size,bool strong=false) {return new Font(strong?"Segoe UI Semibold":"Segoe UI",size,GraphicsUnit.Point);}
        protected Surface(int h) {
            Font=Type(10); AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            Text="Veldisk";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            BackColor=surface;ForeColor=ink;ClientSize=new Size(448,h);
            StartPosition=FormStartPosition.CenterScreen; FormBorderStyle=FormBorderStyle.FixedSingle;
            MaximizeBox=false;DoubleBuffered=true;
            top=new Panel{Bounds=new Rectangle(0,0,448,64),BackColor=surface};
            top.Paint+=delegate(object o,PaintEventArgs e) {
                float s=ScaleFactor;
                Brand.Draw(e.Graphics,new RectangleF(25*s,16*s,32*s,32*s));
                using(var pen=new Pen(divider))e.Graphics.DrawLine(pen,26*s,top.Height-1,top.Width-26*s,top.Height-1);
            };
            Controls.Add(top);
            var title=LabelAt("Veldisk",63,10,110,42,14,true);title.Parent=top;
            var about=new LinkLabel{Bounds=new Rectangle(185,19,235,26),Text=Lang.T("О приложении  ↗", "About  ↗"),
                TextAlign=ContentAlignment.MiddleRight,LinkColor=accent,Font=Type(9.5f),LinkBehavior=LinkBehavior.HoverUnderline};
            about.LinkClicked+=delegate{
                if(MessageBox.Show("Veldisk "+Installation.Version+Lang.T("   ·   MIT\r\n\r\nWinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos\r\nWinFsp 2.2   ·   GPLv3 с исключением для FLOSS\r\nhttps://github.com/winfsp/winfsp\r\n\r\nОткрыть страницу WinFsp?", "   ·   MIT\r\n\r\nWinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos\r\nWinFsp 2.2   ·   GPLv3 with FLOSS exception\r\nhttps://github.com/winfsp/winfsp\r\n\r\nOpen the WinFsp website?"),Lang.T("О приложении", "About"),MessageBoxButtons.YesNo)==DialogResult.Yes) Program.Open("https://github.com/winfsp/winfsp");
            };top.Controls.Add(about);
            Backdrop.Attach(this);
        }
        protected Label LabelAt(string text,int x,int y,int w,int h,float size=10,bool strong=false) {
            var c=new Label{Bounds=new Rectangle(x,y,w,h),Text=text,Font=Type(size,strong),ForeColor=strong?ink:muted,TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false,AutoEllipsis=true};Controls.Add(c);return c;
        }
        protected Button Btn(string text,int x,int y,int w,bool primary=false) {
            var b=new ActionButton{Bounds=new Rectangle(x,y,w,42),Text=text,Font=Type(10,primary),Cursor=Cursors.Hand,BackColor=primary?primaryFill:secondary,ForeColor=primary?onPrimary:ink,FlatStyle=FlatStyle.Flat};
            b.FlatAppearance.BorderSize=0;Controls.Add(b);return b;
        }
        protected ListBox Choices(string caption, Rectangle bounds, int rowHeight, bool multiple)
        {
            var list = new ListBox {
                Bounds = bounds, BorderStyle = BorderStyle.None, IntegralHeight = false, AccessibleName = caption,
                SelectionMode = multiple ? SelectionMode.MultiSimple : SelectionMode.One,
                DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = rowHeight, Font = Type(10, true), Cursor = Cursors.Hand
            };
            list.DrawItem += DrawChoice;
            Load += delegate {
                list.ItemHeight = (int)Math.Round(rowHeight * ScaleFactor);
                if (list.HorizontalScrollbar)
                    foreach (string text in list.Items)
                        list.HorizontalExtent = Math.Max(list.HorizontalExtent,
                            TextRenderer.MeasureText(text, list.Font).Width + (int)(56 * ScaleFactor));
            };
            Controls.Add(list);
            return list;
        }

        void DrawChoice(object sender, DrawItemEventArgs e)
        {
            var list = (ListBox)sender;
            if (e.Index < 0 || e.Index >= list.Items.Count) return;
            var g = e.Graphics;
            var r = e.Bounds;
            float s = ScaleFactor;
            bool active = (e.State & DrawItemState.Selected) != 0;
            Artwork.Row(g, r, active ? selected : card);
            if ((e.State & DrawItemState.Focus) != 0 && list.Focused)
                using (var outline = Artwork.Rounded(new RectangleF(r.X + 1, r.Y + 3, r.Width - 3, r.Height - 6), 5*s))
                using (var pen = new Pen(accent, s)) g.DrawPath(pen, outline);
            float x = r.Left + 14*s, y = r.Top + r.Height/2f - 9*s;
            if (list.SelectionMode == SelectionMode.One) {
                Artwork.Glyph(g, active ? accent : muted, "folder", x, y, 18*s);
            } else if (active) {
                Artwork.Fill(g, primaryFill, x, y, 18*s, 18*s, 4*s);
                using (var pen = new Pen(onPrimary, 2*s))
                    g.DrawLines(pen, new[] { new PointF(x+4*s, y+9*s), new PointF(x+8*s, y+13*s), new PointF(x+14*s, y+5*s) });
            } else {
                using (var box = Artwork.Rounded(new RectangleF(x+s, y+s, 16*s, 16*s), 3*s))
                using (var pen = new Pen(muted, 1.4f*s)) g.DrawPath(pen, box);
            }
            r.X += (int)(42*s);
            r.Width -= (int)(56*s);
            TextRenderer.DrawText(g, (string)list.Items[e.Index], list.Font, r, ink,
                TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        internal static string Letter(string desired) {
            var used=Environment.GetLogicalDrives().Select(d=>d.Substring(0,1).ToUpperInvariant()).ToList();
            using(var net=Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Network")) if(net!=null) used.AddRange(net.GetSubKeyNames());
            if(!String.IsNullOrEmpty(desired) && !used.Contains(desired))return desired;
            for(char c='D';c<='Z';c++)if(!used.Contains(c.ToString()))return c.ToString();
            throw new Exception(Lang.T("Нет свободной буквы диска.", "No free drive letters."));
        }
    }

    internal sealed class Welcome:Surface {
        readonly System.Threading.CancellationTokenSource close=new System.Threading.CancellationTokenSource();
        TextBox Input(string caption, string value, int y, bool locked, bool masked, List<Control> group=null) {
            var label=LabelAt(caption,26,y,398,23,10,true);
            var field=new TextBox{Bounds=new Rectangle(26,y+29,396,31),Text=value??"",AccessibleName=caption,
                UseSystemPasswordChar=masked,Font=Type(11),ReadOnly=locked,TabStop=!locked,
                BackColor=secondary,ForeColor=ink};
            Controls.Add(field);
            if(group!=null){group.Add(label);group.Add(field);}
            return field;
        }
        public Welcome(Profile p, bool change=false,bool another=false,bool allowLanguage=false):base(441){
            if(!change&&!another)p.drive=Letter(p.drive);
            LabelAt(change?Lang.T("Войти заново", "Sign in again"):another?Lang.T("Новое подключение", "New connection"):Lang.T("Подключить диск ", "Connect drive ")+p.drive+":",24,105,allowLanguage?296:407,38,18,true);
            var server=Input(change?Lang.T("Сервер", "Server"):Lang.T("Адрес сервера или ссылка Veldisk", "Server address or Veldisk link"),p.server,150,change,false);
            server.MaxLength=4096;
            var credentials=new List<Control>();
            var login=Input(Lang.T("Логин", "Username"),p.username,223,change,false,credentials);
            var field=Input(Lang.T("Пароль", "Password"),"",295,false,true,credentials);
            string explain=Lang.T("Войдите в браузере и подтвердите подключение этого компьютера.", "Sign in through your browser to approve this PC.");
            var intro=LabelAt(explain,25,224,398,43,10);
            var code=LabelAt("",26,269,396,51,21,true);
            code.ForeColor=success;code.TextAlign=ContentAlignment.MiddleCenter;
            var info=LabelAt("",25,267,398,50,9.5f);
            var submit=Btn("",26,324,396,true);AcceptButton=submit;
            var toggle=new LinkLabel{Bounds=new Rectangle(27,374,change?395:222,26),LinkColor=accent,Font=Type(10),TextAlign=change?ContentAlignment.MiddleCenter:ContentAlignment.MiddleLeft,LinkBehavior=LinkBehavior.HoverUnderline};
            Controls.Add(toggle);
            var other=new LinkLabel{Bounds=new Rectangle(251,374,170,26),Text=Lang.T("Другой сервер", "Other server"),Visible=!change,LinkColor=accent,Font=Type(10),TextAlign=ContentAlignment.MiddleRight,LinkBehavior=LinkBehavior.HoverUnderline};
            Controls.Add(other);
            var saved=LabelAt(Lang.T("Доступ сохраняется в профиле Windows.", "Access is saved in your Windows profile."),25,405,398,23,9);
            bool offerGuest=allowLanguage&&!change&&!another;
            var importSettings=new LinkLabel{Bounds=new Rectangle(26,401,offerGuest?180:395,28),Text=Lang.T("Импорт настроек","Import settings"),
                Visible=!change,LinkColor=accent,Font=Type(10),TextAlign=ContentAlignment.MiddleLeft,LinkBehavior=LinkBehavior.HoverUnderline};
            Controls.Add(importSettings);
            System.Threading.CancellationTokenSource attempt=null;
            var guest=new LinkLabel{Bounds=new Rectangle(208,401,213,28),Text=GuestSession.Caption,
                Visible=offerGuest,LinkColor=accent,Font=Type(10),TextAlign=ContentAlignment.MiddleRight,LinkBehavior=LinkBehavior.HoverUnderline};
            Controls.Add(guest);
            guest.LinkClicked+=delegate{
                if(!offerGuest||!submit.Enabled||attempt!=null)return;
                using(var session=new GuestSession(server.Text,Program.TryOpen)){
                    if(session.ShowDialog(this)!=DialogResult.OK)return;
                }
                field.Clear();
                DialogResult=DialogResult.Cancel;
                Close();
            };
            saved.Visible=change;
            PortableProfileData imported=null;
            bool password=false,switchRequested=false,chooseServer=false;
            if(allowLanguage){
                var language=new LinkLabel{Bounds=new Rectangle(325,110,96,30),Text=Lang.T("English","Русский"),
                    LinkColor=accent,Font=Type(10),TextAlign=ContentAlignment.MiddleRight,LinkBehavior=LinkBehavior.HoverUnderline};
                language.LinkClicked+=delegate{
                    if(!submit.Enabled&&attempt==null)return;
                    if(!change)Lang.SwitchForSession();
                    else if(!Lang.Save(Program.Root,!Lang.English)){
                        MessageBox.Show(Lang.T("Не удалось сохранить язык.","Could not save your language."),"Veldisk");
                        return;
                    }
                    p.server=server.Text;
                    p.username=login.Text;
                    if(attempt!=null)attempt.Cancel();
                    DialogResult=DialogResult.Retry;
                    Close();
                };
                Controls.Add(language);
                language.BringToFront();
            }
            int extra=0;
            Action resize=delegate{
                int next=password?97:code.Text.Length>0?56:0;
                if(next==extra)return;
                int delta=(int)Math.Round(next*ScaleFactor)-(int)Math.Round(extra*ScaleFactor);
                extra=next;
                SuspendLayout();
                foreach(var c in new Control[]{info,submit,toggle,other,saved,importSettings,guest})c.Top+=delta;
                int height=(int)Math.Round((441-24+extra)*ScaleFactor);
                if(IsHandleCreated){
                    var area=Screen.FromControl(this).WorkingArea;
                    int limit=area.Height-(Height-ClientSize.Height)-12;
                    if(height>limit){AutoScroll=true;height=limit;}
                    if(Top+height+(Height-ClientSize.Height)>area.Bottom)
                        Top=Math.Max(area.Top,area.Bottom-height-(Height-ClientSize.Height)-8);
                }
                ClientSize=new Size(ClientSize.Width,height);
                ResumeLayout();
            };
            Action show=delegate{
                foreach(var c in credentials)c.Visible=password;
                intro.Visible=!password;code.Visible=false;code.Text="";intro.Text=explain;
                resize();
                submit.Text=password?Lang.T("Подключить", "Connect"):Lang.T("Войти через браузер", "Sign in with browser");
                ((ActionButton)submit).Glyph=password?"drive":"browser";
                toggle.Text=password?Lang.T("Войти через браузер", "Sign in with browser"):Lang.T("Войти по логину и паролю", "Use username and password");
                info.ForeColor=muted;
                info.Text=!File.Exists(Program.Driver)?Lang.T("Windows попросит разрешить установку драйвера WinFsp.", "Windows will ask for permission to install WinFsp."):
                    change?Lang.T("Войдите под тем же логином. Изменится только способ входа на этом компьютере.", "Use the same account. Only the sign-in method on this PC will change."):
                    another?Lang.T("После входа Veldisk переподключит диск. Можно вернуться через меню «Серверы и аккаунты».", "Veldisk will reconnect the drive. Switch back in Servers and accounts."):Lang.T("Диск будет подключаться при входе в Windows.", "Veldisk will connect the drive when you sign in to Windows.");
            };
            show();
            importSettings.LinkClicked+=delegate{
                if(!submit.Enabled||attempt!=null||change)return;
                using(var d=new OpenFileDialog{Filter=ProfileTransferWindow.Filter}){
                    if(d.ShowDialog(this)!=DialogResult.OK)return;
                    try{
                        var data=PortableProfileData.Read(d.FileName);
                        using(var chooser=new PortableProfilePicker(data)){
                            if(chooser.ShowDialog(this)!=DialogResult.OK)return;
                            var account=data.Accounts[chooser.Selected];
                            field.Clear();
                            server.Text=account.Server;login.Text=account.Username;
                            imported=chooser.Selected==0?data:null;
                            info.Text=account.ToString();
                        }
                    }catch(Exception){ProfileTransferWindow.Invalid(this);}
                }
            };
            Action clearServer=delegate{
                imported=null;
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
                string spelling=login.Text.Trim();
                string name=change?p.username:spelling.ToLowerInvariant();
                string pw=field.Text;
                if(String.IsNullOrWhiteSpace(address)){server.Focus();return;}
                if(password&&String.IsNullOrWhiteSpace(name)){login.Focus();return;}
                if(password&&pw.Length==0){field.Focus();return;}
                server.Enabled=login.Enabled=field.Enabled=submit.Enabled=toggle.Enabled=other.Enabled=guest.Enabled=false;
                info.ForeColor=muted;info.Text=password?Lang.T("Проверяем доступ…", "Checking access…"):Lang.T("Открываем браузер…", "Opening browser…");
                var temp=new Profile{server=address,username=change?p.username:"",drive=p.drive};
                try{
                    AccountInfo account;
                    if(password){
                        account=await Task.Run(delegate{
                            var result=AccountApi.Fetch(address,name,pw,change && p.capacityBytes>0,spelling);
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
                                    intro.Text=Lang.T("Введите этот код в браузере на этом компьютере.", "Enter this code in your browser on this PC.");
                                    code.Text=digits;code.Visible=true;resize();
                                    info.Text=Lang.T("Ждём подтверждения в браузере…", "Waiting for approval in the browser…");
                                });
                                token.Token.ThrowIfCancellationRequested();
                            }finally{attempt=null;if(!IsDisposed&&!Disposing)toggle.Enabled=other.Enabled=false;}
                        }
                        if(account==null||(change&&temp.username!=p.username))
                            throw new UnauthorizedAccessException(Lang.T("Войдите на сервер под тем же логином.", "Sign in to the server with the same username."));
                    }
                    if(IsDisposed||Disposing)return;
                    if(!File.Exists(Program.Driver)){
                        info.Text=Lang.T("Устанавливаем драйвер…", "Installing driver…");
                        await Task.Run(delegate{Program.InstallDriver();});
                    }
                    if(IsDisposed||Disposing)return;
                    p.secret=temp.secret;p.server=temp.server;p.username=temp.username;
                    if(account!=null)p.Apply(account);
                    if(!change&&imported!=null&&imported.Accounts[0].Matches(p)){
                        if(!another)p.drive=Letter(imported.Drive);
                        Dashboard.PendingSettings=imported;
                    }
                    field.Clear();DialogResult=DialogResult.OK;Close();
                }catch(Exception e){
                    if(IsDisposed||Disposing)return;
                    server.Enabled=login.Enabled=field.Enabled=submit.Enabled=toggle.Enabled=other.Enabled=guest.Enabled=true;
                    if(chooseServer){chooseServer=false;clearServer();return;}
                    if(switchRequested){
                        switchRequested=false;password=true;show();
                        if(change)field.Focus();else login.Focus();
                        return;
                    }
                    if(password&&e.Message==AccountApi.BrowserRequired){password=false;field.Clear();show();}
                    code.Text="";code.Visible=false;resize();intro.Text=explain;info.ForeColor=error;info.Text=e.Message;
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
        NotifyIcon tray; TrayMenu menu;
        DrivePanel panel; Transfers transfers;
        ChangeFeed feed;
        OfflineStore offline;
        LanShare lan;
        readonly Timer timer=new Timer{Interval=400};
        bool exiting,starting,firstOpen,wasBusy,editing;
        DateTime trimAfter=DateTime.UtcNow.AddSeconds(25);
        string mountedHint,ecoHintRu,ecoHintEn;
        DateTime retry=DateTime.MinValue;
        string warning="";
        internal Dashboard(Profile profile,bool showDisk){
            TransferLimits.Load(Program.Root);
            p=profile;firstOpen=showDisk;
            Installation.UpdateState=Updater.ForServer(p.server)?"idle":"manual";
            tray=new NotifyIcon{Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath),Text="Veldisk",Visible=true};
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
                    ()=>!MovingFiles&&readyJobs.Count==0&&checking==null&&!Updater.RollbackRequested&&!SendingBusy&&!editing&&!starting&&!exiting&&host!=null&&!storage.Offline&&(offline==null||!offline.Busy)&&(lan==null||!lan.Busy),
                    ()=>ShowSend(null),()=>SendQueue.Display);
                window.NotifyReady=QueueReadyFolder;
                if(lan!=null&&offline!=null)window.OpenSwarm=delegate{
                    if(editing||exiting||lan==null||offline==null)return;
                    editing=true;
                    try{using(var dialog=new AutoSwarmPanel(lan,offline))dialog.ShowDialog(window);}
                    finally{editing=false;}
                };
                window.OpenMigration=ShowMigration;
                window.MigrationStatus=MigrationSummary;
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
            try{storage.Paused=!storage.Paused;}catch(Exception e){Note(Lang.T("Передачи", "Transfers"),e.Message);}
        }
        void ShowOptions(bool fromPanel=false){
            WakeEco();
            if(exiting||editing)return;
            if(menu!=null&&!menu.IsDisposed)menu.Close();
            Rectangle? anchor=fromPanel && panel!=null && panel.Visible ? (Rectangle?)panel.Bounds : null;
            var launcher=new TrayMenu(TrayCommands(Updater.ForServer(p.server)),Cursor.Position,anchor);
            menu=launcher;
            launcher.FormClosed+=delegate{if(menu==launcher)menu=null;};
            launcher.Show();
            launcher.Activate();
        }

        TrayEntry TrayCommands(bool updatesAvailable){
            var root=new TrayEntry("Veldisk","app");
            bool mounted=host!=null && storage!=null;
            root.Add(Lang.T("Открыть диск","Open drive"),"folder",Explore);
            root.Add(Lang.T("Открыть приложение","Open app"),"app",delegate{Go("files");});
            root.Add(Lang.T("Передачи","Transfers"),"updown",ShowTransfers);
            if(storage!=null&&(storage.Busy||storage.Paused))
                root.Add(storage.Paused?Lang.T("Продолжить отправку","Resume uploads"):Lang.T("Приостановить отправку","Pause uploads"),"pause",Pause);
            if(p.owner)root.Add("Time Machine","history",ShowServerBackups).Keywords="резервные копии сервера восстановить снимок restore backups snapshot";
            var files=root.Add(Lang.T("Файлы и папки","Files and folders"),"folder");
            files.Add(Lang.T("Поиск по диску","Search drive"),"search",SearchDisk).Enabled=mounted&&!storage.Offline;
            files.Add(Lang.T("Создать общую папку","Create shared folder"),"new",delegate{Go("shared-create");});
            files.Add(Lang.T("Управление папками","Manage folders"),"folder",delegate{Go("shared-manage");});
            AddFavoriteMenu(files);
            files.Add(Lang.T("Пространства","Workspaces"),"app",delegate{Go("spaces");});
            if(p.owner){
                files.Add(Lang.T("История изменений","File history"),"history",delegate{Go("history");});
                files.Add(Lang.T("Корзина","Trash"),"trash",delegate{Go("trash");});
            }
            files.Add(Lang.T("Обновить папки","Refresh folders"),"refresh",delegate{
                if(storage!=null)storage.Refresh();
                if(feed!=null)feed.RefreshNow();
                retry=DateTime.MinValue;
            });

            var share=root.Add(Lang.T("Поделиться и пригласить","Sharing and invites"),"people");
            share.Add(Lang.T("Пригласить","Invite"),"invite",Invite).Enabled=mounted;
            share.Add(Lang.T("Veldisk Drop · Отправить файл","Veldisk Drop · Send file"),"send",delegate{ShowSend(null);}).Enabled=mounted;
            share.Add("Veldisk Delivery","delivery",delegate{Go("delivery");});
            share.Add(Lang.T("Ссылки","Links"),"link",delegate{Go("links");});
            if(p.owner)share.Add(Lang.T("Участники диска","Drive members"),"people",delegate{Go("people");});
            share.Add(Lang.T("Открыть в браузере","Open in browser"),"browser",delegate{Web("files");});

            var alerts=root.Add(Lang.T("Уведомления","Notifications"),"bell");
            alerts.Add(Lang.T("Центр уведомлений","Notification center"),"bell",ShowInbox).Enabled=mounted;
            alerts.Add(Lang.T("Уведомления по папкам","Folder alerts"),"folder",Alerts).Enabled=mounted;
            alerts.Add(Lang.T("Подписки на файлы","File alerts"),"star",delegate{ShowWatches(null,true);}).Enabled=mounted&&shortcuts!=null;
            DeliveryMenu(alerts);

            var settings=root.Add(Lang.T("Настройки и сеть","Settings and network"),"settings");
            settings.Add(Lang.T("Офлайн и локальная сеть","Offline and local network"),"offline",delegate{ShowOffline();}).Enabled=mounted;
            settings.Add("AutoSwarm","network",ShowAutoSwarm).Enabled=mounted&&lan!=null&&offline!=null;
            settings.Add(Lang.T("Скорость и кеш","Speed and cache"),"updown",ShowLimits);
            settings.Add(Lang.T("Кеш на диске","Disk cache"),"drive",CacheSettings).Enabled=mounted;
            AddEcoOption(settings);
            settings.Add(Lang.T("Значки статуса в Проводнике","File status icons in Explorer"),"folder",OverlaySetup.Choose);
            bool automatic=Program.Automatic();
            settings.Add(Lang.T("Подключать при входе","Connect at sign-in"),"app",delegate{Program.Auto(!automatic);}).Mark=automatic;
            AddLanguageOption(settings);
            if(updatesAvailable)
                settings.Add(Lang.T("Первая группа обновлений","Early update group"),"refresh",TogglePilot).Mark=Updater.Pilot;

            var account=root.Add(Lang.T("Аккаунт и сервер","Account and server"),"account");
            account.Add(Lang.T("Серверы и аккаунты","Servers and accounts"),"drive",Profiles);
            account.Add(MigrationPanel.Title,"updown",ShowMigration).Enabled=mounted;
            account.Add(Lang.T("Войти заново на этом ПК","Sign in again on this PC"),"account",Login);
            if(!BrowserLogin.IsDevice(p)){
                var passwords=account.Add(Lang.T("Пароли","Passwords"),"lock");
                passwords.Populate=delegate{LoadPasswords(passwords);};
            }
            root.Add(updatesAvailable?Lang.T("Проверить обновления","Check for updates"):Lang.T("Обновления вручную","Manual updates"),"refresh",delegate{StartCheck(true);});
            root.Add(Lang.T("Отключить и выйти","Disconnect and exit"),"power",ExitDrive);
            return root;
        }

        void ShowAutoSwarm(){
            if(editing||exiting||lan==null||offline==null)return;
            editing=true;
            try{using(var dialog=new AutoSwarmPanel(lan,offline))dialog.ShowDialog();}
            finally{editing=false;}
        }

        void TogglePilot(){
            try {
                if(Updater.Pilot)File.Delete(Updater.PilotFile);
                else File.WriteAllBytes(Updater.PilotFile,new byte[0]);
                StartCheck(false);
            } catch(Exception ex) {
                if(!(ex is IOException||ex is UnauthorizedAccessException))throw;
                Note("Veldisk",Lang.T("Не удалось сохранить выбор группы.","Could not save your update group."));
            }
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
        void LoadPasswords(TrayEntry passwords){
            AddPassword(passwords,Lang.T("Мой пароль", "My password"),p.secret);
            if(!p.owner||!String.Equals(p.server,Updater.Publisher,StringComparison.OrdinalIgnoreCase))return;
            string access=Path.Combine(Program.Root,"access.json");
            if(!File.Exists(access))return;
            try {
                var old=Program.Json.Deserialize<Dictionary<string,string>>(File.ReadAllText(access));
                if(old!=null)foreach(var item in old)
                    if(!String.Equals(item.Key,p.username,StringComparison.OrdinalIgnoreCase))
                        AddPassword(passwords,Lang.T("Начальный пароль · ", "Initial password · ")+item.Key,item.Value);
            } catch {Note(Lang.T("Пароли", "Passwords"),Lang.T("Не удалось прочитать локальный архив.", "Could not read the local archive."));}
        }
        void AddPassword(TrayEntry passwords,string name,string blob){
            passwords.Add(name,"lock",delegate{
                try {Clipboard.SetText(Program.Reveal(blob));Note(Lang.T("Пароль скопирован", "Password copied"),Lang.T("После использования очистите буфер обмена.", "Clear the clipboard after use."));}
                catch{MessageBox.Show(Lang.T("Не удалось скопировать пароль.", "Could not copy the password."),"Veldisk");}
            });
        }
        void Login(){
            if(MovingFiles){ShowMigration();return;}
            if(starting||editing){Note(Lang.T("Подождите", "Please wait"),Lang.T("Сейчас проверяем подключение.", "Checking connection."));return;}
            if(storage!=null && storage.Busy){Note(Lang.T("Идёт отправка", "Uploading"),Lang.T("Дождитесь её завершения.", "Wait for the upload to finish."));return;}
            var next=Program.Json.Deserialize<Profile>(Program.Json.Serialize(p));
            editing=true;
            try{
                using(var f=new Welcome(next,true)){
                    if(f.ShowDialog()!=DialogResult.OK)return;
                    if(storage!=null && storage.Busy){Note(Lang.T("Идёт отправка", "Uploading"),Lang.T("Повторите вход после отправки.", "Sign in again after the upload finishes."));return;}
                    next.drive=p.drive;Program.Save(next);
                    DesktopApp.Close();
                    p=next;
                    if(panel!=null)panel.Close();
                    Unmount();retry=DateTime.MinValue;
                }
            }catch(Exception e){Note(Lang.T("Не удалось обновить пароль", "Could not update password"),e.Message);}
            finally{editing=false;}
        }
        void ShowPanel(){
            WakeEco();
            if(editing||exiting)return;
            if(!starting && checking==null && readyVersion==null && updates.Due(DateTime.UtcNow,true))
                StartCheck(false);
            if(panel==null||panel.IsDisposed){
                var window=panel=new DrivePanel(p);
                window.Search.Click+=delegate{SearchDisk();};
                window.Locate+=Locate;
                window.UpdateLink.LinkClicked+=delegate{StartCheck(true);};
                window.Options.Click+=delegate{ShowOptions(true);};
                window.OfflineButton.Click+=delegate{ShowOffline();};
                window.Explorer.Click+=delegate{Explore();};
                window.OpenApp.Click+=delegate{Go("files");};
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
            string message=warning.Length>0?warning:storage==null?Lang.T("Проверяем сервер", "Checking server"):storage.Status;
            if(warning.Length==0&&storage!=null&&!storage.Busy&&offline!=null&&offline.Busy)
                message=offline.Status;
            bool showMove=connected&&MovingFiles&&warning.Length==0&&!storage.Busy;
            if(showMove)message=migration.Status;
            string update=Installation.UpdateState;
            panel.Badge(notices==null?0:notices.unread);
            panel.Render(connected,starting,connected&&storage.Offline,connected?storage.Used:0,
                message,showMove?migration.Progress:connected&&storage.Busy?storage.Percent:-1,warning.Length>0,
                connected?DownloadRate():"",connected?Activity():null,connected?Online():null,
                fs==null?null:fs.View,update=="manual"
                    ?Installation.Version+Lang.T(" · Обновления вручную"," · Manual updates")
                    :update=="trial"?Lang.T("Проверяем подключение…","Testing connection…"):updateStatus);
        }
        internal static string PortalUrl(Profile profile,string anchor,string path=null){
            if(path!=null)anchor+=anchor=="delivery"?"="+Uri.EscapeDataString(path):"/"+Uri.EscapeDataString(path.TrimStart('/'));
            return "https://"+profile.server+"/space/"+Lang.WebQuery+"#"+anchor;
        }
        void Go(string anchor,string path=null){
            if(!exiting)DesktopApp.Open(p,PortalUrl(p,anchor,path));
        }
        void Web(string anchor,string path=null){Program.Open(PortalUrl(p,anchor,path));}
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
        void Note(string title,string body){activityTarget=noticeFile=null;tray.ShowBalloonTip(3800,title,body,ToolTipIcon.Info);}
        void ExitDrive(){
            if(MovingFiles){
                ShowMigration();
                Note("Veldisk",Lang.T("Остановите перенос или дождитесь его окончания.", "Stop the transfer or wait for it to finish."));
                return;
            }
            if(SendingBusy&&MessageBox.Show(Lang.T("Сейчас работает Veldisk Drop. Прервать отправку и выйти?", "Veldisk Drop is active. Interrupt the upload and quit?"),"Veldisk",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            if(storage!=null && storage.Busy){
                if(!storage.Paused&&String.IsNullOrEmpty(storage.Error)){Note(Lang.T("Есть неотправленные файлы", "Pending uploads"),Lang.T("Откройте Veldisk и дождитесь завершения.", "Open Veldisk and wait for uploads to finish."));ShowPanel();return;}
                if(MessageBox.Show(Lang.T("На диске остались неотправленные изменения. Закройте открытые файлы. Готовые файлы останутся в очереди до следующего запуска. Выйти?", "The drive has changes waiting to upload. Close open files first. Pending files will remain queued until you start Veldisk again. Quit?"),"Veldisk",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            }
            DesktopApp.Close();
            exiting=true;ExitThread();
        }
        void Unmount(){
            if(migration!=null){migration.Dispose();migration=null;}
            WakeEco();
            StopInbox();
            readyJobs.Clear();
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
            if(menu!=null&&!menu.Visible&&!editing){menu.Dispose();menu=null;}
            if(Updater.RollbackRequested && !MovingFiles && !starting && !editing && (fs==null||fs.ReserveUpdate())){
                exiting=true;ExitThread();return;
            }
            if(Program.Signal.WaitOne(0)){if(feed!=null)feed.RefreshNow();ShowPanel();}
            PollUpdates();
            PollActivity();
            PollCollaboration();
            PollInbox();
            PollDeliveries();
            if(exiting)return;
            if(host==null && !editing && !starting && DateTime.UtcNow>=retry){Mount();return;}
            if(host==null){UpdatePanel();return;}
            string err=storage.Error;
            if(err.Length==0)err=fs.LastError;
            if(err.Length==0&&feed!=null)err=feed.Error;
            bool busy=storage.Busy;
            bool visible=(panel!=null&&!panel.IsDisposed&&panel.Visible)||(migration!=null&&migration.Visible);
            PollEco(visible);
            timer.Interval=busy||visible?400:eco.Sleeping?2000:1200;
            if(!busy&&DateTime.UtcNow>=trimAfter){
                storage.TrimIdle();
                if(fs!=null)fs.Buffers.Trim();
                trimAfter=DateTime.UtcNow.AddSeconds(25);
            }
            if(wasBusy && !busy && err.Length==0)Note(Lang.T("Очередь пуста", "Queue empty"),Lang.T("Обработка файлов завершена.", "File processing complete."));
            if(err.Length>0 && err!=warning)Note(Lang.T("Проверьте передачу", "Check transfer"),err);
            warning=err;wasBusy=busy;
            string hint=storage.Offline?Lang.T("Veldisk · Без сети · Только чтение", "Veldisk · Offline · Read-only"):busy?"Veldisk · "+storage.Status:eco.Sleeping?Lang.T(ecoHintRu,ecoHintEn):mountedHint;
            if(busy&&!storage.Offline&&!storage.Paused&&err.Length==0&&readyProgress!=null)hint="Veldisk · "+readyProgress;
            if(MovingFiles&&!busy&&!storage.Offline)hint="Veldisk · "+migration.Status;
            if(hint.Length>62)hint=hint.Substring(0,62);
            if(tray.Text!=hint)tray.Text=hint;
            UpdatePanel();
        }
        async void Mount(){
            starting=true;
            Lang.BeginMount();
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
                lan=new LanShare(p.server,p.username,password,local,cache);
                storage=new Storage(dav,cache,local,disconnected,roots);
                storage.OnConflict=NotifyConflict;
                storage.ReadLan=lan.TryRead;
                fs=new SpaceFs(storage,p.capacityBytes){View=new WorkspaceView(roots,disconnected?local.Owner:p.owner)};
                var mounted=fs;
                storage.OnDisconnected=folders=>mounted.View=new WorkspaceView(folders,local.Owner);
                host=new FileSystemHost(fs);
                int rc=host.Mount(letter+":",null,true,0);
                if(rc<0)throw new IOException(Lang.T("WinFsp не подключил том. Код ", "WinFsp could not mount the drive. Code ")+rc.ToString("X8"));
                if(p.drive!=letter){p.drive=letter;Program.Save(p);}
                mountedHint="Veldisk ("+letter+":)";
                ecoHintRu=mountedHint+" · Экономичный режим";
                ecoHintEn=mountedHint+" · Eco mode";
                if(Updater.Trial){
                    await Task.Run(delegate{Directory.GetFileSystemEntries(letter+@":\");});
                    if(exiting)return;
                    Updater.Healthy();
                }
                try{bridge=new ExplorerBridge(letter,storage,fs,p.owner,RunCommand,IsFavorite,EditorFor);}catch(Exception){Note(Lang.T("Меню Проводника недоступно", "Explorer menu unavailable"),Lang.T("Откройте настройки Veldisk через значок рядом с часами.", "Open settings from the Veldisk tray icon."));}
                feed=new ChangeFeed(p,storage,fs);
                StartActivity();
                ImportedSettings();
                StartSending();
                StartInbox();
                StartDeliveries();
                string log=Path.Combine(Program.Root,"mount-error.txt");
                try{File.Delete(log);}catch(IOException){}
                if(firstOpen){firstOpen=false;Explore();}
            } catch(Exception e) {
                if(exiting)return;
                Unmount();
                if(Updater.Trial){exiting=true;ExitThread();return;}
                retry=DateTime.UtcNow.AddSeconds(20);
                if(warning!=e.Message){Note("Veldisk",e.Message);warning=e.Message;}
                File.WriteAllText(Path.Combine(Program.Root,"mount-error.txt"),DateTime.Now.ToString("s")+" "+e.Message);
            } finally {starting=false;}
        }
    }
}
