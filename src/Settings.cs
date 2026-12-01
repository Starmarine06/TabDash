using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Dict = System.Collections.Generic.Dictionary<string, object>;

namespace TabDash
{
    class Button
    {
        public string label, icon, run, args, keys, text;
    }

    class Preferences
    {
        public bool claude = false;   // reads the local Claude Code sign-in, so it is opt-in
        public bool github = true;
        public bool notifications = false; // private text on the tablet, so it is opt-in
        public bool animate = true;
        public bool network = true;   // show the Wi-Fi name and local IP
        public bool autoClose = true; // close when the tab disconnects
        public string oxide = "notify"; // on screens off: notify, close or off
        public bool updates = true;  // look for a newer release at startup
        public bool full = true;
        public string screen = "auto";
        public string accent = "ff5a36";
        public string tab = "MEDIA";
        public int focus = 25;
        public string pinHash, pinSalt; // screens-off PIN, never stored as typed
        public int brightness = -1;     // level to put back after screens off
        public List<string> calendars = new List<string>(); // iCal links, encrypted for this Windows user
        public int layout = 0;          // which default skin changes have been applied
    }

    // Runs "TabDash.exe --watch" at sign-in through the current user's Run key.
    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool Enabled
        {
            get
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                    return key != null && key.GetValue("TabDash") != null;
            }
            set
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (value) key.SetValue("TabDash", "\"" + Application.ExecutablePath + "\" --watch");
                    else key.DeleteValue("TabDash", false);
            }
        }
    }

    static class Settings
    {
        public static Preferences Prefs = new Preferences();
        static DateTime loadedStamp;
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TabDash");
        public static readonly string Buttons = Path.Combine(Folder, "buttons.json");
        public static readonly string Deadlines = Path.Combine(Folder, "deadlines.txt");
        public static readonly string State = Path.Combine(Folder, "state.json");
        public static readonly string PrefsFile = Path.Combine(Folder, "settings.json");

        const string Defaults = @"{
  ""apps"": [
    {""label"": ""Browser"", ""icon"": ""E774"", ""run"": ""https://www.google.com""},
    {""label"": ""Claude Code"", ""icon"": ""E756"", ""run"": ""wt.exe"", ""args"": ""-d \""%USERPROFILE%\"" cmd /k claude""},
    {""label"": ""VS Code"", ""icon"": ""E943"", ""run"": ""code""},
    {""label"": ""Home folder"", ""icon"": ""E8B7"", ""run"": ""%USERPROFILE%""},
    {""label"": ""Terminal"", ""icon"": ""E756"", ""run"": ""wt.exe""},
    {""label"": ""GitHub"", ""icon"": ""E774"", ""run"": ""https://github.com/notifications""},
    {""label"": ""Claude usage"", ""icon"": ""E9D9"", ""run"": ""https://claude.ai/settings/usage""},
    {""label"": ""Wi-Fi login"", ""icon"": ""E701"", ""run"": ""http://neverssl.com""}
  ],
  ""macros"": [
    {""label"": ""Copy"", ""icon"": ""E8C8"", ""keys"": ""ctrl+c""},
    {""label"": ""Paste"", ""icon"": ""E77F"", ""keys"": ""ctrl+v""},
    {""label"": ""Undo"", ""icon"": ""E7A7"", ""keys"": ""ctrl+z""},
    {""label"": ""Save"", ""icon"": ""E74E"", ""keys"": ""ctrl+s""},
    {""label"": ""Reopen tab"", ""icon"": ""E72C"", ""keys"": ""ctrl+shift+t""},
    {""label"": ""Switch app"", ""icon"": ""E8AB"", ""keys"": ""alt+tab""},
    {""label"": ""Clip history"", ""icon"": ""E81C"", ""keys"": ""win+v""},
    {""label"": ""Emoji"", ""icon"": ""E76E"", ""keys"": ""win+.""},
    {""label"": ""Save clip"", ""icon"": ""E7C8"", ""keys"": ""win+alt+g""},
    {""label"": ""Record"", ""icon"": ""E714"", ""keys"": ""win+alt+r""}
  ]
}";

        // Reads settings.json when it has changed. A damaged file keeps the current values.
        public static void LoadPrefs()
        {
            try
            {
                if (!File.Exists(PrefsFile) || File.GetLastWriteTimeUtc(PrefsFile) == loadedStamp) return;
                loadedStamp = File.GetLastWriteTimeUtc(PrefsFile);
                Prefs = new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(PrefsFile)) ?? Prefs;
            }
            catch (Exception) { }
        }

        // Written to a temporary file first, so a crash cannot leave half a file.
        public static void SavePrefs()
        {
            Directory.CreateDirectory(Folder);
            var temp = PrefsFile + ".tmp";
            File.WriteAllText(temp, new JavaScriptSerializer().Serialize(Prefs));
            if (File.Exists(PrefsFile)) File.Replace(temp, PrefsFile, null);
            else File.Move(temp, PrefsFile);
        }

        public static void Create()
        {
            Directory.CreateDirectory(Folder);
            if (!File.Exists(Buttons)) File.WriteAllText(Buttons, Defaults);
            if (!File.Exists(Deadlines))
                File.WriteAllText(Deadlines, "# One per line: YYYY-MM-DD | what\r\n# 2026-12-15 | Example exam\r\n");
        }

        public static Dictionary<string, List<Button>> Load(out string error)
        {
            error = null;
            try { return Parse(File.ReadAllText(Buttons)); }
            catch (Exception)
            {
                error = "buttons.json has a mistake, using defaults";
                return Parse(Defaults);
            }
        }

        static Dictionary<string, List<Button>> Parse(string json)
        {
            var all = new JavaScriptSerializer().Deserialize<Dictionary<string, List<Button>>>(json);
            var result = new Dictionary<string, List<Button>>();
            foreach (var group in new[] { "apps", "macros" })
                result[group] = all.ContainsKey(group)
                    ? all[group].Where(b => b != null && b.label != null).Take(12).ToList()
                    : new List<Button>();
            return result;
        }
    }
}
