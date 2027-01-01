using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class GuestSession : Surface
    {
        internal static string Caption { get { return Lang.T("Только на этот сеанс", "Just this session"); } }

        internal GuestSession(string address, Func<string, bool> open) : base(434)
        {
            LabelAt(Caption, 24, 105, 400, 38, 18, true);
            LabelAt(Lang.T("Откройте веб-диск без установки Veldisk и драйвера. Veldisk не сохранит профиль на этом ПК.",
                "Open the web drive without installing Veldisk or its driver. Veldisk won’t save a profile on this PC."),
                25, 148, 398, 50);
            string caption = Lang.T("Адрес сервера", "Server address");
            LabelAt(caption, 26, 206, 396, 24, 10, true);
            var server = new TextBox { Bounds = new Rectangle(26, 237, 396, 31), MaxLength = 4096,
                AccessibleName = caption, Font = Type(11) };
            Controls.Add(server);
            string hint = Lang.T("Для входа по приглашению откройте ссылку прямо в браузере.",
                "To accept an invitation, open its link directly in the browser.");
            var message = LabelAt(hint, 25, 275, 398, 48, 9.5f);
            LabelAt(Lang.T("Браузер может сохранить сеанс в файлах cookie. Перед уходом выйдите из аккаунта Veldisk на сайте.",
                "Your browser may keep you signed in using cookies. Sign out of Veldisk on the website before you leave."),
                25, 320, 398, 49, 9.5f);
            var cancel = Btn(Lang.T("Отмена", "Cancel"), 26, 377, 119);
            var launch = Btn(Lang.T("Открыть в браузере", "Open in browser"), 154, 377, 268, true);
            ((ActionButton)launch).Glyph = "browser";
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            AcceptButton = launch;
            server.TextChanged += delegate { message.ForeColor = muted; message.Text = hint; };
            if (!String.IsNullOrWhiteSpace(address))
            {
                try { server.Text = AccountApi.Address(address); }
                catch (InvalidDataException e) { message.ForeColor = error; message.Text = e.Message; }
            }
            Shown += delegate { if (server.TextLength == 0) server.Focus(); else launch.Focus(); };
            launch.Click += delegate {
                try { server.Text = AccountApi.Address(server.Text); }
                catch (InvalidDataException e)
                {
                    message.ForeColor = error;
                    message.Text = e.Message;
                    server.Focus();
                    return;
                }
                if (!open("https://" + server.Text + "/space/" + Lang.WebQuery)) return;
                DialogResult = DialogResult.OK;
                Close();
            };
        }
    }
}
