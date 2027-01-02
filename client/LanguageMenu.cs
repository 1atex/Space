using System;
using System.IO;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed partial class Dashboard
    {
        private void AddLanguageOption(TrayEntry settings)
        {
            var language = settings.Add("Language / Язык", "browser");
            language.Enabled = !editing && !starting;
            language.Add("English", "browser", delegate { SetLanguage(true); }).Mark = Lang.English;
            language.Add("Русский", "browser", delegate { SetLanguage(false); }).Mark = !Lang.English;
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
