using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class TransferSettings : Surface
    {
        private readonly ComboBox up, down, cache;
        private readonly ComboBox timedUp,timedDown;
        private readonly CheckBox enabled;
        private readonly Clock start,end;
        private readonly Label summary;
        private readonly int[] uploads = TransferLimits.Rates;
        private readonly int[] downloads = TransferLimits.Rates.Where(v => v == 0 || v >= 1024).ToArray();
        private readonly int[] sizes = TransferLimits.Sizes;

        private static string Rate(int kib)
        {
            if (kib == 0) return Lang.T("Без ограничения", "Unlimited");
            return kib < 1024 ? kib + Lang.T(" КиБ/с", " KiB/s") : (kib / 1024) + Lang.T(" МиБ/с", " MiB/s");
        }

        private ComboBox Choice(string title, int y, int[] choices, int current, Func<int,string> format)
        {
            LabelAt(title, 26, y, 184, 28, 10, true);
            var box = new SpaceChoice {
                DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = title,
                Bounds = new Rectangle(216, y, 204, 30), Font = Type(10)
            };
            foreach (int value in choices) box.Items.Add(format(value));
            box.SelectedIndex = Array.IndexOf(choices, current);
            Controls.Add(box);
            return box;
        }

        sealed class Clock : Panel {
            readonly SpaceChoice hours,minutes;
            internal int Minute { get { return hours.SelectedIndex*60+minutes.SelectedIndex; } }
            internal bool Editable { set { hours.Enabled=minutes.Enabled=value; } }
            internal Clock(string name,int x,int value){
                AccessibleName=name;
                Bounds=new Rectangle(x,432,138,30);
                hours=Part(name+Lang.T(", часы",", hours"),0,24,value/60);
                minutes=Part(name+Lang.T(", минуты",", minutes"),75,60,value%60);
                Controls.Add(new Label{Bounds=new Rectangle(63,0,12,26),Text=":",TextAlign=ContentAlignment.MiddleCenter});
            }
            SpaceChoice Part(string name,int x,int count,int selected){
                var part=new SpaceChoice{Bounds=new Rectangle(x,0,63,28),AccessibleName=name};
                for(int n=0;n<count;n++)part.Items.Add(n.ToString("00"));
                part.SelectedIndex=selected;
                Controls.Add(part);
                return part;
            }
        }
        private void Toggle(){
            start.Editable=end.Editable=timedUp.Enabled=timedDown.Enabled=enabled.Checked;
        }
        internal TransferSettings() : base(657)
        {
            Text = Lang.T("Скорость и кеш · Veldisk", "Speed and cache · Veldisk");
            LabelAt(Lang.T("Скорость и кеш", "Speed and cache"), 25, 106, 395, 36, 16, true);
            LabelAt(Lang.T("Лимиты действуют на этом ПК для всех файлов вместе.", "Limits apply to all files combined on this PC."), 26, 145, 395, 30, 9);
            up = Choice(Lang.T("Отправка", "Upload"), 188, uploads, TransferLimits.NormalUpload, Rate);
            down = Choice(Lang.T("Скачивание", "Download"), 231, downloads, TransferLimits.NormalDownload, Rate);
            summary = LabelAt("", 26, 267, 395, 44, 9);
            up.SelectedIndexChanged += Summarize;
            down.SelectedIndexChanged += Summarize;
            Summarize(null, EventArgs.Empty);
            cache = Choice(Lang.T("Кеш чтения в ОЗУ", "RAM read cache"), 313, sizes, TransferLimits.CacheMiB, n => n + Lang.T(" МиБ", " MiB"));
            enabled=new SpaceToggle{Bounds=new Rectangle(27,359,397,28),Text=Lang.T("Другие лимиты по расписанию", "Schedule different limits"),Checked=TransferLimits.StartMinute>=0};
            Controls.Add(enabled);
            LabelAt(Lang.T("Местное время ПК, ежедневно. Можно через полночь.", "Local time, daily. Can span midnight."),26,388,396,28,9);
            LabelAt(Lang.T("Период", "Period"),26,432,90,28,10,true);
            bool on=TransferLimits.StartMinute>=0;
            start=new Clock(Lang.T("Начало", "Start"),120,on?TransferLimits.StartMinute:540);
            LabelAt("–",259,432,21,26).TextAlign=ContentAlignment.MiddleCenter;
            end=new Clock(Lang.T("Конец", "End"),282,on?TransferLimits.FinishMinute:1080);
            Controls.Add(start);Controls.Add(end);
            timedUp=Choice(Lang.T("Отправка", "Upload"),475,uploads,on?TransferLimits.ScheduledUpload:1024,Rate);
            timedDown=Choice(Lang.T("Скачивание", "Download"),518,downloads,on?TransferLimits.ScheduledDownload:4096,Rate);
            enabled.CheckedChanged+=delegate{Toggle();};Toggle();
            var reset = Btn(Lang.T("По умолчанию", "Defaults"), 26, 584, 191);
            reset.Click += delegate {
                up.SelectedIndex = down.SelectedIndex = 0;
                cache.SelectedIndex = Array.IndexOf(sizes, 2);
                enabled.Checked=false;
            };
            var save = Btn(Lang.T("Применить", "Apply"), 228, 584, 193, true);
            AcceptButton = save;
            save.Click += delegate {
                try {
                    if(enabled.Checked&&start.Minute==end.Minute){
                        MessageBox.Show(this,Lang.T("Выберите разное время начала и конца.", "Choose different start and end times."),"Veldisk");return;
                    }
                    TransferLimits.Save(Program.Root, uploads[up.SelectedIndex], downloads[down.SelectedIndex], sizes[cache.SelectedIndex],
                        enabled.Checked?start.Minute:-1,end.Minute,uploads[timedUp.SelectedIndex],downloads[timedDown.SelectedIndex]);
                    DialogResult = DialogResult.OK;
                    Close();
                } catch (Exception e) {
                    MessageBox.Show(this, Lang.T("Не удалось сохранить настройки. ", "Could not save settings. ") + e.Message, "Veldisk");
                }
            };
        }

        private void Summarize(object sender, EventArgs args)
        {
            int send = uploads[up.SelectedIndex], receive = downloads[down.SelectedIndex];
            summary.Text = send == 0 && receive == 0
                ? Lang.T("Veldisk использует всю доступную скорость соединения.", "Veldisk will use all available bandwidth.")
                : Lang.T("Время передачи 1 ГиБ при выбранном лимите\r\n", "Time to transfer 1 GiB at these limits\r\n") +
                    Lang.T("Отправка ", "Upload ") + Estimate(send) + Lang.T("     ·     Скачивание ", "     ·     Download ") + Estimate(receive);
        }

        private static string Estimate(int kib)
        {
            if (kib == 0) return Lang.T("без лимита", "unlimited");
            int seconds = (1 << 20) / kib;
            return seconds < 60 ? "≈ " + seconds + Lang.T(" с", " s") : "≈ " + (seconds / 60.0).ToString("0.#") + Lang.T(" мин", " min");
        }
    }
}
