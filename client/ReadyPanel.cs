using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class ReadyRecipients : Surface
    {
        const int RowHeight = 44, Limit = 200;
        readonly ListBox people;
        readonly Label count;
        readonly Button toggle, send;
        bool changing;
        internal string[] Selected { get { return people.SelectedItems.Cast<string>().ToArray(); } }

        static int ListHeight(string[] users) { return Math.Min(6, users.Length) * RowHeight; }

        internal ReadyRecipients(string folder, string[] users) : base(350 + ListHeight(users))
        {
            LabelAt(Lang.T("Сообщить о готовности", "Notify when ready"), 24, 105, 398, 37, 18, true);
            LabelAt(folder, 25, 143, 398, 26, 10).ForeColor = accent;
            count = LabelAt("", 25, 180, 236, 32, 10, true);
            toggle = Btn("", 266, 180, 156);
            toggle.Height = 32;
            toggle.ForeColor = accent;
            toggle.Click += delegate { SetAll(people.SelectedIndices.Count != users.Length && users.Length <= Limit); };
            int height = ListHeight(users);
            people = Choices(Lang.T("Получатели", "Recipients"), new Rectangle(26, 220, 396, height), RowHeight, true);
            people.Items.AddRange(users);
            people.SelectedIndexChanged += delegate { if (!changing) UpdateCount(); };
            people.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyData != (Keys.Control | Keys.A) || users.Length > Limit) return;
                SetAll(true);
                e.SuppressKeyPress = true;
            };
            LabelAt(Lang.T("Сначала завершите копирование в Проводнике. Уведомление придёт после загрузки текущих файлов и подпапок.",
                "Finish copying in Explorer first. Recipients will be notified after the current files and subfolders finish uploading."), 25, 224 + height, 398, 52, 9);
            CancelButton = Btn(Lang.T("Отмена", "Cancel"), 26, 282 + height, 148);
            ((Button)CancelButton).DialogResult = DialogResult.Cancel;
            send = Btn(Lang.T("Сообщить о готовности", "Notify when ready"), 184, 282 + height, 238, true);
            send.DialogResult = DialogResult.OK;
            UpdateCount();
        }

        void SetAll(bool select)
        {
            changing = true;
            int top = people.TopIndex;
            people.BeginUpdate();
            try {
                if (select)
                    for (int i = 0; i < people.Items.Count; i++) people.SetSelected(i, true);
                else people.ClearSelected();
                if (top >= 0) people.TopIndex = top;
            } finally {
                changing = false;
                people.EndUpdate();
                UpdateCount();
            }
        }

        void UpdateCount()
        {
            int n = people.SelectedIndices.Count, total = people.Items.Count;
            count.Text = n > Limit ? Lang.T("Не более 200 получателей", "Up to 200 recipients") :
                Lang.T("Получатели  ", "Recipients  ") + n + " / " + total;
            count.ForeColor = n > Limit ? error : ink;
            toggle.Text = n == total || total > Limit ? Lang.T("Снять выбор", "Clear selection") : Lang.T("Выбрать всех", "Select all");
            toggle.Enabled = total <= Limit || n > 0;
            send.Enabled = n > 0 && n <= Limit;
        }
    }

    internal sealed class ReadyFailure : IOException
    {
        internal readonly bool Retry;
        internal ReadyFailure(string message, int code) : base(message)
        {
            Retry = code == 408 || code == 429 || code >= 500;
        }
    }

    internal sealed partial class Dashboard
    {
        sealed class PeopleReply { public string[] members { get; set; } }
        sealed class SentReply { public bool ok { get; set; } public int count { get; set; } }
        readonly List<ReadyJob> readyJobs = new List<ReadyJob>();
        bool sendingReady;
        DateTime readyCheck;
        string readyProgress;

        void StartDeliveries()
        {
            readyJobs.Clear();
            string dir = p.Cache() + ".ready";
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.job"))
                {
                    try { readyJobs.Add(ReadyJob.Load(file)); }
                    catch (Exception) { Note("Veldisk", Lang.T("Не удалось прочитать уведомление о папке.", "Cannot read a pending folder notification.")); }
                }
            }
            catch (IOException) { Note("Veldisk", Lang.T("Не удалось открыть очередь уведомлений.", "Cannot open the notification queue.")); }
            catch (UnauthorizedAccessException) { Note("Veldisk", Lang.T("Нет доступа к очереди уведомлений.", "Cannot access the notification queue.")); }
        }

        async void QueueReadyFolder(string path)
        {
            if (editing || exiting || storage == null || fs == null) return;
            var current = storage;
            var account = p;
            var label = Shortcuts.Visible(path, fs.View);
            if (label == null) return;
            WakeEco();
            editing = true;
            try
            {
                if (current.Offline || !current.CanWrite(path))
                    throw new IOException(Lang.T("Подключитесь к папке с правом записи.", "Connect to a folder with write access."));
                if (readyJobs.Any(j => String.Equals(j.Root, path, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException(Lang.T("Эта папка уже в очереди. Откройте «Готовность папок» в меню Veldisk.",
                        "This folder is already queued. Open Folder notifications in the Veldisk tray menu."));
                var result = await Task.Run(() => CollabApi.Call<PeopleReply>(account, "ready-people", new { path }));
                if (exiting || storage != current) return;
                if (result == null || result.members == null || result.members.Length == 0)
                    throw new IOException(Lang.T("Сначала дайте другим участникам доступ к папке.", "Share this folder with someone first."));
                string[] recipients;
                using (var dialog = new ReadyRecipients(label, result.members))
                {
                    if (dialog.ShowDialog() != DialogResult.OK) return;
                    recipients = dialog.Selected;
                }
                Note("Veldisk", Lang.T("Проверяем содержимое папки…", "Checking the folder…"));
                var job = await Task.Run(() => ReadyJob.Save(account.Cache() + ".ready", current.CaptureFolder(path, recipients)));
                if (exiting || storage != current) return;
                readyJobs.Add(job);
                readyCheck = DateTime.MinValue;
                Note(label, Lang.T("Уведомим после проверки файлов: ", "We'll notify after checking files: ") + job.Count);
            }
            catch (Exception ex)
            {
                if (!exiting) MessageBox.Show(ex.Message, "Veldisk", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally { editing = false; }
        }

        void DeliveryMenu(ContextMenuStrip target)
        {
            if (readyJobs.Count == 0 || storage == null) return;
            var group = new ToolStripMenuItem(Lang.T("Готовность папок", "Folder notifications") + " · " + readyJobs.Count);
            target.Items.Add(group);
            foreach (var item in readyJobs)
            {
                var job = item;
                long bytes;
                int left = storage.FolderPending(job.Root, out bytes, job.Sessions);
                string state = job.Sending ? Lang.T("Проверяем", "Verifying") :
                    job.Error != null ? Lang.T("Нужна проверка", "Needs attention") :
                    storage.Offline ? Lang.T("Ждём сеть", "Waiting for network") :
                    left <= 0 ? Lang.T("В очереди", "Queued") :
                    ProgressText(job, left, bytes);
                var folder = new ToolStripMenuItem(MenuPath(Shortcuts.Visible(job.Root, fs.View)) + " · " + state);
                group.DropDownItems.Add(folder);
                if (job.Error != null)
                {
                    folder.DropDownItems.Add(Lang.T("Что произошло?", "Show details"), null, delegate { MessageBox.Show(job.Error, "Veldisk"); });
                    folder.DropDownItems.Add(Lang.T("Повторить проверку", "Retry verification"), null, delegate {
                        job.Error = null;
                        job.RetryAt = DateTime.MinValue;
                    });
                }
                folder.DropDownItems.Add(Lang.T("Открыть передачи", "Open transfers"), null, delegate { ShowTransfers(); });
                folder.DropDownItems.Add(Lang.T("Отменить уведомление", "Cancel notification"), null, delegate {
                    if (job.Sending) return;
                    try { File.Delete(job.FileName); readyJobs.Remove(job); }
                    catch (Exception ex) { MessageBox.Show(ex.Message, "Veldisk"); }
                }).Enabled = !job.Sending;
            }
        }

        static string ProgressText(ReadyJob job, int left, long bytes)
        {
            return Lang.T("Отправлено ", "Uploaded ") + (job.Count - left) + "/" + job.Count +
                Lang.T(" · осталось ", " · remaining ") + VersionInfo.Bytes(bytes);
        }

        async void PollDeliveries()
        {
            if (readyJobs.Count == 0) readyProgress = null;
            if (readyJobs.Count == 0 || sendingReady || exiting || editing || storage == null ||
                storage.Offline || DateTime.UtcNow < readyCheck || (menu != null && menu.Visible)) return;
            readyCheck = DateTime.UtcNow.AddSeconds(3);
            readyProgress = null;
            ReadyJob job = null;
            foreach (var item in readyJobs)
            {
                long bytes;
                if (item.RetryAt > DateTime.UtcNow) continue;
                int left = storage.FolderPending(item.Root, out bytes, item.Sessions);
                if (left > 0 && readyProgress == null) readyProgress = ProgressText(item, left, bytes);
                if (left == 0)
                {
                    if (item.Sessions.Count != 0) item.Sessions = new HashSet<string>();
                    job = item;
                    break;
                }
            }
            if (job == null) return;
            var account = p;
            var current = storage;
            sendingReady = job.Sending = true;
            try
            {
                await Task.Run(delegate {
                    var reply = CollabApi.Call<SentReply>(account, "ready-folder", job.Payload());
                    if (reply == null || !reply.ok || reply.count != job.Count)
                        throw new IOException(Lang.T("Сервер не подтвердил уведомление.", "The server did not confirm delivery."));
                    File.Delete(job.FileName);
                });
                if (exiting || current != storage) return;
                readyJobs.Remove(job);
                Note(Lang.T("Папка готова", "Folder ready"), Lang.T("На сервере файлов: ", "Files on server: ") + job.Count +
                    Lang.T(" · Уведомление отправлено", " · Notification sent"));
            }
            catch (Exception ex)
            {
                if (exiting || current != storage) return;
                var failure = ex as ReadyFailure;
                bool retry = failure != null ? failure.Retry : ex.InnerException is WebException;
                job.RetryAt = retry ? DateTime.UtcNow.AddSeconds(Math.Min(120, 5 << Math.Min(5, job.Attempts++))) : DateTime.MaxValue;
                if (job.Error == null) Note(Lang.T("Готовность папок", "Folder notifications"), ex.Message);
                job.Error = ex.Message;
            }
            finally { job.Sending = sendingReady = false; }
        }
    }
}
