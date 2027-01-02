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
        private int lastProbe, lastRelease;
        private bool pressure;
        private bool retried;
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
            if (!Enabled || Sleeping || unchecked((uint)(now - lastUse)) < SpaceFs.IdleDelay) return false;
            Sleeping = release();
            if (Sleeping) {
                lastProbe = lastRelease = now;
                pressure = retried = false;
            }
            return Sleeping;
        }

        // Networking and shell notifications can bring pages back during long idle
        // sessions. Check at most once per minute and never trim on a short spike.
        internal bool Recheck(int now, Func<long> resident)
        {
            if (!Enabled || !Sleeping || unchecked((uint)(now-lastProbe)) < 60000) return false;
            lastProbe = now;
            bool high = resident() > 30000000L;
            bool due = high && pressure && (!retried || unchecked((uint)(now-lastRelease)) >= 600000);
            pressure = high;
            if (due) {
                lastRelease = now;
                pressure = false;
                retried = true;
            }
            return due;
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
                ToolTipText = Lang.T("Через 45 секунд простоя Veldisk освобождает память. Диск остаётся подключённым.", "Veldisk releases memory after 45 seconds of inactivity. The drive stays connected.")
            };
            option.Click += delegate {
                WakeEco();
                if (eco.SetEnabled(!eco.Enabled)) option.Checked = eco.Enabled;
                else Note("Veldisk", Lang.T("Не удалось сохранить настройку экономичного режима.", "Could not save your Eco mode setting."));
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

        static long ResidentBytes() { return Environment.WorkingSet; }
        private static readonly Func<long> resident = ResidentBytes;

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
            if (eco.Sleeping) {
                if (eco.Recheck(Environment.TickCount,resident) && ReleaseIdleCaches() && !fs.RecentAccess)
                    EmptyWorkingSet(GetCurrentProcess());
                return;
            }
            if (!eco.TrySleep(Environment.TickCount, ReleaseIdleCaches)) return;
            SetFeedEco(true);
            // Large transfer pages live on the LOH. Collect once after a burst,
            // outside the storage lock, never on a recurring idle timer.
            if (!fs.RecentAccess && GC.GetTotalMemory(false) > 12L * 1024 * 1024)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true);
            // Once per idle transition. Windows can immediately page the client back in.
            if (!fs.RecentAccess) EmptyWorkingSet(GetCurrentProcess());
        }
    }
}
