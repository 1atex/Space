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
        readonly CheckedListBox people;
        internal string[] Selected { get { return people.CheckedItems.Cast<string>().ToArray(); } }

        internal ReadyRecipients(string folder, string[] users) : base(545)
        {
            LabelAt(Lang.T("Сообщить о готовности", "Notify when ready"), 26, 105, 398, 37, 16, true);
            var path = LabelAt(folder, 26, 144, 398, 27, 10);
            path.AutoEllipsis = true;
            path.UseMnemonic = false;
            LabelAt(Lang.T("Кто получит уведомление о папке?", "Who should get a folder notification?"), 26, 177, 398, 26, 10);
            people = new CheckedListBox { Bounds = new Rectangle(28, 207, 392, 200), CheckOnClick = true,
                BorderStyle = BorderStyle.FixedSingle, BackColor = surface, ForeColor = ink, IntegralHeight = false };
            Controls.Add(people);
            foreach (var user in users) people.Items.Add(user);
            LabelAt(Lang.T("Дождитесь окончания копирования в Проводнике. Включены только текущие файлы и подпапки.",
                "Finish copying in Explorer first. Only the current files and subfolders will be included."), 26, 415, 398, 54, 9).ForeColor = muted;
            CancelButton = Btn(Lang.T("Отмена", "Cancel"), 26, 480, 148);
            ((Button)CancelButton).DialogResult = DialogResult.Cancel;
            var send = Btn(Lang.T("Сообщить о готовности", "Notify when ready"), 184, 480, 238, true);
            send.Enabled = false;
            send.DialogResult = DialogResult.OK;
            people.ItemCheck += delegate(object sender, ItemCheckEventArgs e) {
                int count = people.CheckedItems.Count + (e.NewValue == CheckState.Checked ? 1 : -1);
                send.Enabled = count > 0 && count <= 200;
            };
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
                    catch (Exception) { Note("Space", Lang.T("Не удалось прочитать уведомление о папке.", "Cannot read a pending folder notification.")); }
                }
            }
            catch (IOException) { Note("Space", Lang.T("Не удалось открыть очередь уведомлений.", "Cannot open the notification queue.")); }
            catch (UnauthorizedAccessException) { Note("Space", Lang.T("Нет доступа к очереди уведомлений.", "Cannot access the notification queue.")); }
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
                    throw new IOException(Lang.T("Эта папка уже в очереди. Откройте «Готовность папок» в меню Space.",
                        "This folder is already queued. Open Folder notifications in the Space tray menu."));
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
                Note("Space", Lang.T("Проверяем содержимое папки…", "Checking the folder…"));
                var job = await Task.Run(() => ReadyJob.Save(account.Cache() + ".ready", current.CaptureFolder(path, recipients)));
                if (exiting || storage != current) return;
                readyJobs.Add(job);
                readyCheck = DateTime.MinValue;
                Note(label, Lang.T("Уведомим после проверки файлов: ", "We'll notify after checking files: ") + job.Count);
            }
            catch (Exception ex)
            {
                if (!exiting) MessageBox.Show(ex.Message, "Space", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
                    folder.DropDownItems.Add(Lang.T("Что произошло?", "Show details"), null, delegate { MessageBox.Show(job.Error, "Space"); });
                    folder.DropDownItems.Add(Lang.T("Повторить проверку", "Retry verification"), null, delegate {
                        job.Error = null;
                        job.RetryAt = DateTime.MinValue;
                    });
                }
                folder.DropDownItems.Add(Lang.T("Открыть передачи", "Open transfers"), null, delegate { ShowTransfers(); });
                folder.DropDownItems.Add(Lang.T("Отменить уведомление", "Cancel notification"), null, delegate {
                    if (job.Sending) return;
                    try { File.Delete(job.FileName); readyJobs.Remove(job); }
                    catch (Exception ex) { MessageBox.Show(ex.Message, "Space"); }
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
