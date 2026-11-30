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
    static class Actions
    {
        // Injected keystrokes can trip anti-cheat, so macros stay off while these have focus.
        static readonly string[] Protected = { "fortniteclient-win64-shipping", "valorant-win64-shipping",
            "cs2", "r5apex", "r5apex_dx12", "rainbowsix", "tslgame", "gta5", "gta5_enhanced" };

        static readonly Dictionary<string, byte> Keys = new Dictionary<string, byte> {
            {"ctrl", 0x11}, {"shift", 0x10}, {"alt", 0x12}, {"win", 0x5B}, {"tab", 0x09}, {"enter", 0x0D},
            {"esc", 0x1B}, {"space", 0x20}, {"delete", 0x2E}, {"backspace", 0x08}, {"left", 0x25},
            {"up", 0x26}, {"right", 0x27}, {"down", 0x28}, {"home", 0x24}, {"end", 0x23},
            {"printscreen", 0x2C}, {".", 0xBE}, {",", 0xBC}, {"playpause", 0xB3}, {"next", 0xB0},
            {"prev", 0xB1}, {"mute", 0xAD}, {"voldown", 0xAE}, {"volup", 0xAF} };

        static byte Code(string name)
        {
            byte code;
            int f;
            if (Keys.TryGetValue(name, out code)) return code;
            if (name.Length == 1 && char.IsLetterOrDigit(name[0])) return (byte)char.ToUpperInvariant(name[0]);
            if (name.StartsWith("f") && int.TryParse(name.Substring(1), out f) && f >= 1 && f <= 24) return (byte)(0x6F + f);
            throw new ArgumentException("unknown key '" + name + "'");
        }

        public static void Tap(string combo)
        {
            var codes = combo.Split('+').Select(k => Code(k.Trim().ToLowerInvariant())).ToArray();
            foreach (var c in codes) Native.keybd_event(c, 0, 0, IntPtr.Zero);
            foreach (var c in codes.Reverse()) Native.keybd_event(c, 0, 2, IntPtr.Zero);
        }

        static void Type(string text)
        {
            foreach (char c in text)
                foreach (uint flags in new uint[] { 4, 6 }) // unicode down, unicode up
                {
                    var input = new Native.INPUT { type = 1 };
                    input.ki.wScan = c;
                    input.ki.dwFlags = flags;
                    Native.SendInput(1, ref input, Marshal.SizeOf(typeof(Native.INPUT)));
                }
        }

        static bool ProtectedGameFocused()
        {
            int pid;
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            try
            {
                using (var p = Process.GetProcessById(pid))
                    return Protected.Contains(p.ProcessName.ToLowerInvariant());
            }
            catch (ArgumentException) { return false; }
        }

        static string Which(string name)
        {
            if (name.Contains("\\") || name.Contains("/")) return name;
            var extensions = Path.HasExtension(name) ? new[] { "" } : new[] { ".exe", ".cmd", ".bat" };
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                foreach (var ext in extensions)
                {
                    try
                    {
                        var full = Path.Combine(dir, name + ext);
                        if (File.Exists(full)) return full;
                    }
                    catch (ArgumentException) { }
                }
            return name;
        }

        public static void Open(string target, string args)
        {
            var info = new ProcessStartInfo(Which(Environment.ExpandEnvironmentVariables(target)),
                                            Environment.ExpandEnvironmentVariables(args ?? ""));
            var lower = info.FileName.ToLowerInvariant();
            if (lower.EndsWith(".cmd") || lower.EndsWith(".bat")) info.WindowStyle = ProcessWindowStyle.Hidden;
            var started = Process.Start(info);
            if (started != null) started.Dispose();
        }

        public static string Run(Button b)
        {
            if (b.run != null) { Open(b.run, b.args); return "Opening " + b.label; }
            if (ProtectedGameFocused()) return "Macros are off while a protected game has focus";
            if (b.keys != null) Tap(b.keys);
            else if (b.text != null) Type(b.text);
            else return "Button has no run, keys or text";
            return "Sent " + b.label;
        }

        // Download 10 MB and report the rate.
        public static string SpeedTest()
        {
            var request = (HttpWebRequest)WebRequest.Create("https://speed.cloudflare.com/__down?bytes=10000000");
            request.UserAgent = "Mozilla/5.0 tabdash/1.0";
            request.Timeout = request.ReadWriteTimeout = 20000;
            var clock = Stopwatch.StartNew();
            long got = 0;
            using (var response = request.GetResponse())
            using (var stream = response.GetResponseStream())
            {
                var buffer = new byte[65536];
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0 && clock.Elapsed.TotalSeconds < 15) got += n;
            }
            return string.Format("Download: {0:0.0} Mbit/s", got * 8 / 1e6 / clock.Elapsed.TotalSeconds);
        }
    }
}
