// Standalone updater fixture. No Windows UI, profile, real installation or network.
using System;
using System.IO;
using System.Reflection;
using System.Threading;
#if NEXT
[assembly: AssemblyVersion("0.5.1.0")]
#else
[assembly: AssemblyVersion("0.5.0.0")]
#endif
namespace SpaceDrive
{
    internal static class AccountApi
    {
        internal static void Validate(string server, string username)
        {
            throw new InvalidOperationException("Network access is disabled in this fixture.");
        }
    }

    internal static partial class Updater
    {
        static Updater() { HealthTimeout = TimeSpan.FromSeconds(2); }
        internal static void TestStage(string dir, bool interrupted)
        {
            var offer = VerifyOffer(File.ReadAllText(Path.Combine(dir, "offer.json")));
            SaveCandidate(offer, File.ReadAllBytes(Path.Combine(dir, "payload.bin")));
            if (!interrupted) return;
            var old = File.ReadAllBytes(Program.Exe);
            Atomic(Backup, old);
            WriteJournal(new Transaction {
                Id = Guid.NewGuid().ToString("N"), Offer = offer.Text, OldHash = Hash(old),
                OldVersion = Own.GetName().Version.ToString(3)
            });
            Atomic(Program.Exe, Read(Candidate, ImageLimit));
        }

        internal static bool TestBlocked(string dir)
        {
            try { Eligible(VerifyOffer(File.ReadAllText(Path.Combine(dir, "offer.json")))); }
            catch (InvalidOperationException) { return true; }
            return false;
        }
    }

    internal static class Program
    {
        private static string DirectoryOfTest()
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            if (dir.Name == "updates") dir = dir.Parent;
            if (dir.Parent == null || !dir.Parent.Name.StartsWith("UpdateTest-", StringComparison.Ordinal)
                || !File.Exists(Path.Combine(dir.FullName, "fixture.marker")))
                throw new InvalidOperationException("Run UpdateTests.ps1 from an isolated test directory.");
            return dir.FullName;
        }

        public static readonly string Root = DirectoryOfTest();
        public static readonly string Exe = Path.Combine(Root, "Space.exe");

        static int Main(string[] args)
        {
            try
            {
                if (Updater.HandleArgs(args) || Updater.Recover()) return 0;
                string scenario = new DirectoryInfo(Root).Name;
                if (args[0] == "--seed")
                {
                    bool interrupt = scenario == "interrupted";
                    Updater.TestStage(Root, interrupt);
                    if (interrupt) return 0;
                    Updater.Apply();
                    if (scenario == "tampered-stage")
                        File.WriteAllText(Path.Combine(Root, "updates", "candidate.exe"), "invalid");
                    return 0;
                }
                if (args[0] == "--negative")
                {
                    try { Updater.TestStage(Root, false); }
                    catch (InvalidDataException) { return 0; }
                    throw new Exception("Invalid release accepted.");
                }
                if (args[0] == "--disabled") return Updater.Enabled ? 1 : 0;
                if (args[0] == "--tray")
                {
#if NEXT
                    if (!Updater.Trial) throw new Exception("Expected trial.");
                    if (scenario == "crash") return 17;
                    if (scenario == "timeout")
                    {
                        for (int i = 0; i < 200 && !Updater.RollbackRequested; ++i) Thread.Sleep(50);
                        if (!Updater.RollbackRequested) throw new Exception("No graceful shutdown request.");
                        return 18;
                    }
                    Updater.Healthy();
                    if (Updater.Trial) throw new Exception("Trial was not cleared.");
                    File.WriteAllText(Path.Combine(Root, "outcome.txt"), "healthy");
#else
                    if (!Updater.TestBlocked(Root)) throw new Exception("Failed release offered again.");
                    File.WriteAllText(Path.Combine(Root, "outcome.txt"), "restored");
#endif
                    return 0;
                }
                throw new Exception("Unexpected arguments.");
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(Root, "failed.txt"), ex.ToString());
                return 2;
            }
        }
    }
}
