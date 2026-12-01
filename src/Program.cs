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
    static class Program
    {
        // Open once per connection, so quitting the dashboard keeps it closed.
        static void Watch()
        {
            bool connected = false;
            while (Startup.Enabled) // switching auto start off also ends the watcher
            {
                Settings.LoadPrefs();
                bool now = Screens.Find().HasValue;
                if (now && !connected)
                {
                    Thread.Sleep(3000); // let Windows finish arranging the new monitor
                    using (Process.Start(Application.ExecutablePath, "--auto")) { }
                }
                connected = now;
                Thread.Sleep(3000);
            }
        }

        [STAThread]
        static void Main(string[] args)
        {
            Native.SetProcessDpiAwareness(2);
            bool watching = args.Contains("--watch"), first;
            using (var mutex = new Mutex(true, watching ? "TabDashWatcher" : "TabDashSingleInstance", out first))
            {
                if (!first)
                {
                    if (!args.Contains("--updated")) return;
                    // the copy being replaced is on its way out
                    try { if (!mutex.WaitOne(15000)) return; }
                    catch (AbandonedMutexException) { }
                }
                Settings.LoadPrefs();
                if (watching) { Watch(); return; }
                if (Startup.Enabled) Startup.Enabled = true; // keep the path right if the exe moved
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                // stay out of the way of whatever else is running
                using (var me = Process.GetCurrentProcess()) me.PriorityClass = ProcessPriorityClass.BelowNormal;
                Settings.Create();
                Backlight.Restore(); // in case screens off ended with a crash or a restart
                Skins.WriteDefaults();
                Skins.Upgrade();
                Skins.Reload(true);
                Data.Start();
                Updates.CleanUp();
                if (Settings.Prefs.updates) Updates.CheckInBackground();
                Application.EnableVisualStyles();
                var dash = new Dash(args.Contains("--auto"));
                Application.Run(dash);
            }
        }
    }
}
