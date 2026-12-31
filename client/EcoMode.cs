using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class EcoMode
    {
        private readonly string disabledFlag;
        private int lastUse;
        internal bool Enabled { get; private set; }
        internal bool Sleeping { get; private set; }

        internal EcoMode(string root, int now)
        {
            disabledFlag = Path.Combine(root, "eco.disabled");
            Enabled = !File.Exists(disabledFlag);
            lastUse = now;
        }

        internal bool SetEnabled(bool enabled)
        {
            try
            {
                if (enabled) File.Delete(disabledFlag);
                else File.WriteAllBytes(disabledFlag, new byte[0]);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            Enabled = enabled;
            return true;
        }

        internal bool Wake(int now)
        {
            lastUse = now;
            bool changed = Sleeping;
            Sleeping = false;
            return changed;
        }

        internal bool TrySleep(int now, Func<bool> release)
        {
            if (!Enabled || Sleeping || unchecked((uint)(now - lastUse)) < 60000) return false;
            Sleeping = release();
            return Sleeping;
        }
    }

    internal sealed partial class Dashboard
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr process);

        private readonly EcoMode eco = new EcoMode(Program.Root, Environment.TickCount);

        private void WakeEco()
        {
            if (!eco.Wake(Environment.TickCount)) return;
            if (storage != null) storage.LeaveEco();
            SetFeedEco(false);
        }

        private void AddEcoOption()
        {
            var option = new ToolStripMenuItem(Lang.T("Экономичный режим", "Eco mode")) {
                Checked = eco.Enabled,
                ToolTipText = Lang.T("Через минуту простоя Space освобождает память. Диск остаётся подключённым.", "Space releases memory after a minute of inactivity. The drive stays connected.")
            };
            option.Click += delegate {
                WakeEco();
                if (eco.SetEnabled(!eco.Enabled)) option.Checked = eco.Enabled;
                else Note("Space", Lang.T("Не удалось сохранить настройку экономичного режима.", "Could not save your Eco mode setting."));
            };
            menu.Items.Add(option);
        }

        private bool ReleaseIdleCaches()
        {
            if (!storage.EnterEco()) return false;
            fs.Buffers.Trim();
            Dav.TrimCopyBuffer();
            if (!fs.RecentAccess) return true;
            storage.LeaveEco();
            return false;
        }

        private void PollEco(bool visible)
        {
            if (!eco.Enabled) return;
            if (visible || editing || sendingReady || (menu != null && menu.Visible) ||
                (transfers != null && !transfers.IsDisposed && transfers.Visible) ||
                readyVersion != null || SwitchBusy())
            {
                WakeEco();
                return;
            }
            if (fs.RecentAccess)
            {
                if (eco.Sleeping) WakeEco();
                return;
            }
            if (eco.Sleeping || !eco.TrySleep(Environment.TickCount, ReleaseIdleCaches)) return;
            SetFeedEco(true);
            // Once per idle transition. Windows can immediately page the client back in.
            if (!fs.RecentAccess) EmptyWorkingSet(GetCurrentProcess());
        }
    }
}
