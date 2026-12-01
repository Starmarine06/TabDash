// Screens off: black covers over every other screen, input held back, and a PIN to get back.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TabDash
{
    // A black, always-on-top window that never takes focus.
    class Cover : Form
    {
        public Cover(Rectangle area)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            BackColor = Color.Black;
            Bounds = area;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000008 | 0x00000080; // no activate, topmost, no alt-tab entry
                return p;
            }
        }
    }

    // Built-in laptop panels only. Other monitors are simply left black.
    static class Backlight
    {
        public static int Read()
        {
            try
            {
                using (var search = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness"))
                    foreach (ManagementObject o in search.Get())
                        using (o) return Convert.ToInt32(o["CurrentBrightness"]);
            }
            catch (ManagementException) { }
            catch (COMException) { }
            return -1;
        }

        public static void Set(int percent)
        {
            try
            {
                using (var search = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods"))
                    foreach (ManagementObject o in search.Get())
                        using (o) o.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)percent });
            }
            catch (ManagementException) { }
            catch (COMException) { }
        }

        // Also puts the brightness back after a crash or a forced restart.
        public static void Restore()
        {
            if (Settings.Prefs.brightness < 0) return;
            Set(Settings.Prefs.brightness);
            Settings.Prefs.brightness = -1;
            Settings.SavePrefs();
        }
    }

    // Covers plus low-level hooks. Ctrl+Alt+Del is handled by Windows and always works.
    class Blackout : IDisposable
    {
        delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, int thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);

        public readonly Rectangle Home; // the screen that stays on
        readonly List<Cover> covers = new List<Cover>();
        readonly HookProc keyboard, mouse; // held so the garbage collector leaves them alone
        readonly Action<int> typed;
        IntPtr keyboardHook, mouseHook;

        public Blackout(Rectangle home, Action<int> typed)
        {
            Home = home;
            this.typed = typed;
            keyboard = OnKey;
            mouse = OnMouse;
            Settings.Prefs.brightness = Backlight.Read();
            Settings.SavePrefs();
            Cover();
            SetCursorPos(home.X + home.Width / 2, home.Y + home.Height / 2);
            keyboardHook = SetWindowsHookEx(13, keyboard, GetModuleHandle(null), 0);
            mouseHook = SetWindowsHookEx(14, mouse, GetModuleHandle(null), 0);
            if (keyboardHook == IntPtr.Zero || mouseHook == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("Windows refused to hold the keyboard and mouse");
            }
            if (Settings.Prefs.brightness >= 0) Backlight.Set(0);
        }

        // Matches the covers to the screens that exist now and keeps them on top.
        public void Cover()
        {
            var wanted = Screens.Every().Where(r => r != Home).ToList();
            foreach (var cover in covers.Where(c => !wanted.Contains(c.Bounds)).ToList())
            {
                covers.Remove(cover);
                cover.Close();
            }
            foreach (var area in wanted.Where(r => !covers.Any(c => c.Bounds == r)))
            {
                var cover = new Cover(area);
                covers.Add(cover);
                cover.Show();
                cover.Bounds = area;
            }
            foreach (var cover in covers) Native.SetWindowPos(cover.Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
        }

        // Key presses are swallowed; digits are passed on as PIN input. Releases get through so nothing sticks.
        IntPtr OnKey(int code, IntPtr message, IntPtr data)
        {
            int m = (int)message;
            if (code < 0 || (m != 0x100 && m != 0x104)) return CallNextHookEx(IntPtr.Zero, code, message, data);
            int vk = Marshal.ReadInt32(data);
            if (vk >= 0x30 && vk <= 0x39) typed(vk - 0x30);
            else if (vk >= 0x60 && vk <= 0x69) typed(vk - 0x60);
            else if (vk == 0x08) typed(-1);
            else if (vk == 0x0D) typed(-2);
            return (IntPtr)1;
        }

        // The mouse and touch only work on the screen that stays on.
        IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            int m = (int)message;
            bool release = m == 0x202 || m == 0x205 || m == 0x208 || m == 0x20C;
            if (code < 0 || release || Home.Contains(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4)))
                return CallNextHookEx(IntPtr.Zero, code, message, data);
            return (IntPtr)1;
        }

        public void Dispose()
        {
            if (keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(keyboardHook);
            if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
            keyboardHook = mouseHook = IntPtr.Zero;
            foreach (var cover in covers) cover.Close();
            covers.Clear();
            Backlight.Restore();
        }
    }

    // The PIN is kept only as a salted, slow hash.
    static class Pin
    {
        public static bool IsSet { get { return !string.IsNullOrEmpty(Settings.Prefs.pinHash); } }

        static string Hash(string pin, byte[] salt)
        {
            using (var derive = new Rfc2898DeriveBytes(pin, salt, 100000))
                return Convert.ToBase64String(derive.GetBytes(20));
        }

        public static void Save(string pin)
        {
            var salt = new byte[16];
            using (var random = new RNGCryptoServiceProvider()) random.GetBytes(salt);
            Settings.Prefs.pinSalt = Convert.ToBase64String(salt);
            Settings.Prefs.pinHash = Hash(pin, salt);
            Settings.SavePrefs();
        }

        public static bool Matches(string pin)
        {
            return IsSet && Hash(pin, Convert.FromBase64String(Settings.Prefs.pinSalt)) == Settings.Prefs.pinHash;
        }
    }

    // The number pad, drawn where the buttons normally are.
    partial class Dash
    {
        enum Asking { Nothing, Unlock, OldPin, NewPin, Again }

        Asking asking = Asking.Nothing;
        Blackout blackout;
        string entry = "", firstEntry, padNote;
        int wrong;
        DateTime retryAt;

        void ScreensOff()
        {
            if (!Pin.IsSet) { Ask(Asking.NewPin); padNote = "Set a PIN first, then tap Screens off"; return; }
            if (!full || !screen.HasValue) { Say("Screens off needs the dashboard full screen on the tab", 5); return; }
            if (!Screens.Every().Any(r => r != screen.Value)) { Say("There is no other screen to switch off", 5); return; }
            blackout = new Blackout(screen.Value, digit => BeginInvoke((Action)(() => { PadKey(digit); Render(); })));
            TopMost = true;
            Ask(Asking.Unlock);
            OxideOnScreensOff();
        }

        // Oxide's installer registers itself here, for one user or for the whole machine.
        static bool OxideInstalled()
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                using (var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Oxide"))
                    if (key != null) return true;
            return false;
        }

        // Tell the user Oxide is still going, or ask it to quit, as chosen in Settings.
        void OxideOnScreensOff()
        {
            if (Settings.Prefs.oxide == "off") return;
            foreach (var running in Process.GetProcessesByName("oxide"))
                using (running)
                {
                    if (Settings.Prefs.oxide != "close") { Say("Oxide is still running", 5); return; }
                    try
                    {
                        // A second launch with --quit hands the request to the running copy.
                        using (Process.Start(running.MainModule.FileName, "--quit")) { }
                        Say("Closing Oxide", 5);
                    }
                    catch (System.ComponentModel.Win32Exception) { Say("Could not close Oxide", 5); }
                    return;
                }
        }

        void ScreensOn()
        {
            if (blackout == null) return;
            blackout.Dispose();
            blackout = null;
            TopMost = false;
            asking = Asking.Nothing;
        }

        // Without the tab there is nowhere to type the PIN, so Windows' own lock takes over.
        void GuardBlackout()
        {
            if (blackout == null) return;
            if (!Screens.Every().Contains(blackout.Home))
            {
                Native.LockWorkStation();
                ScreensOn();
                return;
            }
            blackout.Cover();
            Native.SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
        }

        void ChangePin() { Ask(Pin.IsSet ? Asking.OldPin : Asking.NewPin); }

        void Ask(Asking what)
        {
            asking = what;
            entry = "";
            padNote = null;
        }

        // 0-9 types, -1 deletes, -2 confirms, -3 cancels.
        void PadKey(int key)
        {
            if (asking == Asking.Nothing) return;
            if (key == -3) { if (blackout == null) asking = Asking.Nothing; return; }
            if (key == -1) { if (entry.Length > 0) entry = entry.Substring(0, entry.Length - 1); return; }
            if (key >= 0) { if (entry.Length < 8) entry += key; return; }
            if (DateTime.Now < retryAt) { entry = ""; return; }
            var typed = entry;
            entry = "";
            if (typed.Length < 4) { padNote = "Use 4 to 8 digits"; return; }

            if (asking == Asking.Unlock || asking == Asking.OldPin)
            {
                if (!Pin.Matches(typed))
                {
                    padNote = "Wrong PIN";
                    if (++wrong >= 5) { wrong = 0; retryAt = DateTime.Now.AddSeconds(30); }
                    return;
                }
                wrong = 0;
                if (asking == Asking.Unlock) ScreensOn();
                else Ask(Asking.NewPin);
            }
            else if (asking == Asking.NewPin)
            {
                firstEntry = typed;
                Ask(Asking.Again);
            }
            else if (typed == firstEntry)
            {
                Pin.Save(typed);
                asking = Asking.Nothing;
                Say("PIN saved", 4);
            }
            else
            {
                Ask(Asking.NewPin);
                padNote = "Those did not match, try again";
            }
        }

        void Pad()
        {
            var title = asking == Asking.Unlock ? "Screens are off" : asking == Asking.OldPin ? "Current PIN"
                      : asking == Asking.NewPin ? "New PIN" : "New PIN again";
            Write(32, 582, title, 24, Fg, Light);
            Write(32, 630, entry.Length == 0 ? "Enter PIN, then OK" : new string('●', entry.Length), 22,
                  entry.Length == 0 ? Faint : Fg);
            int wait = (int)Math.Ceiling((retryAt - DateTime.Now).TotalSeconds);
            Write(32, 676, wait > 0 ? "Too many tries. Wait " + wait + " s" : padNote, 14, Accent);

            var labels = new[] { "1", "2", "3", "4", "5", "⌫", "6", "7", "8", "9", "0", "OK" };
            for (int i = 0; i < labels.Length; i++)
            {
                int key = i == 5 ? -1 : i == 11 ? -2 : int.Parse(labels[i]);
                PadButton("pad" + i, 428 + i % 6 * 138, 576 + i / 6 * 108, 130, 100, labels[i], 32, key);
            }
            if (asking != Asking.Unlock) PadButton("padx", 32, 720, 180, 64, "Cancel", 16, -3);
        }

        void PadButton(string id, int x, int y, int w, int h, string label, int size, int key)
        {
            lighting = id;
            Box(x, y, w, h, KeyFill, Rule);
            Write(x + w / 2, y + h / 2, label, size, Fg, Text_, 0.5f, 0.5f);
            lighting = null;
            Hit(x, y, w, h, () => Press(id, () => PadKey(key)));
        }
    }
}
