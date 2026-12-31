using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class OfflinePanel : Surface
    {
        private readonly string drive;
        private readonly SpaceFs volume;
        private readonly OfflineStore store;
        private readonly LanShare lan;
        private readonly Timer timer = new Timer { Interval = 1000 };
        private readonly Button localTab, networkTab;
        private readonly Panel local, network;
        private readonly ListView pins;
        private readonly Label empty, status, usage, syncTime, lanStatus, codeTitle, codeTip, hostTitle;
        private readonly NumericUpDown limit;
        private readonly Button apply, remove, host, join, stop, copy, showPins;
        private readonly LinkLabel clear, sync;
        private readonly ProgressBar meter;
        private readonly ComboBox addresses;
        private readonly TextBox code;
        private bool working, showingCode;

        private Label Caption(Control parent, string text, int x, int y, int w, int h, float size, bool strong)
        {
            var label = LabelAt(text, x, y, w, h, size, strong);
            label.Parent = parent;
            return label;
        }

        private Button ActionButton(Control parent, string text, int x, int y, int w, bool primary)
        {
            var button = Btn(text, x, y, w, primary);
            button.Height = 36;
            button.Parent = parent;
            return button;
        }

        private LinkLabel Link(Control parent, string text, int x, int y, int w, EventHandler click)
        {
            var link = new LinkLabel {
                Text = text, Bounds = new Rectangle(x, y, w, 26), LinkColor = blue,
                Font = Type(9), TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false,
                LinkBehavior = LinkBehavior.HoverUnderline
            };
            link.Click += click;
            parent.Controls.Add(link);
            return link;
        }

        internal OfflinePanel(string letter, SpaceFs volume, OfflineStore store, LanShare lan, string initialPath = null) : base(606)
        {
            this.volume = volume;
            this.store = store;
            this.lan = lan;
            drive = letter + ":";
            Text = "Офлайн и локальная сеть · Space";
            localTab = ActionButton(this, "Офлайн-папки", 26, 108, 192, true);
            networkTab = ActionButton(this, "Локальная сеть", 228, 108, 194, false);
            localTab.Click += delegate { SelectTab(false); };
            networkTab.Click += delegate { SelectTab(true); };
            local = new Panel { Bounds = new Rectangle(26, 156, 396, 440) };
            network = new Panel { Bounds = local.Bounds, Visible = false };
            Controls.Add(local);
            Controls.Add(network);

            Caption(local, "Всегда на этом ПК", 0, 0, 270, 32, 14, true);
            sync = Link(local, "Обновить всё", 292, 4, 104, delegate { store.RequestSync(); RefreshOffline(); });
            sync.TextAlign = ContentAlignment.MiddleRight;
            Caption(local, "Без интернета доступно только чтение. Дождитесь статуса «Готово», прежде чем отключаться.", 0, 34, 396, 40, 9, false);
            pins = new ListView {
                Bounds = new Rectangle(0, 82, 396, 115), View = View.Details,
                AccessibleName = "Закреплённые папки", FullRowSelect = true,
                MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.None,
                ShowItemToolTips = true, BorderStyle = BorderStyle.FixedSingle, Font = Type(9.5f)
            };
            pins.Columns.Add("Папка", 255);
            pins.Columns.Add("Статус", 116);
            pins.Resize += delegate {
                int w = pins.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4;
                if (w > 50) { pins.Columns[0].Width = w * 68 / 100; pins.Columns[1].Width = w * 32 / 100; }
            };
            local.Controls.Add(pins);
            empty = Caption(local, "Пока нет закреплённых папок", 0, 82, 396, 115, 10, false);
            empty.BackColor = secondary;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            var add = ActionButton(local, "Закрепить папку", 0, 206, 192, true);
            add.Click += delegate { Browse(); };
            remove = ActionButton(local, "Открепить", 202, 206, 194, false);
            remove.Click += async delegate {
                var path = Selected;
                if (path == null) return;
                if (Confirm("Открепить «" + Display(path) + "»?", "Локальная копия будет удалена. На сервере папка сохранится."))
                    await Run(() => store.Unpin(path), "Удаляем локальную копию…");
            };
            pins.SelectedIndexChanged += delegate { remove.Enabled = Selected != null; };
            status = Caption(local, "", 0, 247, 396, 40, 9, false);
            status.Click += delegate {
                if (status.Text.Length > 0) MessageBox.Show(this, status.Text, "Состояние локальных копий");
            };
            status.Cursor = Cursors.Hand;
            usage = Caption(local, "", 0, 294, 250, 24, 10, true);
            var settings = Link(local, "Настройки кеша", 249, 293, 147, delegate {
                using (var dialog = new CachePanel(letter,volume,store)) dialog.ShowDialog(this);
                RefreshOffline();
            });
            settings.TextAlign = ContentAlignment.MiddleRight;
            meter = new ProgressBar { Bounds = new Rectangle(0, 324, 395, 6), Maximum = 1000 };
            local.Controls.Add(meter);
            Caption(local, "Лимит, ГиБ", 0, 341, 108, 34, 10, false);
            limit = new NumericUpDown {
                Bounds = new Rectangle(110, 346, 104, 32), AccessibleName = "Лимит на диске в ГиБ",
                Minimum = 1, Maximum = 1024, Value = store.LimitGiB, Font = Type(11)
            };
            local.Controls.Add(limit);
            apply = ActionButton(local, "Применить", 227, 341, 169, false);
            apply.Click += async delegate {
                int gib = Decimal.ToInt32(limit.Value);
                await Run(() => store.SetLimit(gib), "Сохраняем лимит…");
            };
            limit.ValueChanged += delegate { apply.Enabled = (int)limit.Value != store.LimitGiB; };
            syncTime = Caption(local, "", 0, 389, 225, 26, 9, false);
            clear = Link(local, "Очистить копии", 229, 389, 167, async delegate {
                if (Confirm("Очистить локальные копии?", "Все закрепления и автоматический кеш на этом ПК будут удалены. Файлы на сервере и очередь отправки сохранятся."))
                    await Run(store.Clear, "Очищаем локальные копии…");
            });
            clear.TextAlign = ContentAlignment.MiddleRight;

            Caption(network, "Передача между ПК", 0, 0, 396, 32, 14, true);
            Caption(network, "Соединяйте только доверенные ПК в одной сети. Для проверки доступа к файлам нужен интернет.", 0, 34, 396, 42, 9, false);
            hostTitle = Caption(network, "На ПК с закреплённой папкой", 0, 89, 396, 24, 10, true);
            addresses = new ComboBox {
                AccessibleName = "Локальный IP-адрес этого ПК", Bounds = new Rectangle(0, 122, 200, 30),
                DropDownStyle = ComboBoxStyle.DropDownList, Font = Type(11)
            };
            network.Controls.Add(addresses);
            host = ActionButton(network, "Получить код", 212, 117, 184, true);
            host.Click += async delegate {
                string ip = addresses.SelectedItem as string;
                if (store.Pins.Length == 0) {
                    MessageBox.Show(this, "Сначала закрепите папку на этом ПК и дождитесь статуса «Готово».", "Space");
                    SelectTab(false);
                    return;
                }
                if (ip != null) await Run(() => lan.Host(ip), "Запрашиваем код…");
            };
            showPins = ActionButton(network, "Открыть офлайн-папки", 0, 117, 396, true);
            showPins.Click += delegate { SelectTab(false); };
            codeTitle = Caption(network, "", 0, 171, 396, 24, 10, true);
            code = new TextBox {
                AccessibleName = "Код подключения", Bounds = new Rectangle(0, 204, 200, 31),
                Font = Type(12), MaxLength = 24, TextAlign = HorizontalAlignment.Center
            };
            network.Controls.Add(code);
            join = ActionButton(network, "Подключиться", 212, 200, 184, true);
            code.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Enter && join.Visible && join.Enabled) {
                    e.SuppressKeyPress = true;
                    join.PerformClick();
                }
            };
            join.Click += async delegate {
                string value = PairingCode();
                if (value.Length != 10 || value.Any(c => c < '0' || c > '9')) {
                    MessageBox.Show(this, "Введите 10 цифр с другого ПК.", "Space");
                    code.Focus();
                    return;
                }
                if (await Run(() => lan.Join(value), "Подключаемся…")) {
                    code.Clear();
                    if (store.Pins.Length > 0) store.RequestSync();
                }
            };
            copy = ActionButton(network, "Копировать код", 212, 200, 184, false);
            copy.Click += delegate {
                try {
                    if (!String.IsNullOrEmpty(lan.Code) && lan.Code == code.Text) {
                        Clipboard.SetText(code.Text);
                        copy.Text = "Скопировано";
                    }
                } catch (System.Runtime.InteropServices.ExternalException) {
                    code.Focus(); code.SelectAll();
                    MessageBox.Show(this, "Нажмите Ctrl+C, чтобы скопировать код.", "Space");
                }
            };
            codeTip = Caption(network, "", 0, 240, 396, 46, 9, false);
            lanStatus = Caption(network, "", 0, 292, 396, 48, 10, true);
            stop = ActionButton(network, "Остановить обмен", 0, 347, 396, false);
            stop.Click += async delegate { await Run(lan.Stop, "Отключаемся…"); };
            Caption(network, "Одно соединение на 8 часов или до выхода из Space.", 0, 389, 396, 29, 9, false);

            timer.Tick += delegate { if (network.Visible) RefreshLan(); else RefreshOffline(); };
            Shown += async delegate {
                RefreshOffline();
                timer.Start();
                if (!String.IsNullOrEmpty(initialPath)) await Pin(initialPath);
            };
            FormClosed += delegate { timer.Dispose(); };
        }

        private string PairingCode() { return code.Text.Replace(" ", "").Replace("-", "").Trim(); }
        private string Display(string path) { return drive + volume.View.Show(path).Replace('/', '\\'); }
        private string Selected { get { return pins.SelectedItems.Count == 1 ? pins.SelectedItems[0].Name : null; } }

        private bool Confirm(string title, string body)
        {
            return MessageBox.Show(this, title + "\r\n\r\n" + body, "Space",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private async void SelectTab(bool useNetwork)
        {
            if (working || network.Visible == useNetwork) return;
            local.Visible = !useNetwork;
            network.Visible = useNetwork;
            var active = useNetwork ? networkTab : localTab;
            var inactive = useNetwork ? localTab : networkTab;
            active.BackColor = blue;
            active.ForeColor = Color.White;
            inactive.BackColor = secondary;
            inactive.ForeColor = ink;
            if (!useNetwork) { RefreshOffline(); return; }
            RefreshLan();
            if (lan == null) return;
            string[] ips = null;
            if (await Run(() => ips = LanShare.Addresses(), "Проверяем сетевые подключения…")) {
                addresses.Items.Clear();
                if (ips != null && ips.Length > 0) {
                    addresses.Items.AddRange(ips);
                    addresses.SelectedIndex = 0;
                }
                RefreshLan();
            }
        }

        private async Task<bool> Run(Action work, string message)
        {
            if (working) return false;
            working = true;
            timer.Stop();
            var page = network.Visible ? network : local;
            (network.Visible ? lanStatus : status).Text = message;
            page.Enabled = localTab.Enabled = networkTab.Enabled = false;
            try {
                await Task.Run(work);
                return !IsDisposed && Visible;
            } catch (Exception ex) {
                if (!IsDisposed && Visible) MessageBox.Show(this, ex.Message, "Space", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            } finally {
                working = false;
                if (!IsDisposed && Visible) {
                    page.Enabled = localTab.Enabled = networkTab.Enabled = true;
                    if (network.Visible) RefreshLan(); else RefreshOffline();
                    timer.Start();
                }
            }
        }

        private async void Browse()
        {
            using (var picker = new FolderBrowserDialog {
                Description = "Выберите папку на диске Space (" + drive + ")",
                RootFolder = Environment.SpecialFolder.MyComputer,
                SelectedPath = drive + "\\", ShowNewFolderButton = false
            }) {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                try {
                    string selected = picker.SelectedPath.TrimEnd('\\');
                    if (!selected.StartsWith(drive + "\\", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Выберите папку внутри диска Space (" + drive + ").");
                    string path = volume.View.Resolve(selected.Substring(2).Replace('\\', '/'));
                    if (WorkspaceView.Virtual(path)) throw new IOException("Выберите папку внутри пространства.");
                    await Pin(path);
                } catch (Exception e) { MessageBox.Show(this, e.Message, "Space"); }
            }
        }

        private async Task Pin(string path)
        {
            if (!pins.Items.ContainsKey(path)) {
                if (!Confirm("Закрепить «" + Display(path) + "»?", "Файлы и вложенные папки скачаются на этот ПК для чтения без сети. Лимит копий — " + store.LimitGiB + " ГиБ.")) return;
                if (!await Run(() => store.Pin(path), "Закрепляем папку…")) return;
            }
            var row = pins.Items[path];
            if (row != null) { row.Selected = true; row.EnsureVisible(); pins.Focus(); }
        }

        private static string Bytes(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / 1073741824d).ToString("0.##") + " ГиБ";
            if (bytes >= 1L << 20) return (bytes / 1048576d).ToString("0.#") + " МиБ";
            if (bytes >= 1024) return (bytes / 1024d).ToString("0.#") + " КиБ";
            return bytes + " Б";
        }

        private void RefreshOffline()
        {
            string[] paths = store.Pins;
            bool any = paths.Length > 0;
            if (!paths.SequenceEqual(pins.Items.Cast<ListViewItem>().Select(row => row.Name))) {
                string selected = Selected;
                pins.BeginUpdate();
                try {
                    pins.Items.Clear();
                    foreach (string path in paths) {
                        var row = new ListViewItem(new[] { Display(path), store.PinStatus(path) });
                        row.Name = path;
                        row.ToolTipText = row.Text;
                        pins.Items.Add(row);
                        if (row.Name == selected) row.Selected = true;
                    }
                } finally { pins.EndUpdate(); }
            } else {
                foreach (ListViewItem row in pins.Items) {
                    string value = store.PinStatus(row.Name);
                    if (row.SubItems[1].Text != value) row.SubItems[1].Text = value;
                }
            }
            empty.Visible = !any;
            pins.Visible = any;
            clear.Visible = any || store.AutoBytes > 0;
            sync.Visible = any;
            sync.Enabled = any && !store.Busy;
            remove.Enabled = Selected != null;
            status.Text = any || store.Unavailable ? store.Status : "Для выбора другого диска откройте настройки кеша.";
            long used = store.UsedBytes;
            int current = store.LimitGiB;
            usage.Text = "Кеш " + Bytes(used) + " из " + current + " ГиБ";
            meter.Value = (int)Math.Min(1000, Math.Max(0, used * 1000d / ((long)current << 30)));
            apply.Enabled = (int)limit.Value != current;
            var last = store.LastSyncUtc;
            syncTime.Text = last == DateTime.MinValue ? "" : "Обновлено " + last.ToLocalTime().ToString("dd.MM в HH:mm");
        }

        private void RefreshLan()
        {
            bool active = lan != null && lan.Active;
            string offered = active ? lan.Code : null;
            bool source = !String.IsNullOrEmpty(offered);
            bool sender = active && lan.Hosting;
            hostTitle.Text = !active ? "На ПК с закреплённой папкой" :
                sender ? "Этот ПК передаёт закреплённые файлы" : "Этот ПК получает закреплённые файлы";
            host.Visible = addresses.Visible = !active;
            showPins.Visible = active;
            host.Enabled = !active && lan != null && addresses.Items.Count > 0;
            host.BackColor = host.Enabled ? blue : secondary;
            addresses.Enabled = host.Enabled;
            stop.Visible = active;
            join.Visible = !active;
            join.Enabled = lan != null;
            copy.Visible = active && source;
            code.Visible = !active || source;
            code.ReadOnly = active;
            code.Enabled = lan != null;
            if (source && code.Text != offered) {
                code.Text = offered;
                copy.Text = "Копировать код";
            } else if (!source && showingCode) code.Clear();
            showingCode = source;
            codeTitle.Text = source ? "Код для второго ПК" : active ? "Как это работает" : "На принимающем ПК";
            codeTip.Text = source ? "Код действует 10 минут. Введите его на втором ПК. Не передавайте код посторонним."
                : sender ? "Отправляются только доступные второму ПК файлы. Чтобы получить новый код, остановите обмен."
                : active ? "Открывайте файлы в Проводнике как обычно. Если копии нет на другом ПК, Space скачает её с сервера."
                : "Введите код с первого ПК. После подключения открывайте файлы прямо в Проводнике.";
            codeTip.Top = active && !source ? codeTitle.Bottom + 3 : code.Bottom + 5;
            lanStatus.Top = active && !source ? codeTip.Bottom + 10 : codeTip.Bottom + 3;
            lanStatus.Text = lan == null ? "Для подключения нужен доступ к серверу."
                : !active && addresses.Items.Count == 0 ? "Нет локального адреса для раздачи. Проверьте сеть." : lan.Status;
        }
    }
}
