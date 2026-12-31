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
            Text = "Кеш на диске · Space";
            LabelAt("Кеш на диске", 26, 105, 398, 37, 16, true);
            usage = LabelAt("", 26, 145, 396, 46, 10);
            LabelAt("Режим по умолчанию",26,195,396,28,10,true);
            automatic = Btn("Автоматически",26,230,193);
            cloud = Btn("Только в облаке",229,230,193);
            automatic.Height=cloud.Height=36;
            automatic.Click += delegate {
                if (!store.Automatic("/")) Run(() => store.SetAutomatic("/",true));
            };
            cloud.Click += delegate {
                if (!store.Automatic("/")) return;
                if (store.AutoBytes > 0 && !Confirm("Очистить автокеш и выключить его по умолчанию?",
                        "Закреплённые папки и индивидуальные настройки сохранятся.")) return;
                Run(() => store.SetAutomatic("/",false));
            };
            LabelAt("Space запоминает часто читаемые блоки. Задать режим для отдельной папки можно в меню Проводника.",26,272,396,44,9);
            clear = Btn("Очистить автокеш",26,323,396);
            clear.Click += delegate {
                if (Confirm("Очистить автоматический кеш?", "Закреплённые папки, очередь отправки и файлы на сервере сохранятся."))
                    Run(store.ClearAutomatic);
            };
            LabelAt("Экономия трафика",26,378,242,30,10,true);
            saver=Btn("",283,373,139);
            saver.Height=36;
            saver.Click+=delegate { Run(()=>store.SetDataSaver(!store.DataSaver)); };
            LabelAt("Для мобильного интернета. Читаем небольшими блоками без предзагрузки видео. Закреплённые папки обновляются.",26,415,396,45,9);
            LabelAt("Папка кеша",26,464,396,27,10,true);
            location = LabelAt("",26,491,396,35,9);
            location.Cursor = Cursors.Hand;
            location.Click += delegate { MessageBox.Show(this,store.Location,"Папка кеша"); };
            relocate = Btn("Перенести кеш…",26,539,396,true);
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
            return MessageBox.Show(this,title+"\r\n\r\n"+text,"Space",MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private static string Bytes(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes/1073741824d).ToString("0.##")+" ГиБ";
            if (bytes >= 1L << 20) return (bytes/1048576d).ToString("0.#")+" МиБ";
            if (bytes >= 1024) return (bytes/1024d).ToString("0.#")+" КиБ";
            return bytes+" Б";
        }

        private void UpdateInfo()
        {
            if (working) return;
            long auto=store.AutoBytes, total=store.UsedBytes;
            usage.Text="Занято "+Bytes(total)+" из "+store.LimitGiB+" ГиБ\r\nЗакреплено "+Bytes(Math.Max(0,total-auto))+"     ·     Автокеш "+Bytes(auto);
            location.Text=store.Unavailable ? "Диск кеша недоступен" : Path.GetDirectoryName(store.Location);
            automatic.Enabled = cloud.Enabled = saver.Enabled = !store.Unavailable;
            saver.Text=store.DataSaver ? "Включена" : "Выключена";
            saver.BackColor=store.DataSaver ? blue : secondary;
            saver.ForeColor=store.DataSaver ? Color.White : ink;
            bool on = store.Automatic("/");
            automatic.BackColor = on ? blue : secondary;
            cloud.BackColor = on ? secondary : blue;
            automatic.ForeColor = on ? Color.White : ink;
            cloud.ForeColor = on ? ink : Color.White;
            clear.Enabled = auto>0 && !store.Unavailable;
            relocate.Enabled = !store.Busy && !store.Unavailable;
            summary.Text = store.Unavailable ? store.Status :
                store.Busy ? "Перенос будет доступен после синхронизации папок." :
                "Переносятся только закреплённые папки и автокеш. Очередь отправки останется на системном диске.";
        }

        private async void Run(Action operation)
        {
            if (working) return;
            working=true;
            timer.Stop();
            relocate.Enabled=automatic.Enabled=cloud.Enabled=clear.Enabled=saver.Enabled=false;
            summary.Text="Сохраняем изменения…";
            try { await Task.Run(operation); }
            catch (Exception ex) {
                if (!IsDisposed) MessageBox.Show(this,ex.Message,"Кеш на диске",MessageBoxButtons.OK,MessageBoxIcon.Warning);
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
                Description="Выберите папку на локальном диске NTFS для кеша Space.",
                RootFolder=Environment.SpecialFolder.MyComputer, ShowNewFolderButton=true
            })
            {
                if (picker.ShowDialog(this)!=DialogResult.OK) return;
                string path=picker.SelectedPath;
                if (path.StartsWith(drive,StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this,"Выберите локальный диск вне Space.","Кеш на диске");
                    return;
                }
                if (!Confirm("Перенести копии в «"+path+"»?",
                    "Space создаст отдельный каталог. После успешного копирования прежний кеш будет очищен.")) return;
                var clock=Stopwatch.StartNew();
                IProgress<string> progress=new Progress<string>(text => {
                    if (!IsDisposed && working) summary.Text=text;
                });
                Run(() => store.MoveCache(path,delegate(long done,long total) {
                    if (clock.ElapsedMilliseconds < 240) return;
                    clock.Restart();
                    progress.Report("Переносим кеш  ·  "+Bytes(done)+" из "+Bytes(total));
                }));
            }
        }
    }
}
