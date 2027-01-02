// Settings, history and automatic backups. Installed copies keep them in AppData, portable ones next to the app.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace StickTwin
{
    [DataContract] public class HistoryItem { [DataMember] public DateTime When; [DataMember] public string What, Detail; [DataMember] public bool Ok; }

    [DataContract]
    public class AutoBackup
    {
        [DataMember] public string Key, Name, Folder; [DataMember] public int Keep = 3; [DataMember] public bool Changes; [DataMember] public DateTime Last;
        [DataMember] public List<string> Files = new List<string>();     // only files made by this rule are ever cleaned up
    }

    /// <summary>A folder whose new videos, photos, music and PDFs are made smaller by themselves.</summary>
    [DataContract]
    public class Watch { [DataMember] public string Folder, Out; [DataMember] public bool On, H265, Gpu; [DataMember] public int Quality = 1, Height; [DataMember] public List<string> Done = new List<string>(); }

    [DataContract]
    public class Settings
    {
        [DataMember] public bool? Dark; [DataMember] public bool Quiet; [DataMember] public bool ToldTray; [DataMember] public bool NoLog; [DataMember] public bool Ai; [DataMember] public string AiServer; [DataMember] public bool? Stix; [DataMember] public bool StixSpeaks, StixWindows; [DataMember] public string FindIn; [DataMember] public Watch Watch; internal bool LookOnly; public string Home { get { return Path.GetDirectoryName(file); } }
        [DataMember] public List<HistoryItem> History = new List<HistoryItem>();
        [DataMember] public List<AutoBackup> Auto = new List<AutoBackup>();
        string file;

        public static Settings Load(string exe)
        {
            string f = Install.IsInstalled(exe) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StickTwin", "settings.json")
                                                : Path.Combine(Path.GetDirectoryName(exe), "StickTwin-settings.json");
            return LoadFile(f);
        }
        public static Settings LoadFile(string f)
        {
            Settings s = null;
            try { using (var r = File.OpenRead(f)) s = (Settings)new DataContractJsonSerializer(typeof(Settings)).ReadObject(r); } catch (Exception) { }
            s = s ?? new Settings(); s.file = f;
            s.History = (s.History ?? new List<HistoryItem>()).Where(h => h != null).ToList();
            s.Auto = (s.Auto ?? new List<AutoBackup>()).Where(a => a != null && a.Key != null && a.Folder != null).ToList();
            foreach (var a in s.Auto) { a.Files = a.Files ?? new List<string>(); a.Keep = Math.Max(1, a.Keep); }
            if (s.Watch != null) { s.Watch.Done = s.Watch.Done ?? new List<string>(); if (s.Watch.Folder == null) s.Watch = null; }
            return s;
        }
        public void Save()
        {
            if (LookOnly) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)); string t = file + ".tmp";
                using (var w = File.Create(t)) new DataContractJsonSerializer(typeof(Settings)).WriteObject(w, this);
                if (File.Exists(file)) File.Delete(file); File.Move(t, file);
            }
            catch (Exception e) { Log.Error("Settings couldn't be saved", e); }       // a read-only stick shouldn't stop the app from working
        }
        public void Note(string what, string detail, bool ok)
        {
            History.Insert(0, new HistoryItem { When = DateTime.Now, What = what, Detail = detail, Ok = ok });
            if (History.Count > 200) History.RemoveRange(200, History.Count - 200);
            Save();
        }
        public bool IsDark
        {
            get
            {
                if (Dark.HasValue) return Dark.Value;
                try { return (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) as int?) == 0; } catch (Exception) { return false; }
            }
        }
    }

    public static class AutoRules
    {
        public static string NewFile(AutoBackup a, DateTime now)
        {
            var bad = Path.GetInvalidFileNameChars();
            string n = new string(a.Name.Where(c => !bad.Contains(c)).ToArray()).Trim(), p; int k = 1;
            do p = Path.Combine(a.Folder, (n == "" ? "USB" : n) + " " + now.ToString("yyyy-MM-dd HH.mm") + (k++ > 1 ? " (" + (k - 1) + ")" : "") + (a.Changes ? Sets.Ext : ".img.gz")); while (File.Exists(p));
            return p;
        }
        /// <summary>Plugging it in backs it up. At start-up, a stick that was simply left in is only done again after 12 hours.</summary>
        public static bool Due(AutoBackup a, bool startUp, DateTime now) { return now - a.Last > (startUp ? TimeSpan.FromHours(12) : TimeSpan.FromMinutes(2)) || a.Last > now; }
        public static void Finished(AutoBackup a, string file, DateTime now)
        {
            a.Last = now; a.Files.Add(file);
            while (a.Files.Count > a.Keep) { try { File.Delete(a.Files[0]); } catch (Exception) { } a.Files.RemoveAt(0); }
            if (a.Changes) try { Sets.Prune(a.Folder); } catch (Exception e) { Log.Error("Old backup pieces couldn't be cleared out", e); }
        }
    }

    /// <summary>Starts the installed app with Windows. It needs administrator rights, so it has to be a scheduled task.</summary>
    public static class Startup
    {
        const string Name = "StickTwin background";
        static int Tool(string args)
        {
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
            { var o = p.StandardOutput.ReadToEndAsync(); var x = p.StandardError.ReadToEndAsync(); p.WaitForExit(); Log.Info("schtasks " + args.Split(' ')[0] + " -> code " + p.ExitCode + (p.ExitCode == 0 ? "" : "\n" + Log.Cut(o.Result + x.Result, 800))); return p.ExitCode; }
        }
        /// <summary>Only for copies in Program Files: anywhere else, other programs could swap the app and gain those rights.</summary>
        public static bool Allowed(string exe)
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return pf != "" && Install.IsInstalled(exe) && Path.GetFullPath(exe).StartsWith(pf + "\\", StringComparison.OrdinalIgnoreCase);
        }
        public static bool IsOn { get { try { return Tool("/query /tn \"" + Name + "\"") == 0; } catch (Exception) { return false; } } }
        public static bool Set(string exe, bool on)
        {
            if (!on) return Tool("/delete /f /tn \"" + Name + "\"") == 0;
            string user = SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name), f = Path.Combine(Path.GetDirectoryName(exe), "startup.xml");
            File.WriteAllText(f, "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user +
                "</UserId></LogonTrigger></Triggers><Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
                "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>" +
                "<Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape("\"" + exe + "\"") + "</Command><Arguments>--tray</Arguments></Exec></Actions></Task>", Encoding.Unicode);
            try { return Tool("/create /f /tn \"" + Name + "\" /xml \"" + f + "\"") == 0; } finally { File.Delete(f); }
        }
    }
}
