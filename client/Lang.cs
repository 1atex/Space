using System;
using System.Globalization;
using System.IO;

namespace SpaceDrive
{
    internal static class Lang
    {
        private static volatile bool english;
        internal static bool English { get { return english; } }
        internal static void SwitchForSession() { english = !english; }
        internal static string WebQuery { get { return english ? "?lang=en" : "?lang=ru"; } }
        private static volatile bool driveEnglish;

        // Keep Explorer paths stable until the next mount, including profile refreshes.
        internal static void BeginMount() { driveEnglish = english; }
        internal static string DriveText(string ru, string en) { return driveEnglish ? en : ru; }

        internal static string T(string ru, string en)
        {
            return english ? en : ru;
        }

        internal static bool UseEnglish(string preference, CultureInfo system)
        {
            if (preference == "ru") return false;
            if (preference == "en") return true;
            return system.TwoLetterISOLanguageName != "ru";
        }

        internal static void Load(string root)
        {
            string preference = null;
            try
            {
                string path = Path.Combine(root, "language.txt");
                if (File.Exists(path) && new FileInfo(path).Length <= 16)
                    preference = File.ReadAllText(path).Trim();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            english = UseEnglish(preference, CultureInfo.CurrentUICulture);
        }

        internal static bool Save(string root, bool useEnglish)
        {
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(Path.Combine(root, "language.txt"), useEnglish ? "en" : "ru");
                english = useEnglish;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
