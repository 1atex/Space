using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class CachePanel : Surface
    {
        private readonly OfflineStore store;
        private readonly Label location, usage, summary;
        private readonly Button relocate, clear, automatic, cloud, saver;
        private readonly Timer timer = new Timer { Interval = 1200 };
        private bool working;
        private readonly string drive;

        internal CachePanel(string letter, SpaceFs volume, OfflineStore store) : base(670)
        {
            this.store = store;
            drive = letter.TrimEnd(':') + ":";
            Text = Lang.T("Кеш на диске · Veldisk", "Disk cache · Veldisk");
            LabelAt(Lang.T("Кеш на диске", "Disk cache"), 26, 105, 398, 37, 16, true);
            usage = LabelAt("", 26, 145, 396, 46, 10);
            LabelAt(Lang.T("Режим по умолчанию", "Default mode"),26,195,396,28,10,true);
            automatic = Btn(Lang.T("Автоматически", "Automatic"),26,230,193);
            cloud = Btn(Lang.T("Только в облаке", "Online only"),229,230,193);
            automatic.Height=cloud.Height=36;
            automatic.Click += delegate {
                if (!store.Automatic("/")) Run(() => store.SetAutomatic("/",true));
            };
            cloud.Click += delegate {
                if (!store.Automatic("/")) return;
                if (store.AutoBytes > 0 && !Confirm(Lang.T("Очистить автокеш и выключить его по умолчанию?", "Clear the automatic cache and turn it off by default?"),
                        Lang.T("Закреплённые папки и индивидуальные настройки сохранятся.", "Pinned folders and individual settings will stay in place."))) return;
                Run(() => store.SetAutomatic("/",false));
            };
            LabelAt(Lang.T("Veldisk запоминает часто читаемые блоки. Задать режим для отдельной папки можно в меню Проводника.", "Veldisk caches frequently read data. Use the Explorer menu to change the mode for one folder."),26,272,396,44,9);
            clear = Btn(Lang.T("Очистить автокеш", "Clear auto cache"),26,323,396);
            clear.Click += delegate {
                if (Confirm(Lang.T("Очистить автоматический кеш?", "Clear the automatic cache?"), Lang.T("Закреплённые папки, очередь отправки и файлы на сервере сохранятся.", "Pinned folders, queued uploads and files on the server will stay in place.")))
                    Run(store.ClearAutomatic);
            };
            LabelAt(Lang.T("Экономия трафика", "Data saver"),26,378,242,30,10,true);
            saver=Btn("",283,373,139);
            saver.Height=36;
            saver.Click+=delegate { Run(()=>store.SetDataSaver(!store.DataSaver)); };
            LabelAt(Lang.T("Для мобильного интернета. Читаем небольшими блоками без предзагрузки видео. Закреплённые папки обновляются.", "For mobile connections. Reads smaller blocks without preloading video. Pinned folders still refresh."),26,415,396,45,9);
            LabelAt(Lang.T("Папка кеша", "Cache folder"),26,464,396,27,10,true);
            location = LabelAt("",26,491,396,35,9);
            location.Cursor = Cursors.Hand;
            location.Click += delegate { MessageBox.Show(this,store.Location,Lang.T("Папка кеша", "Cache folder")); };
            relocate = Btn(Lang.T("Перенести кеш…", "Move cache…"),26,539,396,true);
            relocate.Click += delegate { MoveCopies(); };
            summary = LabelAt("",26,591,396,67,9);
            timer.Tick += delegate { UpdateInfo(); };
            FormClosing += delegate(object sender,FormClosingEventArgs e) {
                if (working && e.CloseReason == CloseReason.UserClosing) e.Cancel=true;
            };
            FormClosed += delegate { timer.Dispose(); };
            UpdateInfo();
            timer.Start();
        }

        private bool Confirm(string title,string text)
        {
            return MessageBox.Show(this,title+"\r\n\r\n"+text,"Veldisk",MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private static string Bytes(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes/1073741824d).ToString("0.##")+Lang.T(" ГиБ", " GiB");
            if (bytes >= 1L << 20) return (bytes/1048576d).ToString("0.#")+Lang.T(" МиБ", " MiB");
            if (bytes >= 1024) return (bytes/1024d).ToString("0.#")+Lang.T(" КиБ", " KiB");
            return bytes+Lang.T(" Б", " B");
        }

        private void UpdateInfo()
        {
            if (working) return;
            long auto=store.AutoBytes, total=store.UsedBytes;
            usage.Text=Lang.T("Занято ", "Using ")+Bytes(total)+Lang.T(" из ", " of ")+store.LimitGiB+Lang.T(" ГиБ\r\nЗакреплено ", " GiB\r\nPinned ")+Bytes(Math.Max(0,total-auto))+Lang.T("     ·     Автокеш ", "     ·     Auto cache ")+Bytes(auto);
            location.Text=store.Unavailable ? Lang.T("Диск кеша недоступен", "Cache drive unavailable") : Path.GetDirectoryName(store.Location);
            automatic.Enabled = cloud.Enabled = saver.Enabled = !store.Unavailable;
            saver.Text=store.DataSaver ? Lang.T("Включена", "On") : Lang.T("Выключена", "Off");
            saver.BackColor=store.DataSaver ? primaryFill : secondary;
            saver.ForeColor=store.DataSaver ? onPrimary : ink;
            bool on = store.Automatic("/");
            automatic.BackColor = on ? primaryFill : secondary;
            cloud.BackColor = on ? secondary : primaryFill;
            automatic.ForeColor = on ? onPrimary : ink;
            cloud.ForeColor = on ? ink : onPrimary;
            clear.Enabled = auto>0 && !store.Unavailable;
            relocate.Enabled = !store.Busy && !store.Unavailable;
            summary.Text = store.Unavailable ? store.Status :
                store.Busy ? Lang.T("Перенос будет доступен после синхронизации папок.", "You can move the cache when folders finish syncing.") :
                Lang.T("Переносятся только закреплённые папки и автокеш. Очередь отправки останется на системном диске.", "Only pinned folders and the automatic cache will move. Queued uploads stay on the system drive.");
        }

        private async void Run(Action operation)
        {
            if (working) return;
            working=true;
            timer.Stop();
            relocate.Enabled=automatic.Enabled=cloud.Enabled=clear.Enabled=saver.Enabled=false;
            summary.Text=Lang.T("Сохраняем изменения…", "Saving changes…");
            try { await Task.Run(operation); }
            catch (Exception ex) {
                if (!IsDisposed) MessageBox.Show(this,ex.Message,Lang.T("Кеш на диске", "Disk cache"),MessageBoxButtons.OK,MessageBoxIcon.Warning);
            }
            finally
            {
                working=false;
                if (!IsDisposed)
                {
                    UpdateInfo();
                    timer.Start();
                }
            }
        }

        private void MoveCopies()
        {
            using (var picker = new FolderBrowserDialog {
                Description=Lang.T("Выберите папку на локальном диске NTFS для кеша Veldisk.", "Choose a local NTFS folder for the Veldisk cache."),
                RootFolder=Environment.SpecialFolder.MyComputer, ShowNewFolderButton=true
            })
            {
                if (picker.ShowDialog(this)!=DialogResult.OK) return;
                string path=picker.SelectedPath;
                if (path.StartsWith(drive,StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this,Lang.T("Выберите локальный диск вне Veldisk.", "Choose a local drive outside Veldisk."),Lang.T("Кеш на диске", "Disk cache"));
                    return;
                }
                if (!Confirm(Lang.T("Перенести копии в «", "Move copies to «")+path+"»?",
                    Lang.T("Veldisk создаст отдельный каталог. После успешного копирования прежний кеш будет очищен.", "Veldisk will create a separate folder and clear the old cache once the copy succeeds."))) return;
                var clock=Stopwatch.StartNew();
                IProgress<string> progress=new Progress<string>(text => {
                    if (!IsDisposed && working) summary.Text=text;
                });
                Run(() => store.MoveCache(path,delegate(long done,long total) {
                    if (clock.ElapsedMilliseconds < 240) return;
                    clock.Restart();
                    progress.Report(Lang.T("Переносим кеш  ·  ", "Moving cache  ·  ")+Bytes(done)+Lang.T(" из ", " of ")+Bytes(total));
                }));
            }
        }
    }
}
