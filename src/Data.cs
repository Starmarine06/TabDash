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
    class Usage { public DateTime At; public string Plan; public Dict Body; }
    class GitHub { public object[] Notes, Mine, Review; }
    class Disk { public string Name; public double Percent, FreeGb; }
    class SystemInfo { public double UsedGb, TotalGb, MemPercent; public List<Disk> Disks; }
    class Deadline { public int Left; public string What; }

    static class Data
    {
        public static volatile string Link, Ssid, Signal, ClaudeError, GitHubError, CalendarError, NotificationError;
        public static volatile List<Notice> Notices;
        public static volatile Usage Claude;
        public static volatile GitHub Hub;
        public static volatile SystemInfo System;
        public static volatile List<KeyValuePair<string, long>> Apps;
        public static volatile List<Deadline> Deadlines;
        public static readonly List<double> Pings = new List<double>(); // -1 means failed
        // One built-in feed and how often it is read. A skin's "every" overrides the usual pace.
        public class Source
        {
            public string Name;
            public int Usual, Least;    // seconds; Usual applies unless a skin says otherwise
            public int? Chosen;         // from a skin; 0 means only when asked
            public DateTime LastRun;
            public readonly AutoResetEvent Wake = new AutoResetEvent(false);

            public int Seconds
            {
                get { var c = Chosen; return c == null ? Usual : c.Value <= 0 ? 0 : Math.Max(c.Value, Least); }
            }
        }

        static Source Feed(string name, int usual, int least) { return new Source { Name = name, Usual = usual, Least = least }; }

        public static readonly Source[] Sources = {
            Feed("link", 15, 5), Feed("ping", 5, 2), Feed("wifi", 30, 5), Feed("system", 5, 2), Feed("apps", 15, 5),
            Feed("claude", 3600, 300), // asks Anthropic, so hourly unless the panel is tapped
            Feed("github", 300, 60), Feed("deadlines", 30, 5), Feed("calendar", 300, 60), Feed("notifications", 5, 2) };

        public static Source Find(string name) { return Array.Find(Sources, x => x.Name == name); }

        static void Every(string name, Action work, Action<string> status)
        {
            var source = Find(name);
            var thread = new Thread(() =>
            {
                while (true)
                {
                    source.LastRun = DateTime.UtcNow;
                    try { work(); if (status != null) status(null); }
                    catch (Exception e) // keep the last good value, record why
                    {
                        var web = e as WebException;
                        var http = web == null ? null : web.Response as HttpWebResponse;
                        if (status != null)
                            status(e is UnauthorizedAccessException ? "expired"
                                : http != null ? "HTTP " + (int)http.StatusCode : e.GetType().Name);
                    }
                    // checked every second, so a changed pace applies without an extra read
                    while (!source.Wake.WaitOne(1000))
                    {
                        int seconds = source.Seconds;
                        if (seconds > 0 && (DateTime.UtcNow - source.LastRun).TotalSeconds >= seconds) break;
                    }
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        // Everything but Claude, which only follows its own timer and a tap on its panel.
        public static void Refresh() { foreach (var x in Sources) if (x.Name != "claude") x.Wake.Set(); }

        public static void Refresh(string name)
        {
            var source = Find(name);
            if (source != null) source.Wake.Set();
        }

        public static void Start()
        {
            Every("link", CheckLink, null);
            Every("ping", Ping, null);
            Every("wifi", Wifi, null);
            Every("system", ReadSystem, null);
            Every("apps", ReadApps, null);
            Every("claude", ReadClaude, e => ClaudeError = e);
            Every("github", ReadGitHub, e => GitHubError = e);
            Every("deadlines", ReadDeadlines, null);
            Every("calendar", Diary.Read, e => CalendarError = e);
            Every("notifications", Toasts.Read, e => NotificationError = e);
        }

        // online / portal (a login page is intercepting) / offline
        static void CheckLink()
        {
            var request = (HttpWebRequest)WebRequest.Create("http://www.msftconnecttest.com/connecttest.txt");
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Timeout = 6000;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                    Link = response.StatusCode == HttpStatusCode.OK && reader.ReadToEnd().Trim() == "Microsoft Connect Test"
                        ? "online" : "portal";
            }
            catch (WebException e) { Link = e.Response != null ? "portal" : "offline"; }
            catch (IOException) { Link = "offline"; }
        }

        static void Ping()
        {
            var clock = Stopwatch.StartNew();
            double ms = -1;
            using (var client = new TcpClient())
            {
                try
                {
                    var pending = client.BeginConnect("1.1.1.1", 443, null, null);
                    if (pending.AsyncWaitHandle.WaitOne(3000)) { client.EndConnect(pending); ms = clock.Elapsed.TotalMilliseconds; }
                }
                catch (SocketException) { }
            }
            lock (Pings)
            {
                Pings.Add(ms);
                if (Pings.Count > 60) Pings.RemoveAt(0);
            }
        }

        static string Run(string file, string args)
        {
            var info = new ProcessStartInfo(file, args);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            using (var p = Process.Start(info))
            {
                var output = p.StandardOutput.ReadToEndAsync();
                var errors = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(30000)) { p.Kill(); throw new TimeoutException(); }
                if (p.ExitCode != 0) throw new InvalidOperationException(errors.Result);
                return output.Result;
            }
        }

        static void Wifi()
        {
            string ssid = null, signal = null;
            foreach (var line in Run("netsh", "wlan show interfaces").Split('\n'))
            {
                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                var key = line.Substring(0, colon).Trim();
                if (key == "SSID" && ssid == null) ssid = line.Substring(colon + 1).Trim();
                if (key == "Signal" && signal == null) signal = line.Substring(colon + 1).Trim();
            }
            Ssid = ssid;
            Signal = signal;
        }

        static void ReadSystem()
        {
            var mem = new Native.MEMORYSTATUSEX();
            Native.GlobalMemoryStatusEx(mem);
            const double gb = 1073741824.0;
            var disks = new List<Disk>();
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType == DriveType.CDRom || d.DriveType == DriveType.Network || !d.IsReady) continue;
                disks.Add(new Disk { Name = d.Name.Substring(0, 2), FreeGb = d.TotalFreeSpace / gb,
                                     Percent = 100.0 * (d.TotalSize - d.TotalFreeSpace) / d.TotalSize });
            }
            System = new SystemInfo
            {
                TotalGb = mem.ullTotalPhys / gb,
                UsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / gb,
                MemPercent = 100.0 * (mem.ullTotalPhys - mem.ullAvailPhys) / mem.ullTotalPhys,
                Disks = disks
            };
        }

        static void ReadApps()
        {
            var totals = new Dictionary<string, long>();
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    // these are Windows internals, not apps
                    var name = p.ProcessName;
                    if (name == "Memory Compression" || name == "MemCompression" || name == "Registry"
                        || name == "System" || name == "Idle") continue;
                    long used;
                    totals.TryGetValue(name, out used);
                    totals[name] = used + p.WorkingSet64;
                }
            Apps = totals.OrderByDescending(kv => kv.Value).Take(4).ToList();
        }

        // Plan limits for the signed-in account. Read-only: the token is never
        // refreshed or stored here, and is only sent to api.anthropic.com.
        static void ReadClaude()
        {
            if (!Settings.Prefs.claude) { Claude = null; return; } // off: the token is never read
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                    @".claude\.credentials.json");
            var json = new JavaScriptSerializer();
            var oauth = (Dict)((Dict)json.DeserializeObject(File.ReadAllText(path)))["claudeAiOauth"];
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if (oauth.ContainsKey("expiresAt") && epoch.AddMilliseconds(Convert.ToDouble(oauth["expiresAt"])) < DateTime.UtcNow)
                throw new UnauthorizedAccessException();
            var request = (HttpWebRequest)WebRequest.Create("https://api.anthropic.com/api/oauth/usage");
            request.Headers["Authorization"] = "Bearer " + oauth["accessToken"];
            request.Headers["anthropic-beta"] = "oauth-2025-04-20";
            request.UserAgent = "tabdash/1.0";
            request.Timeout = 15000;
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
                Claude = new Usage
                {
                    At = DateTime.UtcNow,
                    Plan = oauth.ContainsKey("subscriptionType") ? Convert.ToString(oauth["subscriptionType"]) : "",
                    Body = (Dict)json.DeserializeObject(reader.ReadToEnd())
                };
        }

        static object[] Gh(string args)
        {
            return (object[])new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(Run("gh", args));
        }

        static void ReadGitHub()
        {
            if (!Settings.Prefs.github) { Hub = null; return; }
            Hub = new GitHub
            {
                Notes = Gh("api notifications?per_page=50"),
                Mine = Gh("search prs --author=@me --state=open --limit=20 --json=title,repository"),
                Review = Gh("search prs --review-requested=@me --state=open --limit=20 --json=title,repository")
            };
        }

        static void ReadDeadlines()
        {
            var found = new List<Deadline>();
            foreach (var line in File.ReadAllLines(Settings.Deadlines))
            {
                int bar = line.IndexOf('|');
                if (bar < 0 || line.TrimStart().StartsWith("#")) continue;
                DateTime day;
                if (!DateTime.TryParseExact(line.Substring(0, bar).Trim(), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) continue;
                int left = (day - DateTime.Today).Days;
                if (left >= 0) found.Add(new Deadline { Left = left, What = line.Substring(bar + 1).Trim() });
            }
            Deadlines = found.OrderBy(d => d.Left).ToList();
        }
    }

    // Speed and today's total for the physical adapters.
    class Traffic
    {
        public double Down, Up;
        public long Total;
        public string Ip = "--";
        string day = DateTime.Today.ToString("yyyy-MM-dd");
        long lastRx = -1, lastTx;
        DateTime lastAt, savedAt = DateTime.UtcNow;

        public Traffic()
        {
            try
            {
                var saved = (Dict)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Settings.State));
                if ((string)saved["day"] == day) Total = Convert.ToInt64(saved["total"]);
            }
            catch (Exception) { } // no saved total yet
        }

        public void Sample()
        {
            long rx = 0, tx = 0;
            string ip = "--";
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!(nic.Name.StartsWith("Wi-Fi") || nic.Name.StartsWith("Ethernet"))
                    || nic.OperationalStatus != OperationalStatus.Up) continue;
                var s = nic.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
                if (nic.Name.StartsWith("Wi-Fi"))
                    foreach (var a in nic.GetIPProperties().UnicastAddresses)
                        if (a.Address.AddressFamily == AddressFamily.InterNetwork) ip = a.Address.ToString();
            }
            Ip = ip;
            var now = DateTime.UtcNow;
            if (lastRx >= 0)
            {
                long dr = Math.Max(rx - lastRx, 0), dt = Math.Max(tx - lastTx, 0);
                double seconds = Math.Max((now - lastAt).TotalSeconds, 0.1);
                Down = dr / seconds;
                Up = dt / seconds;
                var today = DateTime.Today.ToString("yyyy-MM-dd");
                if (today != day) { day = today; Total = 0; }
                Total += dr + dt;
            }
            lastRx = rx; lastTx = tx; lastAt = now;
            if ((now - savedAt).TotalSeconds > 60) Save();
        }

        public void Save()
        {
            savedAt = DateTime.UtcNow;
            File.WriteAllText(Settings.State, "{\"day\": \"" + day + "\", \"total\": " + Total + "}");
        }
    }
}
