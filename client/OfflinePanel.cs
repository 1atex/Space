using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed partial class OfflinePanel : Surface
    {
        private readonly string drive;
        private readonly SpaceFs volume;
        private readonly OfflineStore store;
        private readonly LanShare lan;
        private readonly Timer timer = new Timer { Interval = 1000 };
        private readonly Button localTab, networkTab;
        private readonly Panel local, network;
        private readonly ListView pins;
        private readonly Label empty, status, usage, syncTime, lanStatus, codeTitle, hostTitle, peerCount, noPeers;
        private readonly NumericUpDown limit;
        private readonly Button apply, remove, host, join, stop, copy, showPins;
        private readonly LinkLabel clear, sync;
        private readonly UsageBar meter;
        private readonly ComboBox addresses;
        private readonly TextBox code, offer;
        private readonly ListBox peers;
        private readonly LinkLabel forgetPeer;
        private bool working;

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
                Text = text, Bounds = new Rectangle(x, y, w, 26), LinkColor = accent,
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
            Text = Lang.T("Офлайн и локальная сеть · Veldisk", "Offline and local network · Veldisk");
            localTab = ActionButton(this, Lang.T("Офлайн-папки", "Offline folders"), 26, 108, 192, true);
            networkTab = ActionButton(this, Lang.T("Локальная сеть", "Local network"), 228, 108, 194, false);
            localTab.Click += delegate { SelectTab(false); };
            networkTab.Click += delegate { SelectTab(true); };
            local = new Panel { Bounds = new Rectangle(26, 156, 396, 440) };
            network = new Panel { Bounds = local.Bounds, Visible = false };
            Controls.Add(local);
            Controls.Add(network);

            Caption(local, Lang.T("Всегда на этом ПК", "Always on this PC"), 0, 0, 270, 32, 14, true);
            sync = Link(local, Lang.T("Обновить всё", "Refresh all"), 292, 4, 104, delegate { store.RequestSync(); RefreshOffline(); });
            sync.TextAlign = ContentAlignment.MiddleRight;
            Caption(local, Lang.T("Без интернета доступно только чтение. Дождитесь статуса «Готово», прежде чем отключаться.", "Offline files are read-only. Wait for “Ready” before disconnecting."), 0, 34, 396, 40, 9, false);
            pins = new ListView {
                Bounds = new Rectangle(0, 82, 396, 115), View = View.Details,
                AccessibleName = Lang.T("Закреплённые папки", "Pinned folders"), FullRowSelect = true,
                MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.None,
                ShowItemToolTips = true, BorderStyle = BorderStyle.FixedSingle, Font = Type(9.5f)
            };
            pins.Columns.Add(Lang.T("Папка", "Folder"), 255);
            pins.Columns.Add(Lang.T("Статус", "Status"), 116);
            pins.Resize += delegate {
                int w = pins.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4;
                if (w > 50) { pins.Columns[0].Width = w * 68 / 100; pins.Columns[1].Width = w * 32 / 100; }
            };
            local.Controls.Add(pins);
            empty = Caption(local, Lang.T("Пока нет закреплённых папок", "No pinned folders yet"), 0, 82, 396, 115, 10, false);
            empty.BackColor = secondary;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            var add = ActionButton(local, Lang.T("Закрепить папку", "Pin folder"), 0, 206, 192, true);
            add.Click += delegate { Browse(); };
            remove = ActionButton(local, Lang.T("Открепить", "Unpin"), 202, 206, 194, false);
            remove.Click += async delegate {
                var path = Selected;
                if (path == null) return;
                if (Confirm(Lang.T("Открепить «", "Unpin «") + Display(path) + "»?", Lang.T("Локальная копия будет удалена. На сервере папка сохранится.", "The local copy will be removed. The folder stays on the server.")))
                    await Run(() => store.Unpin(path), Lang.T("Удаляем локальную копию…", "Removing local copy…"));
            };
            pins.SelectedIndexChanged += delegate { remove.Enabled = Selected != null; };
            status = Caption(local, "", 0, 247, 396, 40, 9, false);
            status.Click += delegate {
                if (status.Text.Length > 0) MessageBox.Show(this, status.Text, Lang.T("Состояние локальных копий", "Local copy status"));
            };
            status.Cursor = Cursors.Hand;
            usage = Caption(local, "", 0, 294, 250, 24, 10, true);
            var settings = Link(local, Lang.T("Настройки кеша", "Cache settings"), 249, 293, 147, delegate {
                using (var dialog = new CachePanel(letter,volume,store)) dialog.ShowDialog(this);
                RefreshOffline();
            });
            settings.TextAlign = ContentAlignment.MiddleRight;
            meter = new UsageBar { Bounds = new Rectangle(0, 324, 395, 6), AccessibleRole = AccessibleRole.ProgressBar };
            local.Controls.Add(meter);
            Caption(local, Lang.T("Лимит, ГиБ", "Limit, GiB"), 0, 341, 108, 34, 10, false);
            limit = new SpaceNumber {
                Bounds = new Rectangle(110, 346, 104, 32), AccessibleName = Lang.T("Лимит на диске в ГиБ", "Disk limit in GiB"),
                Minimum = 1, Maximum = 1024, Value = store.LimitGiB, Font = Type(11)
            };
            local.Controls.Add(limit);
            apply = ActionButton(local, Lang.T("Применить", "Apply"), 227, 341, 169, false);
            apply.Click += async delegate {
                int gib = Decimal.ToInt32(limit.Value);
                await Run(() => store.SetLimit(gib), Lang.T("Сохраняем лимит…", "Saving limit…"));
            };
            limit.ValueChanged += delegate { apply.Enabled = (int)limit.Value != store.LimitGiB; };
            syncTime = Caption(local, "", 0, 389, 225, 26, 9, false);
            clear = Link(local, Lang.T("Очистить копии", "Clear copies"), 229, 389, 167, async delegate {
                if (Confirm(Lang.T("Очистить локальные копии?", "Clear local copies?"), Lang.T("Все закрепления и автоматический кеш на этом ПК будут удалены. Файлы на сервере и очередь отправки сохранятся.", "This removes all pins and the automatic cache on this PC. Server files and queued uploads will stay in place.")))
                    await Run(store.Clear, Lang.T("Очищаем локальные копии…", "Clearing local copies…"));
            });
            clear.TextAlign = ContentAlignment.MiddleRight;

            var auto = ActionButton(network, "AutoSwarm", 0, 3, 135, true);
            auto.Enabled = lan != null;
            auto.Click += delegate {
                using (var dialog = new AutoSwarmPanel(lan, store)) dialog.ShowDialog(this);
                RefreshLan();
            };
            lanStatus = Caption(network, "", 139, 4, 257, 33, 9, false);
            lanStatus.TextAlign = ContentAlignment.MiddleRight;
            lanStatus.ForeColor = accent;
            Caption(network, Lang.T("Поиск ПК, лимиты и статистика. Вручную — по коду ниже.", "Discovery, limits and traffic. Pair manually below."), 0, 44, 396, 25, 9, false);
            hostTitle = Caption(network, "", 0, 77, 396, 23, 10, true);
            addresses = new SpaceChoice {
                AccessibleName = Lang.T("Локальный IP-адрес этого ПК", "Local IP address of this PC"), Bounds = new Rectangle(0, 109, 199, 30),
                DropDownStyle = ComboBoxStyle.DropDownList, Font = Type(11)
            };
            network.Controls.Add(addresses);
            host = ActionButton(network, Lang.T("Получить код", "Get code"), 211, 105, 185, false);
            host.Click += async delegate {
                string ip = lan.Hosting ? lan.HostAddress : addresses.SelectedItem as string;
                if (store.Pins.Length == 0) {
                    MessageBox.Show(this, Lang.T("Сначала закрепите папку на этом ПК и дождитесь статуса «Готово».", "Pin a folder on this PC first and wait for “Ready”."), "Veldisk");
                    SelectTab(false);
                    return;
                }
                if (!String.IsNullOrEmpty(ip)) await Run(() => lan.Host(ip), Lang.T("Запрашиваем код…", "Requesting code…"));
            };
            offer = new TextBox {
                AccessibleName = Lang.T("Одноразовый код этого ПК", "One-time code for this PC"), Bounds = new Rectangle(0, 109, 199, 31),
                Font = Type(12, true), TextAlign = HorizontalAlignment.Center, ReadOnly = true, Visible = false
            };
            network.Controls.Add(offer);
            copy = ActionButton(network, Lang.T("Копировать код", "Copy code"), 211, 105, 185, false);
            copy.Click += delegate {
                try {
                    if (offer.Text.Length == 10 && lan.Code == offer.Text) {
                        Clipboard.SetText(offer.Text);
                        copy.Text = Lang.T("Скопировано", "Copied");
                    }
                } catch (System.Runtime.InteropServices.ExternalException) {
                    offer.Focus(); offer.SelectAll();
                }
            };
            codeTitle = Caption(network, "", 0, 151, 396, 24, 10, true);
            code = new TextBox {
                AccessibleName = Lang.T("Код с другого ПК", "Code from another PC"), Bounds = new Rectangle(0, 183, 199, 31),
                Font = Type(12), MaxLength = 24, TextAlign = HorizontalAlignment.Center
            };
            network.Controls.Add(code);
            join = ActionButton(network, Lang.T("Добавить ПК", "Add PC"), 211, 179, 185, true);
            code.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Enter && join.Enabled) {
                    e.SuppressKeyPress = true;
                    join.PerformClick();
                }
            };
            join.Click += async delegate {
                string value = PairingCode();
                if (value.Length != 10 || value.Any(c => c < '0' || c > '9') || value == offer.Text) {
                    MessageBox.Show(this, Lang.T("Введите 10 цифр с другого ПК.", "Enter the 10 digits from the other PC."), "Veldisk");
                    code.Focus();
                    return;
                }
                if (await Run(() => lan.Join(value), Lang.T("Подключаемся…", "Connecting…"))) {
                    code.Clear();
                    if (store.Pins.Length > 0) store.RequestSync();
                }
            };
            peerCount = Caption(network, "", 0, 225, 233, 26, 10, true);
            forgetPeer = Link(network, Lang.T("Забыть ПК", "Forget PC"), 235, 225, 159, async delegate {
                string name = peers.SelectedItem as string;
                if (name != null && Confirm(Lang.T("Забыть этот источник?", "Forget this source?"), name))
                    await Run(() => lan.Forget(name), Lang.T("Отключаемся…", "Disconnecting…"));
            });
            forgetPeer.TextAlign = ContentAlignment.MiddleRight;
            peers = new ListBox {
                Bounds = new Rectangle(0, 254, 396, 90), IntegralHeight = false, BorderStyle = BorderStyle.None,
                DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 30, Font = Type(9.5f),
                AccessibleName = Lang.T("Доверенные источники", "Trusted sources"), TabStop = true
            };
            peers.DrawItem += DrawPeer;
            peers.SelectedIndexChanged += delegate { forgetPeer.Enabled = peers.SelectedIndex >= 0; };
            network.Controls.Add(peers);
            noPeers = Caption(network, Lang.T("Добавьте ПК, где уже закреплена папка,\nзатем закрепите её у себя.", "Add a PC that has a pinned copy of the folder,\nthen pin it on this PC."), 0, 254, 396, 90, 9.5f, false);
            noPeers.BackColor = card;
            noPeers.TextAlign = ContentAlignment.MiddleCenter;
            Caption(network, Lang.T("Поиск добавленных ПК работает до 8 часов. Для проверки доступа и блоков нужен сервер.", "Trusted PCs can reconnect for up to 8 hours. Access and block checks require the server."), 0, 348, 396, 40, 9, false);
            showPins = ActionButton(network, Lang.T("Офлайн-папки", "Offline folders"), 0, 394, 191, false);
            showPins.Click += delegate { SelectTab(false); };
            stop = ActionButton(network, Lang.T("Остановить всё", "Stop all"), 203, 394, 193, false);
            stop.Click += async delegate {
                if (Confirm(Lang.T("Остановить Swarm?", "Stop Swarm?"), Lang.T("Обмен остановится, а список доверенных ПК очистится. Чтобы подключить их снова, понадобятся новые коды.", "Sharing will stop and all trusted PCs will be forgotten. You will need new codes to reconnect.")))
                    await Run(lan.Stop, Lang.T("Отключаемся…", "Disconnecting…"));
            };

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
            return MessageBox.Show(this, title + "\r\n\r\n" + body, "Veldisk",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private async void SelectTab(bool useNetwork)
        {
            if (working || network.Visible == useNetwork) return;
            local.Visible = !useNetwork;
            network.Visible = useNetwork;
            var active = useNetwork ? networkTab : localTab;
            var inactive = useNetwork ? localTab : networkTab;
            active.BackColor = primaryFill;
            active.ForeColor = onPrimary;
            inactive.BackColor = secondary;
            inactive.ForeColor = ink;
            if (!useNetwork) { RefreshOffline(); return; }
            RefreshLan();
            if (lan == null) return;
            string[] ips = null;
            if (await Run(() => ips = LanShare.Addresses(), Lang.T("Проверяем сетевые подключения…", "Checking network connections…"))) {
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
                if (!IsDisposed && Visible) MessageBox.Show(this, ex.Message, "Veldisk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
                Description = Lang.T("Выберите папку на диске Veldisk (", "Choose a folder on the Veldisk drive (") + drive + ")",
                RootFolder = Environment.SpecialFolder.MyComputer,
                SelectedPath = drive + "\\", ShowNewFolderButton = false
            }) {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                try {
                    string selected = picker.SelectedPath.TrimEnd('\\');
                    if (!selected.StartsWith(drive + "\\", StringComparison.OrdinalIgnoreCase))
                        throw new IOException(Lang.T("Выберите папку внутри диска Veldisk (", "Choose a folder inside the Veldisk drive (") + drive + ").");
                    string path = volume.View.Resolve(selected.Substring(2).Replace('\\', '/'));
                    if (WorkspaceView.Virtual(path)) throw new IOException(Lang.T("Выберите папку внутри пространства.", "Choose a folder within the workspace."));
                    await Pin(path);
                } catch (Exception e) { MessageBox.Show(this, e.Message, "Veldisk"); }
            }
        }

        private async Task Pin(string path)
        {
            if (!pins.Items.ContainsKey(path)) {
                if (!Confirm(Lang.T("Закрепить «", "Pin «") + Display(path) + "»?", Lang.T("Файлы и вложенные папки скачаются на этот ПК для чтения без сети. Лимит копий — ", "Files and subfolders will be downloaded for offline reading. Storage limit: ") + store.LimitGiB + Lang.T(" ГиБ.", " GiB."))) return;
                if (!await Run(() => store.Pin(path), Lang.T("Закрепляем папку…", "Pinning folder…"))) return;
            }
            var row = pins.Items[path];
            if (row != null) { row.Selected = true; row.EnsureVisible(); pins.Focus(); }
        }

        private static string Bytes(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / 1073741824d).ToString("0.##") + Lang.T(" ГиБ", " GiB");
            if (bytes >= 1L << 20) return (bytes / 1048576d).ToString("0.#") + Lang.T(" МиБ", " MiB");
            if (bytes >= 1024) return (bytes / 1024d).ToString("0.#") + Lang.T(" КиБ", " KiB");
            return bytes + Lang.T(" Б", " B");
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
            status.Text = any || store.Unavailable ? store.Status : Lang.T("Для выбора другого диска откройте настройки кеша.", "To choose another drive, open cache settings.");
            long used = store.UsedBytes;
            int current = store.LimitGiB;
            usage.Text = Lang.T("Кеш ", "Cache ") + Bytes(used) + Lang.T(" из ", " of ") + current + Lang.T(" ГиБ", " GiB");
            meter.Value = Math.Min(1, Math.Max(0, (double)used / ((long)current << 30)));
            apply.Enabled = (int)limit.Value != current;
            var last = store.LastSyncUtc;
            syncTime.Text = last == DateTime.MinValue ? "" : Lang.T("Обновлено ", "Updated ") + last.ToLocalTime().ToString(Lang.T("dd.MM в HH:mm", "dd MMM, HH:mm"));
        }

        private string[] peerStats = new string[0];

        private void DrawPeer(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= peers.Items.Count || e.Index >= peerStats.Length) return;
            var bounds = e.Bounds;
            bool focus = (e.State & DrawItemState.Selected) != 0;
            using (var fill = new SolidBrush(focus ? selected : card))
                e.Graphics.FillRectangle(fill, bounds);
            int pad = Math.Max(6, bounds.Height / 3);
            bounds.Inflate(-pad, 0);
            var left = bounds;
            left.Width = bounds.Width * 56 / 100;
            var right = new Rectangle(left.Right, bounds.Top, bounds.Width-left.Width, bounds.Height);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
            TextRenderer.DrawText(e.Graphics, (string)peers.Items[e.Index], peers.Font, left, ink, flags);
            TextRenderer.DrawText(e.Graphics, peerStats[e.Index], peers.Font, right, accent, flags | TextFormatFlags.Right);
            e.DrawFocusRectangle();
        }

        private void RenderPeers(string[] names, string[] stats)
        {
            bool any = names.Length > 0;
            if (!names.SequenceEqual(peers.Items.Cast<string>())) {
                string keep = peers.SelectedItem as string;
                peers.BeginUpdate();
                try {
                    peers.Items.Clear();
                    peers.Items.AddRange(names);
                    peers.SelectedIndex = any ? Math.Max(0, Array.IndexOf(names, keep)) : -1;
                } finally { peers.EndUpdate(); }
            }
            if (!stats.SequenceEqual(peerStats)) {
                peerStats = stats;
                peers.Invalidate();
            }
            peerCount.Text = Lang.T("Источники по коду", "Paired by code") + "   " + names.Length + " / 8";
            noPeers.Visible = !any;
            peers.Visible = any;
            forgetPeer.Visible = any;
            forgetPeer.Enabled = peers.SelectedIndex >= 0;
        }

        private void RefreshLan()
        {
            bool active = lan != null && lan.Active;
            string offered = active ? lan.Code : "";
            bool source = !String.IsNullOrEmpty(offered);
            bool sender = active && lan.Hosting;
            hostTitle.Text = source ? Lang.T("Код этого ПК действует 10 минут", "This PC’s code expires in 10 minutes")
                : sender ? Lang.T("Раздача с этого ПК", "Sharing from this PC") + "   ·   " + lan.HostGuests
                : Lang.T("Раздавать закреплённые файлы", "Share pinned files");
            addresses.Visible = host.Visible = !source;
            if (sender && !source && !String.IsNullOrEmpty(lan.HostAddress) && addresses.Items.Contains(lan.HostAddress))
                addresses.SelectedItem = lan.HostAddress;
            addresses.Enabled = !sender && lan != null;
            host.Enabled = lan != null && (sender || addresses.SelectedItem != null);
            host.Text = sender ? Lang.T("Новый код", "New code") : Lang.T("Получить код", "Get code");
            copy.Visible = offer.Visible = source;
            if (offer.Text != (offered ?? "")) {
                offer.Text = offered ?? "";
                copy.Text = Lang.T("Копировать код", "Copy code");
            }
            bool room = lan != null && lan.CanJoin;
            codeTitle.Text = lan != null && !room ? Lang.T("Достигнут лимит источников", "Source limit reached")
                : Lang.T("Код с другого ПК", "Code from another PC");
            code.Enabled = join.Enabled = room;
            stop.Enabled = active;
            var names = lan == null ? Array.Empty<string>() : lan.PeerNames;
            RenderPeers(names, names.Select(name => lan.PeerStatus(name)).ToArray());
            lanStatus.Text = lan == null ? Lang.T("Сервер недоступен", "Server unavailable")
                : lan.AutoEnabled ? lan.AutoStatus
                : !active && addresses.Items.Count == 0 ? Lang.T("Нет локального адреса", "No local address") : lan.Status;
        }
    }
}
