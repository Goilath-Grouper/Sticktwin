using System;
using System.IO;
using Microsoft.Win32;

namespace StickTwin
{
    /// <summary>Tells an installed copy (made by the setup wizard) from a portable one, which leaves nothing in Windows.</summary>
    public static class Install
    {
        public const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\StickTwin";

        static string Folder(string p) { return Path.GetFullPath(p).TrimEnd(new[] { '\\' }); }

        public static bool IsInstalled(string exe)
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(Key))
                {
                    var at = k == null ? null : k.GetValue("InstallLocation") as string;
                    return !string.IsNullOrEmpty(at) && string.Equals(Folder(at), Folder(Path.GetDirectoryName(exe)), StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>Whether Stix was ticked in the setup wizard.</summary>
        public static bool WantsStix(string exe) { if (!IsInstalled(exe)) return false; try { using (var k = Registry.LocalMachine.OpenSubKey(Key)) return (k.GetValue("Stix") as int?) == 1; } catch (Exception) { return false; } }

        /// <summary>After an update from inside the app, keeps the version shown in Windows' app list right.</summary>
        public static void SyncVersion(string exe)
        {
            if (!IsInstalled(exe)) return;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(Key, true))
                    if (k.GetValue("DisplayVersion") as string != Updater.Current) k.SetValue("DisplayVersion", Updater.Current);
            }
            catch (Exception) { }   // only cosmetic
        }
    }
}
