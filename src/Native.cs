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
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [StructLayout(LayoutKind.Sequential)]
        public class MEMORYSTATUSEX
        {
            public int dwLength = 64; public int dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, a, b, c, d, e;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        public struct INPUT
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public KEYBDINPUT ki;
        }

        public delegate bool MonitorProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool EnumDisplayDevices(string device, int index, ref DISPLAY_DEVICE info, int flags);
        [DllImport("user32.dll")]
        public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, int flags, IntPtr extra);
        [DllImport("user32.dll")] public static extern uint SendInput(uint count, ref INPUT input, int size);
        [DllImport("user32.dll")] public static extern bool LockWorkStation();
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, int flags);
        [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX status);
        [DllImport("kernel32.dll")] public static extern ulong GetTickCount64();
        [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int value);
    }

    static class Screens
    {
        // The spacedesk monitor picked in settings; "auto" takes the smallest one.
        public static Rectangle? Find()
        {
            return Settings.Prefs.screen == "auto"
                ? All().Cast<Rectangle?>().FirstOrDefault()
                : All().Where(r => Name(r) == Settings.Prefs.screen).Cast<Rectangle?>().FirstOrDefault();
        }

        public static string Name(Rectangle r) { return r.Width + "x" + r.Height; }

        // Every monitor, spacedesk or not.
        public static List<Rectangle> Every()
        {
            var found = new List<Rectangle>();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr m, IntPtr h, IntPtr r, IntPtr p)
            {
                var info = new Native.MONITORINFOEX();
                info.cbSize = Marshal.SizeOf(info);
                Native.GetMonitorInfo(m, ref info);
                found.Add(Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top,
                                             info.rcMonitor.Right, info.rcMonitor.Bottom));
                return true;
            }, IntPtr.Zero);
            return found;
        }

        public static List<Rectangle> All()
        {
            var adapters = new Dictionary<string, string>();
            for (int i = 0; ; i++)
            {
                var d = new Native.DISPLAY_DEVICE();
                d.cb = Marshal.SizeOf(d);
                if (!Native.EnumDisplayDevices(null, i, ref d, 0)) break;
                adapters[d.DeviceName] = d.DeviceString;
            }
            var found = new List<Rectangle>();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr m, IntPtr h, IntPtr r, IntPtr p)
            {
                var info = new Native.MONITORINFOEX();
                info.cbSize = Marshal.SizeOf(info);
                Native.GetMonitorInfo(m, ref info);
                var box = Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top,
                                             info.rcMonitor.Right, info.rcMonitor.Bottom);
                string name;
                if (adapters.TryGetValue(info.szDevice, out name) && name.ToLowerInvariant().Contains("spacedesk"))
                    found.Add(box);
                return true;
            }, IntPtr.Zero);
            return found.OrderBy(r => (long)r.Width * r.Height).ToList();
        }
    }
}
