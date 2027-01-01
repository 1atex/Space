using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed partial class MigrationPanel : Surface
    {
        internal static string Title { get { return Lang.T("Перенос и резервные копии", "Transfers and backups"); } }
        internal static string BackupTitle { get { return Lang.T("Копии сервера", "Server backups"); } }
        readonly Profile profile;
        readonly Storage storage;
        readonly SpaceFs volume;
        readonly Action refresh;
        readonly Action<string> notify;
        readonly string file;
        readonly SpaceChoice mode, conflicts;
        readonly TextBox source, destination, details;
        readonly Button from, to, start, cancel, settings, team;
        readonly Label summary, hint;
        readonly Panel bar, fill;
        readonly System.Windows.Forms.Timer pulse = new System.Windows.Forms.Timer { Interval = 350 };
        MigrationRequest resume;
        CancellationTokenSource stop;
        PortablePlan plan;
        PortableProgress progress;
        bool copying;
        string percent;
        internal int Progress { get; private set; }
        bool Import { get { return mode.SelectedIndex == 0; } }
        bool Zip { get { return mode.SelectedIndex == 2; } }
        internal bool Busy { get { return stop != null; } }
        internal string Status
        {
            get
            {
                return copying ? Lang.T("Перенос ", "Transfer ") + percent : Lang.T("Проверка…", "Checking…");
            }
        }

        internal MigrationPanel(Profile account, bool owner, Storage store, SpaceFs fs,
                                Action profiles, Action openTeam, Action openBackups, Action reload, Action<string> completed)
            : base(716)
        {
            profile = account;
            storage = store;
            volume = fs;
            refresh = reload;
            notify = completed;
            Text = Title + " · Veldisk";
            LabelAt(Title, 23, 98, 403, 37, 16, true);
            LabelAt(account.username + "  ·  " + account.server, 25, 137, owner ? 249 : 398, 24, 9);
            if (owner)
            {
                var backups = new LinkLabel {
                    Bounds = new Rectangle(276, 135, 147, 28), Text = BackupTitle,
                    LinkColor = accent, Font = Type(10), TextAlign = ContentAlignment.MiddleRight,
                    LinkBehavior = LinkBehavior.HoverUnderline
                };
                backups.LinkClicked += delegate { if (openBackups != null) openBackups(); };
                Controls.Add(backups);
            }
            mode = Choice(175, Lang.T("Операция", "Action"),
                Lang.T("Загрузить с ПК на диск Veldisk", "Import from PC to Veldisk"),
                Lang.T("Сохранить копию на ПК", "Export to a folder on this PC"),
                Lang.T("Скачать архив ZIP64", "Export a ZIP64 archive"));
            hint = LabelAt("", 25, 211, 399, 40, 9);
            source = Field(260, Lang.T("Откуда", "Source"), out from);
            destination = Field(326, Lang.T("Куда", "Destination"), out to);
            LabelAt(Lang.T("Если имя занято", "When names match"), 25, 393, 398, 21, 9);
            conflicts = Choice(418, Lang.T("Совпадение имён", "Conflicts"),
                Lang.T("Пропустить совпадения", "Skip existing files"),
                Lang.T("Сохранить обе копии", "Keep both copies"),
                Lang.T("Заменить после подтверждения", "Replace after confirmation"));
            summary = LabelAt("", 25, 459, 399, 26, 10, true);
            bar = new Panel { Bounds = new Rectangle(25, 490, 398, 4), BackColor = divider };
            fill = new Panel { BackColor = primaryFill, Width = 0, Dock = DockStyle.Left };
            bar.Controls.Add(fill);
            Controls.Add(bar);
            details = new TextBox {
                Bounds = new Rectangle(25, 506, 398, 63), Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None,
                ScrollBars = ScrollBars.None, Font = Type(9), AccessibleName = Lang.T("Подробности", "Details")
            };
            details.TextChanged += delegate {
                if (details.TextLength == 0) return;
                int measured = TextRenderer.MeasureText(details.Text, details.Font,
                    new Size(details.ClientSize.Width, Int32.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
                var style = measured > details.ClientSize.Height ? ScrollBars.Vertical : ScrollBars.None;
                if (details.ScrollBars != style) details.ScrollBars = style;
            };
            Controls.Add(details);
            cancel = Btn("", 25, 583, 140);
            start = Btn("", 174, 583, 249, true);
            settings = Btn(Lang.T("Перенос настроек", "Transfer settings"), 25, 645, owner ? 193 : 398);
            team = Btn(Lang.T("Перенос команды", "Transfer team"), 226, 645, 197);
            team.Visible = owner;
            ((ActionButton)settings).Glyph = "settings";
            ((ActionButton)team).Glyph = "people";
            AcceptButton = start;

            settings.Click += delegate { if (profiles != null && !Busy) { Close(); profiles(); } };
            team.Click += delegate { if (openTeam != null && !Busy) openTeam(); };
            mode.SelectedIndexChanged += delegate { ClearPaths(); };
            conflicts.SelectedIndexChanged += delegate { ResetPlan(); };
            from.Click += delegate { Choose(true); };
            to.Click += delegate { Choose(false); };
            cancel.Click += delegate {
                if (Busy)
                {
                    stop.Cancel();
                    cancel.Enabled = false;
                    summary.Text = Lang.T("Остановка…", "Stopping…");
                }
                else
                {
                    if (resume != null && file != null)
                    {
                        try { File.Delete(file); }
                        catch (IOException e) { ShowError(e); return; }
                        catch (UnauthorizedAccessException e) { ShowError(e); return; }
                    }
                    resume = null;
                    conflicts.SelectedIndex = 0;
                    ClearPaths();
                }
            };
            start.Click += delegate { ProcessSelection(); };
            pulse.Tick += delegate { ShowProgress(); };
            ClearPaths();
            if (store != null)
            {
                file = account.Cache() + ".transfer";
                try { RestoreSelection(); }
                catch (Exception e) { ShowError(e); }
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            details.BackColor = surface;
            details.ForeColor = muted;
        }

        SpaceChoice Choice(int top, string title, params string[] labels)
        {
            var box = new SpaceChoice { Bounds = new Rectangle(25, top, 398, 31), AccessibleName = title };
            box.Items.AddRange(labels);
            box.SelectedIndex = 0;
            Controls.Add(box);
            return box;
        }

        TextBox Field(int y, string title, out Button browse)
        {
            LabelAt(title, 25, y, 397, 21, 9);
            var field = new TextBox { Bounds = new Rectangle(25, y + 26, 288, 28), ReadOnly = true, AccessibleName = title };
            Controls.Add(field);
            browse = Btn(Lang.T("Выбрать", "Browse"), 320, y + 21, 103);
            browse.AccessibleName = title + " · " + browse.Text;
            browse.Height = 36;
            return field;
        }

        void ClearPaths()
        {
            source.Text = destination.Text = "";
            hint.Text = Import
                ? Lang.T("Всё содержимое выбранной папки попадёт на диск Veldisk. Участники с доступом увидят новые файлы.",
                         "The contents of the selected folder will be uploaded to Veldisk and visible to members with access.")
                : Zip
                    ? Lang.T("В архив войдут подпапки и список SHA-256. После остановки архив создаётся заново.",
                             "The archive includes subfolders and a SHA-256 manifest. A stopped archive restarts from scratch.")
                    : Lang.T("Сохраните файлы и список SHA-256. Копию можно открыть без Veldisk и подключения к серверу.",
                             "Save files and a SHA-256 manifest. Open this copy without Veldisk or a server connection.");
            ResetPlan();
        }

        void ResetPlan()
        {
            plan = null;
            start.Enabled = source.Text.Length > 0 && destination.Text.Length > 0;
            start.Text = Lang.T("Проверить", "Preview");
            cancel.Text = Lang.T("Сбросить", "Reset");
            summary.ForeColor = ink;
            summary.Text = start.Enabled ? Lang.T("Сначала проверим файлы", "Ready to check the files")
                                         : Lang.T("Выберите пути", "Choose source and destination");
            fill.Width = 0;
            details.Text = Lang.T("Проверка покажет размер, свободное место и совпадения имён до записи файлов.",
                                  "Preview size, free space and name conflicts before writing any files.");
        }

        string DrivePath(string remote)
        {
            return profile.drive + ":" + volume.View.Show(remote).Replace('/', '\\');
        }

        void RestoreSelection()
        {
            resume = MigrationRequest.Read(file);
            if (resume == null) return;
            mode.SelectedIndex = resume.Mode;
            conflicts.SelectedIndex = resume.Conflict;
            string drive = DrivePath(resume.Remote);
            string id;
            string remote = MigrationRequest.Resolve(profile, volume.View, drive, Import, out id);
            if (id != resume.FolderId || remote != resume.Remote)
                throw new IOException(Lang.T("Изменились права или папка Veldisk. Выберите пути заново.", "Veldisk access or folder changed. Choose paths again."));
            string local = MigrationRequest.LocalPath(resume.Local, profile.drive, Zip);
            source.Text = Import ? local : drive;
            destination.Text = Import ? drive : local;
            ResetPlan();
            summary.Text = Lang.T("Незавершённый перенос", "Unfinished transfer");
            details.Text = Lang.T("Проверьте выбранные пути. Перед продолжением Veldisk повторно сверит файлы.",
                                  "Review the paths. Veldisk will check the files again before resuming.");
        }

        void Choose(bool first)
        {
            bool cloud = Import != first;
            string caption = cloud ? Lang.T("Папка на диске Veldisk", "Folder on the Veldisk drive")
                                   : Lang.T("Локальная папка на ПК", "Local folder on this PC");
            var field = first ? source : destination;
            try
            {
                string selected;
                if (!first && Zip)
                {
                    using (var dialog = new SaveFileDialog { Filter = "ZIP (*.zip)|*.zip", FileName = "Space.zip",
                        DefaultExt = "zip", RestoreDirectory = true, OverwritePrompt = false })
                    {
                        if (dialog.ShowDialog(this) != DialogResult.OK) return;
                        selected = dialog.FileName;
                    }
                }
                else
                {
                    using (var dialog = new FolderBrowserDialog { Description = caption, ShowNewFolderButton = !first,
                        SelectedPath = field.Text.Length != 0 ? field.Text : cloud ? profile.drive + @":\" : "" })
                    {
                        if (dialog.ShowDialog(this) != DialogResult.OK) return;
                        selected = dialog.SelectedPath;
                    }
                }
                if (cloud)
                {
                    string id;
                    MigrationRequest.Resolve(profile, volume.View, selected, Import, out id);
                }
                else MigrationRequest.LocalPath(selected, profile.drive, !first && Zip);
                field.Text = selected;
                field.SelectionStart = field.TextLength;
                field.ScrollToCaret();
                ResetPlan();
            }
            catch (Exception e) { ShowError(e); }
        }

        MigrationRequest Selection()
        {
            if (storage == null || volume == null || storage.Offline)
                throw new IOException(Lang.T("Подключите диск Veldisk к серверу.", "Connect your Veldisk drive to the server."));
            if (storage.Busy)
                throw new IOException(Lang.T("Дождитесь отправки файлов из очереди.", "Wait for queued uploads to finish."));
            string id;
            string remote = MigrationRequest.Resolve(profile, volume.View, Import ? destination.Text : source.Text, Import, out id);
            string local = MigrationRequest.LocalPath(Import ? source.Text : destination.Text, profile.drive, Zip);
            if (Import && !storage.CanWrite(remote))
                throw new UnauthorizedAccessException(Lang.T("Папка доступна только для чтения.", "This folder is read-only."));
            return new MigrationRequest { Remote = remote, Local = local, Mode = mode.SelectedIndex,
                FolderId = id, Conflict = conflicts.SelectedIndex };
        }

        void SetBusy(bool active)
        {
            mode.Enabled = conflicts.Enabled = from.Enabled = to.Enabled = settings.Enabled = team.Enabled = !active;
            cancel.Enabled = true;
            if (active)
            {
                start.Enabled = false;
                percent = "";
                Progress = -1;
                summary.Text = Status;
                summary.ForeColor = accent;
                details.Text = copying ? Lang.T("Окно можно закрыть. Прогресс доступен в разделе «Передачи».",
                    "You can close this window. Check progress in Transfers.") : Lang.T("Проверяем дерево папок…", "Checking folders…");
                cancel.Text = Lang.T("Остановить", "Stop");
                start.Text = copying ? Lang.T("Выполняется…", "In progress…") : Lang.T("Проверяем…", "Checking…");
                if (copying) pulse.Start();
            }
            else
            {
                pulse.Stop();
                cancel.Text = Lang.T("Сбросить", "Reset");
                start.Enabled = source.Text.Length > 0 && destination.Text.Length > 0;
            }
        }

        void ShowProgress()
        {
            var current = Volatile.Read(ref progress);
            if (current == null || !Busy || stop.IsCancellationRequested) return;
            double part = current.TotalBytes > 0 ? (double)current.Bytes / current.TotalBytes :
                          (double)current.Completed / Math.Max(1, current.Total);
            part = Math.Max(0, Math.Min(1, part));
            Progress = (int)(part * 100);
            percent = Progress + "%";
            summary.Text = percent + "   ·   " + current.Completed + " / " + current.Total + "   ·   " +
                           VersionInfo.Bytes(current.Bytes) + " / " + VersionInfo.Bytes(current.TotalBytes);
            fill.Width = (int)(bar.Width * part);
            if (details.Text != current.Current) details.Text = current.Current;
        }

        string checkedFolder;
        void ShowPreview(PortablePlan next, MigrationRequest request)
        {
            if (request.Import)
            {
                var root = profile.folders.FirstOrDefault(x => x.id == request.FolderId);
                if (root == null) throw new UnauthorizedAccessException();
                if (root.quotaBytes > 0)
                {
                    long free = Math.Max(0, root.quotaBytes - root.usedBytes);
                    next.AvailableBytes = next.AvailableBytes < 0 ? free : Math.Min(free, next.AvailableBytes);
                    long growth = next.Items.Where(f => !f.Directory).Sum(f => Math.Max(0L, f.Size - Math.Max(f.OldSize, 0)));
                    if (growth > free)
                    {
                        next.CanRun = false;
                        next.Warnings = new[] { Lang.T("Недостаточно места в общей папке.", "Not enough space in the shared folder.") }
                            .Concat(next.Warnings).ToArray();
                    }
                }
            }
            summary.Text = Lang.T("Файлы · ", "Files · ") + next.Files + Lang.T("    Папки · ", "    Folders · ") + next.Folders +
                           "    " + VersionInfo.Bytes(next.Bytes);
            summary.ForeColor = next.CanRun ? ink : error;
            string available = next.AvailableBytes < 0 ? Lang.T("неизвестно", "unknown") : VersionInfo.Bytes(next.AvailableBytes);
            details.Text = Lang.T("Свободно · ", "Free · ") + available + Lang.T("    Совпадения · ", "    Conflicts · ") +
                           next.Conflicts + Lang.T("    Пропущено · ", "    Skipped · ") + next.Skipped +
                           Environment.NewLine + (next.Warnings.Length == 0 ?
                           next.CanRun ? Lang.T("Можно начать перенос.", "Ready to transfer.") : Lang.T("Нечего переносить.", "Nothing to transfer.")
                           : String.Join(Environment.NewLine, next.Warnings));
            checkedFolder = request.FolderId;
            plan = next.CanRun ? next : null;
            start.Text = !next.CanRun ? Lang.T("Проверить заново", "Preview again") :
                next.Conflict == PortableConflict.Replace && next.Conflicts > 0 ? Lang.T("Заменить…", "Replace…") :
                Lang.T("Начать перенос", "Start transfer");
        }

        void ShowResult(PortableResult result)
        {
            summary.Text = Lang.T("Готово · ", "Completed · ") + result.Completed +
                Lang.T("    Пропуск · ", "    Skipped · ") + result.Skipped + Lang.T("    Ошибки · ", "    Failed · ") + result.Failed;
            summary.ForeColor = result.Failed == 0 ? success : error;
            start.Text = result.Failed == 0 ? Lang.T("Проверить заново", "Preview again") : Lang.T("Проверить и повторить", "Review and retry");
            if (result.Failed == 0)
            {
                fill.Width = bar.Width;
                details.Text = String.IsNullOrEmpty(result.Manifest) ? Lang.T("Передача завершена.", "Transfer complete.") :
                    Lang.T("Копия с SHA-256", "Copy with SHA-256") + Environment.NewLine + result.Manifest;
                File.Delete(file);
                resume = null;
            }
            else details.Text = String.Join(Environment.NewLine, result.Errors);
        }

        void ShowError(Exception ex)
        {
            plan = null;
            summary.ForeColor = error;
            summary.Text = Lang.T("Проверьте перенос", "Check transfer");
            details.Text = ex.Message;
            start.Text = Lang.T("Проверить заново", "Preview again");
        }

        async void ProcessSelection()
        {
            if (Busy) return;
            try
            {
                var request = Selection();
                var checkedPlan = plan;
                if (checkedPlan != null)
                {
                    if (request.Remote != checkedPlan.Remote || checkedFolder != request.FolderId)
                        throw new IOException(Lang.T("Папка изменилась. Проверьте пути заново.", "Folder changed. Review the paths again."));
                    if (checkedPlan.Conflict == PortableConflict.Replace && checkedPlan.Conflicts > 0 &&
                        MessageBox.Show(this, Lang.T("Заменить существующие файлы в месте назначения?", "Replace existing files at the destination?") +
                            Environment.NewLine + destination.Text + Environment.NewLine +
                            Lang.T("Совпадения · ", "Conflicts · ") + checkedPlan.Conflicts,
                            Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    request.Save(file);
                    resume = request;
                }
                stop = new CancellationTokenSource();
                var token = stop.Token;
                copying = checkedPlan != null;
                plan = null;
                fill.Width = 0;
                SetBusy(true);
                if (!copying)
                {
                    var src = source.Text;
                    var dest = destination.Text;
                    PortablePlan outcome = await Task.Run(delegate {
                        return PortableTransfer.Preview(src, dest, request.Import, request.Zip, (PortableConflict)request.Conflict,
                            token, request.Import ? storage.MigrationClient : null, request.Remote, profile.Cache() + "/" + request.FolderId);
                    });
                    if (!Disposing && !IsDisposed) ShowPreview(outcome, request);
                }
                else
                {
                    var result = await Task.Run(delegate {
                        return PortableTransfer.Run(checkedPlan, value => Volatile.Write(ref progress, value),
                            token, request.Import ? storage.MigrationClient : null, request.Remote);
                    });
                    if (!Disposing && !IsDisposed) ShowResult(result);
                }
            }
            catch (OperationCanceledException)
            {
                if (IsDisposed || Disposing) return;
                summary.ForeColor = muted;
                summary.Text = Lang.T("Остановлено", "Stopped");
                details.Text = Lang.T("Проверьте файлы ещё раз, чтобы продолжить.", "Preview again to continue.");
                start.Text = Lang.T("Проверить заново", "Preview again");
            }
            catch (Exception ex) { if (!IsDisposed && !Disposing) ShowError(ex); }
            finally
            {
                if (stop != null)
                {
                    stop.Dispose();
                    stop = null;
                    progress = null;
                    if (!IsDisposed && !Disposing)
                    {
                        SetBusy(false);
                        if (copying && Import) { storage.Refresh(); refresh(); }
                        if (!Visible)
                        {
                            if (copying) notify(summary.Text);
                            Close();
                        }
                    }
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (Busy && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                if (!copying) stop.Cancel();
                Hide();
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                pulse.Dispose();
                if (stop != null) stop.Cancel();
                plan = null;
            }
            base.Dispose(disposing);
        }
    }
}
