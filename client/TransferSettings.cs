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
        private readonly DateTimePicker start,end;
        private readonly Label summary;
        private readonly int[] uploads = TransferLimits.Rates;
        private readonly int[] downloads = TransferLimits.Rates.Where(v => v == 0 || v >= 1024).ToArray();
        private readonly int[] sizes = TransferLimits.Sizes;

        private static string Rate(int kib)
        {
            if (kib == 0) return "Без ограничения";
            return kib < 1024 ? kib + " КиБ/с" : (kib / 1024) + " МиБ/с";
        }

        private ComboBox Choice(string title, int y, int[] choices, int current, Func<int,string> format)
        {
            LabelAt(title, 26, y, 184, 28, 10, true);
            var box = new ComboBox {
                DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = title,
                Bounds = new Rectangle(216, y, 204, 30), Font = Type(10)
            };
            foreach (int value in choices) box.Items.Add(format(value));
            box.SelectedIndex = Array.IndexOf(choices, current);
            Controls.Add(box);
            return box;
        }

        private DateTimePicker TimeBox(string name,int x,int minutes){
            var field=new DateTimePicker{Bounds=new Rectangle(x,434,95,28),Format=DateTimePickerFormat.Custom,
                CustomFormat="HH:mm",ShowUpDown=true,AccessibleName=name,Value=DateTime.Today.AddMinutes(minutes)};
            Controls.Add(field);return field;
        }
        private void Toggle(){
            start.Enabled=end.Enabled=timedUp.Enabled=timedDown.Enabled=enabled.Checked;
        }
        private static int Minute(DateTimePicker time){return time.Value.Hour*60+time.Value.Minute;}
        internal TransferSettings() : base(657)
        {
            Text = "Скорость и кеш · Space";
            LabelAt("Скорость и кеш", 25, 106, 395, 36, 16, true);
            LabelAt("Лимиты действуют на этом ПК для всех файлов вместе.", 26, 145, 395, 30, 9);
            up = Choice("Отправка", 188, uploads, TransferLimits.NormalUpload, Rate);
            down = Choice("Скачивание", 231, downloads, TransferLimits.NormalDownload, Rate);
            summary = LabelAt("", 26, 267, 395, 44, 9);
            up.SelectedIndexChanged += Summarize;
            down.SelectedIndexChanged += Summarize;
            Summarize(null, EventArgs.Empty);
            cache = Choice("Кеш чтения в ОЗУ", 313, sizes, TransferLimits.CacheMiB, n => n + " МиБ");
            enabled=new CheckBox{Bounds=new Rectangle(27,359,397,28),Text="Другие лимиты по расписанию",Checked=TransferLimits.StartMinute>=0};
            Controls.Add(enabled);
            LabelAt("Местное время ПК, ежедневно. Можно через полночь.",26,388,396,28,9);
            LabelAt("Период",26,432,180,28,10,true);
            bool on=TransferLimits.StartMinute>=0;
            start=TimeBox("Начало",216,on?TransferLimits.StartMinute:540);
            LabelAt("–",314,432,12,28);
            end=TimeBox("Конец",326,on?TransferLimits.FinishMinute:1080);
            timedUp=Choice("Отправка",475,uploads,on?TransferLimits.ScheduledUpload:1024,Rate);
            timedDown=Choice("Скачивание",518,downloads,on?TransferLimits.ScheduledDownload:4096,Rate);
            enabled.CheckedChanged+=delegate{Toggle();};Toggle();
            var reset = Btn("По умолчанию", 26, 584, 191);
            reset.Click += delegate {
                up.SelectedIndex = down.SelectedIndex = 0;
                cache.SelectedIndex = Array.IndexOf(sizes, 2);
                enabled.Checked=false;
            };
            var save = Btn("Применить", 228, 584, 193, true);
            AcceptButton = save;
            save.Click += delegate {
                try {
                    if(enabled.Checked&&Minute(start)==Minute(end)){
                        MessageBox.Show(this,"Выберите разное время начала и конца.","Space");return;
                    }
                    TransferLimits.Save(Program.Root, uploads[up.SelectedIndex], downloads[down.SelectedIndex], sizes[cache.SelectedIndex],
                        enabled.Checked?Minute(start):-1,Minute(end),uploads[timedUp.SelectedIndex],downloads[timedDown.SelectedIndex]);
                    DialogResult = DialogResult.OK;
                    Close();
                } catch (Exception e) {
                    MessageBox.Show(this, "Не удалось сохранить настройки. " + e.Message, "Space");
                }
            };
        }

        private void Summarize(object sender, EventArgs args)
        {
            int send = uploads[up.SelectedIndex], receive = downloads[down.SelectedIndex];
            summary.Text = send == 0 && receive == 0
                ? "Space использует всю доступную скорость соединения."
                : "Время передачи 1 ГиБ при выбранном лимите\r\n" +
                    "Отправка " + Estimate(send) + "     ·     Скачивание " + Estimate(receive);
        }

        private static string Estimate(int kib)
        {
            if (kib == 0) return "без лимита";
            int seconds = (1 << 20) / kib;
            return seconds < 60 ? "≈ " + seconds + " с" : "≈ " + (seconds / 60.0).ToString("0.#") + " мин";
        }
    }
}
