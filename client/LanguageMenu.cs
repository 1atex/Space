using System;
using System.IO;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed partial class Dashboard
    {
        private void AddLanguageOption()
        {
            var language = new ToolStripMenuItem("Language / Язык") { Enabled = !editing && !starting };
            var en = new ToolStripMenuItem("English") { Checked = Lang.English };
            var ru = new ToolStripMenuItem("Русский") { Checked = !Lang.English };
            en.Click += delegate { SetLanguage(true); };
            ru.Click += delegate { SetLanguage(false); };
            language.DropDownItems.Add(en);
            language.DropDownItems.Add(ru);
            menu.Items.Add(language);
        }

        private void ExplorerLanguagePending()
        {
            Note("Veldisk", Lang.T("Перезапустите Veldisk для обновления меню Проводника.", "Restart Veldisk to update the Explorer menu."));
        }

        private void SetLanguage(bool english)
        {
            if (Lang.English == english || editing || starting || exiting) return;
            if (!Lang.Save(Program.Root, english))
            {
                Note("Veldisk", Lang.T("Не удалось сохранить язык.", "Could not save your language."));
                return;
            }

            try
            {
                if (bridge != null) bridge.RefreshLanguage();
            }
            catch (IOException) { ExplorerLanguagePending(); }
            catch (UnauthorizedAccessException) { ExplorerLanguagePending(); }
            catch (System.Security.SecurityException) { ExplorerLanguagePending(); }
            if (panel != null && !panel.IsDisposed) panel.Close();
            if (checking == null && readyVersion == null && Installation.UpdateState == "idle")
                updateStatus = updates.IdleLabel();
            Note("Veldisk", Lang.T("Откройте окна заново. Имена разделов сменятся при следующем подключении.",
                "Reopen windows to see changes. Workspace paths change on the next connection."));
        }
    }
}
