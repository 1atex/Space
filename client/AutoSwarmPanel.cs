using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed partial class AutoSwarmPanel : Surface
    {
        private readonly LanShare lan;
        private readonly OfflineStore store;
        private readonly Timer timer = new Timer { Interval = 1000 };
        private readonly SpaceToggle enabled, battery, pause;
        private readonly ListBox folders, sources;
        private readonly SpaceNumber rate;
        private readonly Label summary, hint, none, traffic, sent, empty;
        private readonly Button apply;
        private readonly DateTime originalPause;
        private string[] available;
        private string[] rows;

        internal AutoSwarmPanel(LanShare lan, OfflineStore store) : base(681)
        {
            this.lan = lan;
            this.store = store;
            Text = "AutoSwarm · Veldisk";
            enabled = Toggle("AutoSwarm", 96, lan.AutoEnabled);
            enabled.Font = Type(15, true);
            summary = LabelAt("", 24, 132, 400, 22, 9.5f);
            summary.ForeColor = accent;
            LabelAt(Lang.T("Находить ПК команды в частной сети. Чтобы только скачивать, оставьте все папки без отметок.",
                "Find team PCs on private networks. Leave all folders unchecked to download only."), 24, 157, 400, 42, 9.5f);
            hint = LabelAt("", 24, 205, 400, 26, 10, true);
            folders = Choices(Lang.T("Раздавать закреплённые файлы", "Share pinned files"), new Rectangle(25, 235, 398, 96), 32, true);
            none = LabelAt(Lang.T("Владелец включает AutoSwarm для общих папок\nв приложении или браузере.",
                "The owner enables AutoSwarm for shared folders\nin the app or browser."), 25, 235, 398, 96, 9.5f);
            none.TextAlign = ContentAlignment.MiddleCenter;
            none.BackColor = card;
            var caption = Lang.T("Лимит отдачи, МиБ/с  ·  0 без лимита", "Upload limit, MiB/s  ·  0 for unlimited");
            LabelAt(caption, 24, 339, 289, 32, 9.5f);
            rate = new SpaceNumber {
                Bounds = new Rectangle(322, 345, 101, 28), Minimum = 0, Maximum = 128, Font = Type(11),
                AccessibleName = caption, Value = lan.AutoRate
            };
            Controls.Add(rate);
            battery = Toggle(Lang.T("Не раздавать от батареи", "Pause uploads on battery"), 375, lan.AutoBattery);
            originalPause = lan.AutoPauseUntil;
            pause = Toggle(Lang.T("Пауза раздачи до завтра", "Pause uploads until tomorrow"), 412, originalPause > DateTime.UtcNow);
            LabelAt(Lang.T("Загрузки закреплённых файлов", "Pinned downloads"), 24, 459, 252, 24, 10, true);
            sent = LabelAt("", 276, 459, 148, 24, 9);
            sent.TextAlign = ContentAlignment.MiddleRight;
            traffic = LabelAt("", 24, 486, 400, 25, 9.5f);
            traffic.ForeColor = accent;
            sources = new ListBox {
                Bounds = new Rectangle(25, 518, 398, 72), DrawMode = DrawMode.OwnerDrawFixed,
                AccessibleName = Lang.T("Источники и скорость", "Sources and speed"),
                ItemHeight = 24, IntegralHeight = false, BorderStyle = BorderStyle.None, Font = Type(9.5f)
            };
            sources.DrawItem += DrawSource;
            Controls.Add(sources);
            empty = LabelAt(Lang.T("Пока нет доступных источников", "No sources available yet"), 25, 518, 398, 72, 9.5f);
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.BackColor = card;
            LabelAt(Lang.T("За сеанс  ·  У источников указана средняя скорость блоков.", "This session  ·  Source rates reflect recent blocks."), 24, 591, 400, 23, 9);
            var cancel = Btn(Lang.T("Отмена", "Cancel"), 25, 622, 190);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            apply = Btn(Lang.T("Сохранить", "Save"), 225, 622, 198, true);
            apply.Click += Save;
            enabled.CheckedChanged += delegate { Options(); UpdateSummary(); };
            folders.SelectedIndexChanged += delegate { Options(); };
            timer.Tick += delegate { RefreshState(); };
            Load += delegate { sources.ItemHeight = (int)Math.Round(24 * ScaleFactor); };
            Shown += delegate {
                lan.RefreshAuto();
                RefreshState();
                timer.Start();
            };
            FormClosed += delegate { timer.Dispose(); };
            RefreshState();
        }

        private SpaceToggle Toggle(string title, int y, bool value)
        {
            var control = new SpaceToggle { Bounds = new Rectangle(24, y, 400, 34), Text = title, Checked = value };
            Controls.Add(control);
            return control;
        }

        private void Options()
        {
            folders.Enabled = enabled.Checked;
            int count = folders.SelectedItems.Count;
            rate.Enabled = battery.Enabled = pause.Enabled = enabled.Checked && count > 0;
            hint.Text = Lang.T("Раздавать закреплённые файлы  ·  ", "Share pinned files  ·  ") + count + " / 32";
            apply.Enabled = !enabled.Checked || count <= 32;
            hint.ForeColor = apply.Enabled ? ink : error;
        }

        private void UpdateSummary()
        {
            string state = lan.AutoStatus;
            summary.Text = enabled.Checked != lan.AutoEnabled
                ? Lang.T("Изменения вступят в силу после сохранения", "Save to apply these changes")
                : state.Length == 0 ? Lang.T("Автоматический поиск выключен", "Automatic discovery is off") : state;
        }

        private void RefreshState()
        {
            UpdateSummary();
            string[] names = lan.AvailableFolders;
            if (available == null || !available.SequenceEqual(names))
            {
                string[] keep = available == null ? lan.AutoFolders : folders.SelectedItems.Cast<string>().ToArray();
                available = names;
                folders.BeginUpdate();
                try
                {
                    folders.Items.Clear();
                    folders.Items.AddRange(names.Union(keep).ToArray());
                    foreach (string name in keep) folders.SetSelected(folders.Items.IndexOf(name), true);
                }
                finally { folders.EndUpdate(); }
                none.Visible = folders.Items.Count == 0;
                folders.Visible = folders.Items.Count != 0;
                Options();
            }
            sent.Text = Lang.T("Отдано ", "Sent ") + VersionInfo.Bytes(lan.LanSent);
            traffic.Text = Lang.T("От ПК  ", "From PCs  ") + VersionInfo.Bytes(lan.LanPinned)
                + Lang.T("      С сервера  ", "      From server  ") + VersionInfo.Bytes(store.ServerPinned);
            string[] next = lan.SourceRows();
            if (rows != null && rows.SequenceEqual(next)) return;
            int top = sources.TopIndex;
            rows = next;
            sources.BeginUpdate();
            try
            {
                sources.Items.Clear();
                sources.Items.AddRange(rows);
                if (top > 0 && top < rows.Length) sources.TopIndex = top;
            }
            finally { sources.EndUpdate(); }
            sources.Visible = rows.Length > 0;
            empty.Visible = rows.Length == 0;
        }

        private void DrawSource(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || rows == null || e.Index >= rows.Length) return;
            var bounds = e.Bounds;
            using (var fill = new SolidBrush((e.State & DrawItemState.Selected) != 0 ? selected : card))
                e.Graphics.FillRectangle(fill, bounds);
            string[] parts = rows[e.Index].Split('\t');
            bounds.Inflate(-(int)(7 * ScaleFactor), 0);
            var left = bounds;
            left.Width = bounds.Width * 48 / 100;
            var right = new Rectangle(left.Right, bounds.Top, bounds.Width-left.Width, bounds.Height);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
            TextRenderer.DrawText(e.Graphics, parts[0], sources.Font, left, ink, flags);
            TextRenderer.DrawText(e.Graphics, parts[1], sources.Font, right, accent, flags | TextFormatFlags.Right);
            e.DrawFocusRectangle();
        }

        private void Save(object sender, EventArgs args)
        {
            try
            {
                var until = !pause.Checked ? DateTime.MinValue :
                    originalPause > DateTime.UtcNow ? originalPause : DateTime.Today.AddDays(1).ToUniversalTime();
                string[] selectedRoots = enabled.Checked ? folders.SelectedItems.Cast<string>().ToArray() : Array.Empty<string>();
                lan.ConfigureAuto(enabled.Checked, selectedRoots, (int)rate.Value, battery.Checked, until);
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
    }

    internal sealed partial class LanShare
    {
        internal string[] SourceRows()
        {
            lock (gate)
            {
                var rows = new string[peers.Count + autoPeers.Count];
                for (int i = 0; i < rows.Length; i++)
                {
                    var p = i < autoPeers.Count ? autoPeers[i] : peers[i-autoPeers.Count];
                    long speed = System.Threading.Interlocked.Read(ref p.Speed);
                    string status = VersionInfo.Bytes(System.Threading.Interlocked.Read(ref p.Bytes));
                    if (p.Offline || p.Retry > DateTime.UtcNow) status = Lang.T("Нет связи", "Offline");
                    else if (speed > 0) status += "   ·   " + VersionInfo.Bytes(speed) + Lang.T("/с", "/s");
                    rows[i] = p.Name + "\t" + status;
                }
                return rows;
            }
        }
    }
}
