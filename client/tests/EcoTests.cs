using System;
using System.IO;

namespace SpaceDrive
{
    internal static class EcoTests
    {
        static void Check(bool ok)
        {
            if (!ok) throw new Exception("Invalid Eco transition");
        }

        static void Main(string[] args)
        {
            int start = int.MaxValue - 30000;
            var eco = new EcoMode(args[0], start);
            int attempts = 0;
            Func<bool> release = () => ++attempts > 1;
            Check(eco.Enabled && !eco.Sleeping);
            Check(!eco.TrySleep(unchecked(start + 59999), release) && attempts == 0);
            Check(!eco.TrySleep(unchecked(start + 60000), release) && attempts == 1);
            Check(eco.TrySleep(unchecked(start + 61200), release));
            Check(eco.Sleeping && !eco.TrySleep(0, release) && attempts == 2);
            Check(eco.Wake(1000) && !eco.Sleeping);
            Check(!eco.Wake(3000) && !eco.TrySleep(62000, release));
            Check(eco.SetEnabled(false) && !eco.TrySleep(64000, release));
            var restarted = new EcoMode(args[0], 0);
            Check(!restarted.Enabled && restarted.SetEnabled(true));
            Check(new EcoMode(args[0], 0).Enabled);
            var missing = new EcoMode(Path.Combine(args[0], "missing"), 0);
            Check(!missing.SetEnabled(false) && missing.Enabled);
            Console.WriteLine("OK Eco idle, busy retry, wake, timer wrap, persistence and failed save");
        }
    }
}
