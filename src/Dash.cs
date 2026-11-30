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
    // One thing on screen. The key describes it completely, so only changes get repainted.
    class Op
    {
        public string Key;
        public RectangleF Bounds;
        public Action<Graphics> Paint;
    }

    class Dash : Form
    {
        const int W = 1280, H = 800;
        static readonly Color Bg = Hex("000000"), Fg = Hex("f2f2f2"), Dim = Hex("8a8a8a"), Faint = Hex("505050"),
            Rule = Hex("242424"), KeyFill = Hex("101010");
        static Color Accent = Hex("ff5a36");
        const string Light = "Segoe UI Light", Text_ = "Segoe UI", Bold = "Segoe UI Semibold", Icons = "Segoe MDL2 Assets";
        static readonly string[] Tabs = { "MEDIA", "MIXER", "APPS", "SYSTEM", "TOOLS", "MACROS", "SETTINGS" };
        static readonly string[] Accents = { "ff5a36", "5aa9ff", "3ecf8e", "f5b942" };
        static readonly int[] Cols = { 32, 450, 868 };

        readonly bool auto;
        readonly Traffic traffic = new Traffic();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();
        readonly Graphics measure = Graphics.FromImage(new Bitmap(1, 1));
        List<Op> ops = new List<Op>(), next;
        List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
        Dictionary<string, List<Button>> config;
        Rectangle? screen;
        bool full = true;
        bool? muted;
        int ticks, missing, page;
        float scale = 1, left, top; // the layout is centred on other screen shapes
        string tab, pressed, armed, toast = "";
        DateTime armedUntil, toastUntil;
        DateTime? focusEnd;
        long idleTime, busyTotal;
        double cpu;

        static Color Hex(string s) { return ColorTranslator.FromHtml("#" + s); }

        public Dash(bool auto)
        {
            this.auto = auto;
            Text = "TabDash";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            tab = Tabs.Contains(Settings.Prefs.tab) ? Settings.Prefs.tab : "MEDIA";
            full = Settings.Prefs.full;
            ApplyAccent();
            BackColor = Bg;
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;
            string error;
            config = Settings.Load(out error);
            if (error != null) Say(error, 10);
            muted = Audio.Mic(false);
            Place();
            timer.Interval = 1000;
            timer.Tick += delegate { Tick(); };
            timer.Start();
            Tick();
        }

        // Taps must not take focus, so games keep it and macros reach the right app.
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return p;
            }
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; } // WM_MOUSEACTIVATE: do not activate
            base.WndProc(ref m);
        }

        // Come to the front once, without taking focus and without staying on top.
        void Raise()
        {
            Native.SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
            Native.SetWindowPos(Handle, (IntPtr)(-2), 0, 0, 0, 0, 0x13);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Raise();
        }

        void Place()
        {
            screen = Screens.Find();
            if (full && screen.HasValue)
            {
                FormBorderStyle = FormBorderStyle.None;
                Bounds = screen.Value;
            }
            else
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = new Rectangle(60, 60, 1120, 700);
            }
            Render();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (ClientSize.Width > 0)
            {
                scale = Math.Min(ClientSize.Width / (float)W, ClientSize.Height / (float)H);
                left = (ClientSize.Width - W * scale) / 2;
                top = (ClientSize.Height - H * scale) / 2;
            }
            Invalidate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            timer.Stop();
            traffic.Save();
            base.OnFormClosing(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.TranslateTransform(left, top);
            g.ScaleTransform(scale, scale);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var clip = g.ClipBounds;
            foreach (var op in ops)
                if (op.Bounds.IntersectsWith(clip)) op.Paint(g);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            var at = new PointF((e.X - left) / scale, (e.Y - top) / scale);
            foreach (var hit in hits)
                if (hit.Key.Contains(at))
                {
                    hit.Value();
                    if (!IsDisposed) Render();
                    return;
                }
        }

        // ---- drawing
        void Add(string key, RectangleF bounds, Action<Graphics> paint)
        {
            next.Add(new Op { Key = key, Bounds = bounds, Paint = paint });
        }

        void Box(float x, float y, float w, float h, Color fill, Color? outline = null)
        {
            var r = new RectangleF(x, y, w, h);
            Add("box" + r + fill.ToArgb() + outline, RectangleF.Inflate(r, 2, 2), g =>
            {
                using (var b = new SolidBrush(fill)) g.FillRectangle(b, r);
                if (outline.HasValue)
                    using (var p = new Pen(outline.Value)) g.DrawRectangle(p, r.X, r.Y, r.Width, r.Height);
            });
        }

        void Write(float x, float y, string value, int size, Color color, string family = Text_,
                   float ax = 0, float ay = 0)
        {
            if (string.IsNullOrEmpty(value)) return;
            Font font;
            if (!fonts.TryGetValue(family + size, out font))
                fonts[family + size] = font = new Font(family, size, FontStyle.Regular, GraphicsUnit.Pixel);
            var area = measure.MeasureString(value, font, PointF.Empty, StringFormat.GenericTypographic);
            var at = new PointF(x - area.Width * ax, y - area.Height * ay);
            Add("text" + at + value + size + family + color.ToArgb(),
                RectangleF.Inflate(new RectangleF(at, area), 8, 4), g =>
                {
                    using (var b = new SolidBrush(color)) g.DrawString(value, font, b, at, StringFormat.GenericTypographic);
                });
        }

        void Bar(float x, float y, float w, double percent, Color color)
        {
            Box(x, y, w, 3, Rule);
            Box(x, y, (float)(w * Math.Min(Math.Max(percent, 0), 100) / 100), 3, color);
        }

        void Render()
        {
            next = new List<Op>();
            hits = new List<KeyValuePair<RectangleF, Action>>();
            Box(32, 100, 1216, 1, Rule);
            Box(32, 356, 1216, 1, Rule);
            Box(32, 560, 1216, 1, Rule);
            Box(430, 116, 1, 428, Rule);
            Box(848, 116, 1, 428, Rule);
            string[] upper = { "CLAUDE", "NETWORK", "SYSTEM" }, lower = { "TOP APPS", "GITHUB", "DEADLINES" };
            for (int i = 0; i < 3; i++)
            {
                Write(Cols[i], 114, upper[i], 13, Dim, Bold);
                Write(Cols[i], 370, lower[i], 13, Dim, Bold);
            }
            Header(); ClaudePanel(); Network(); SystemPanel(); AppsPanel(); GitHubPanel(); DeadlinesPanel(); Deck();

            // repaint only what appeared, disappeared or changed
            var before = new HashSet<string>(ops.Select(o => o.Key));
            var after = new HashSet<string>(next.Select(o => o.Key));
            var dirty = ops.Where(o => !after.Contains(o.Key)).Concat(next.Where(o => !before.Contains(o.Key))).ToList();
            ops = next;
            foreach (var op in dirty)
                Invalidate(Rectangle.Ceiling(new RectangleF(left + op.Bounds.X * scale - 1, top + op.Bounds.Y * scale - 1,
                    op.Bounds.Width * scale + 2, op.Bounds.Height * scale + 2)));
        }

        // ---- formatting
        static string Speed(double b)
        {
            return b >= 1048576 ? (b / 1048576).ToString("0.0") + " MB/s" : (b / 1024).ToString("0") + " KB/s";
        }
        static string Bytes(double b)
        {
            return b >= 1073741824 ? (b / 1073741824).ToString("0.00") + " GB" : (b / 1048576).ToString("0") + " MB";
        }
        static string Span(double seconds)
        {
            long m = (long)(Math.Max(seconds, 0) / 60), d = m / 1440, h = m / 60 % 24;
            m %= 60;
            return d > 0 ? d + "d " + h + "h" : h > 0 ? h + "h " + m.ToString("00") + "m" : m + "m";
        }
        static Color Hot(double value, double limit) { return value >= limit ? Accent : Fg; }
        static string Clip(string s, int n) { return s.Length <= n ? s : s.Substring(0, n - 1) + "…"; }

        // ---- panels
        void Header()
        {
            var now = DateTime.Now;
            Write(28, 4, now.ToString("HH:mm"), 70, Fg, Light);
            Write(236, 28, now.ToString("dddd", CultureInfo.InvariantCulture), 22, Fg);
            Write(236, 58, now.ToString("dd MMMM", CultureInfo.InvariantCulture), 17, Dim);
            var message = DateTime.Now < toastUntil ? toast : "";
            var color = Fg;
            if (message == "" && focusEnd.HasValue)
            {
                int left = Math.Max((int)(focusEnd.Value - DateTime.Now).TotalSeconds, 0);
                message = string.Format("Focus  {0:00}:{1:00}", left / 60, left % 60);
                color = Accent;
            }
            Write(700, 50, Clip(message, 48), 24, color, Light, 0.5f, 0.5f);
            var link = Data.Link;
            var label = link == "online" ? "ONLINE" : link == "portal" ? "WI-FI LOGIN NEEDED"
                      : link == "offline" ? "OFFLINE" : "CHECKING";
            Write(1248, 50, "●  " + label, 20, link == "online" ? Fg : link == null ? Dim : Accent, Bold, 1, 0.5f);
        }

        static Dict Entry(Dict body, string key)
        {
            object v;
            return body != null && body.TryGetValue(key, out v) ? v as Dict : null;
        }

        static double? Percent(Dict entry)
        {
            object v;
            return entry != null && entry.TryGetValue("utilization", out v) && v != null
                ? Convert.ToDouble(v) : (double?)null;
        }

        void ClaudePanel()
        {
            if (!Settings.Prefs.claude) { Write(Cols[0], 140, "Off. Turn on in SETTINGS.", 15, Faint); return; }
            var c = Data.Claude;
            var body = c == null ? null : c.Body;
            int x = Cols[0];
            string[] keys = { "five_hour", "seven_day" }, names = { "5 hours", "This week" };
            for (int i = 0; i < 2; i++)
            {
                var entry = Entry(body, keys[i]);
                var pct = Percent(entry);
                int cx = x + i * 196;
                var color = pct.HasValue ? Hot(pct.Value, 80) : Fg;
                Write(cx, 140, names[i], 16, Dim);
                Write(cx - 4, 158, pct.HasValue ? pct.Value.ToString("0") + "%" : "--", 66, color, Light);
                Bar(cx, 248, 172, pct ?? 0, color);
                object reset;
                if (entry != null && entry.TryGetValue("resets_at", out reset) && reset != null)
                {
                    var at = DateTimeOffset.Parse((string)reset, CultureInfo.InvariantCulture);
                    Write(cx, 260, "resets in " + Span((at - DateTimeOffset.UtcNow).TotalSeconds), 14, Dim);
                }
            }
            var extra = "";
            foreach (var pair in new[] { new[] { "seven_day_opus", "Opus" }, new[] { "seven_day_sonnet", "Sonnet" } })
            {
                var pct = Percent(Entry(body, pair[0]));
                if (pct.HasValue) extra += pair[1] + " week " + pct.Value.ToString("0") + "%   ";
            }
            Write(x, 292, extra, 15, Dim);
            var error = Data.ClaudeError;
            if (error != null)
                Write(x, 326, error == "expired" ? "Sign-in expired: open Claude Code once"
                      : error.EndsWith("NotFoundException") ? "Sign in to Claude Code first"
                      : "Can't refresh (" + error + ")", 13, Accent);
            else if (c != null)
                Write(x, 326, CultureInfo.InvariantCulture.TextInfo.ToTitleCase(c.Plan) + " plan · "
                      + Span((DateTime.UtcNow - c.At).TotalSeconds) + " ago", 13, Faint);
            else
                Write(x, 326, "Loading…", 13, Dim);
        }

        void Network()
        {
            int x = Cols[1];
            double[] pings;
            lock (Data.Pings) pings = Data.Pings.ToArray();
            bool show = Settings.Prefs.network;
            Write(x, 134, show ? Clip(Data.Ssid ?? "Wired / unknown", 22) : "Network", 22, Fg);
            Write(x + 368, 140, Data.Signal, 16, Dim, Text_, 1);
            Write(x, 168, "↓ " + Speed(traffic.Down), 32, Fg, Light);
            Write(x + 192, 168, "↑ " + Speed(traffic.Up), 32, Dim, Light);
            double ms = pings.Length > 0 ? pings[pings.Length - 1] : -1;
            Write(x, 218, "Ping " + (ms < 0 ? "--" : ms.ToString("0") + " ms"), 17, ms < 0 ? Accent : Hot(ms, 150));
            double loss = pings.Length > 0 ? pings.Count(p => p < 0) * 100.0 / pings.Length : 0;
            Write(x + 368, 220, loss.ToString("0") + "% failed", 14, Dim, Text_, 1);
            for (int j = 0; j < pings.Length; j++)
            {
                double p = pings[j];
                float h = p < 0 ? 44 : (float)Math.Min(Math.Max(44 * p / 250, 2), 44);
                Box(x + (60 - pings.Length + j) * 6.1f, 292 - h, 3.5f, h, p < 0 || p >= 150 ? Accent : Faint);
            }
            Write(x, 304, Bytes(traffic.Total) + " used today", 16, Fg);
            if (show) Write(x, 326, traffic.Ip, 13, Faint);
        }

        void Meter(int y, string name, string value, double percent, Color color)
        {
            Write(Cols[2], y, name, 16, Dim);
            Write(Cols[2] + 380, y - 3, value, 20, color, Light, 1);
            Bar(Cols[2], y + 29, 380, percent, color);
        }

        void SystemPanel()
        {
            var s = Data.System;
            Meter(140, "CPU", cpu.ToString("0") + "%", cpu, Hot(cpu, 90));
            if (s == null) return;
            Meter(188, "Memory", s.UsedGb.ToString("0.0") + " / " + s.TotalGb.ToString("0.0") + " GB",
                  s.MemPercent, Hot(s.MemPercent, 90));
            var power = SystemInformation.PowerStatus;
            if ((power.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0)
            {
                double pct = Math.Round(power.BatteryLifePercent * 100);
                bool plugged = power.PowerLineStatus == PowerLineStatus.Online;
                var state = plugged ? "charging" : power.BatteryLifeRemaining > 0
                    ? Span(power.BatteryLifeRemaining) + " left" : "on battery";
                Meter(236, "Battery · " + state, pct + "%", pct, !plugged && pct <= 20 ? Accent : Fg);
            }
            Write(Cols[2], 292, string.Join("    ", s.Disks.Take(3).Select(d => d.Name + " " + d.FreeGb.ToString("0") + " GB free")),
                  16, s.Disks.Any(d => d.Percent >= 92) ? Accent : Fg);
            Write(Cols[2], 326, "Up " + Span(Native.GetTickCount64() / 1000.0), 13, Faint);
        }

        void AppsPanel()
        {
            var apps = Data.Apps;
            if (apps == null) return;
            for (int i = 0; i < apps.Count; i++)
            {
                Write(Cols[0], 398 + i * 36, Clip(apps[i].Key, 28), 17, Fg);
                Write(Cols[0] + 368, 398 + i * 36, Bytes(apps[i].Value), 17, Dim, Text_, 1);
            }
        }

        void GitHubPanel()
        {
            int x = Cols[1];
            if (!Settings.Prefs.github) { Write(x, 398, "Off. Turn on in SETTINGS.", 15, Faint); return; }
            var g = Data.Hub;
            var error = Data.GitHubError;
            if (error != null)
                Write(x, 534, error == "Win32Exception" ? "Needs the GitHub CLI (gh)" : "Can't refresh (" + error + ")", 12, Accent);
            else if (g == null) Write(x, 534, "Loading…", 12, Dim);
            if (g == null) return;
            string[] names = { "unread", "my PRs", "to review" };
            int[] counts = { g.Notes.Length, g.Mine.Length, g.Review.Length };
            for (int i = 0; i < 3; i++)
            {
                Write(x + i * 130, 390, counts[i].ToString(), 44, counts[i] > 0 ? Fg : Faint, Light);
                Write(x + i * 130, 448, names[i], 14, Dim);
            }
            Func<object, string> pr = o => (string)((Dict)((Dict)o)["repository"])["name"] + ": " + (string)((Dict)o)["title"];
            var lines = g.Review.Select(o => "review: " + (string)((Dict)o)["title"])
                .Concat(g.Notes.Select(o => (string)((Dict)((Dict)o)["repository"])["name"] + ": "
                                            + (string)((Dict)((Dict)o)["subject"])["title"]))
                .Concat(g.Mine.Select(pr)).DefaultIfEmpty("All clear.").Take(2).ToList();
            for (int i = 0; i < lines.Count; i++) Write(x, 478 + i * 26, Clip(lines[i], 44), 15, Fg);
        }

        void DeadlinesPanel()
        {
            int x = Cols[2];
            var rows = Data.Deadlines;
            if (rows == null || rows.Count == 0) { Write(x, 398, "Nothing yet. TOOLS > Deadlines", 15, Faint); return; }
            for (int i = 0; i < Math.Min(rows.Count, 4); i++)
            {
                int left = rows[i].Left;
                Write(x, 398 + i * 36, left == 0 ? "today" : left + "d", 17, left <= 3 ? Accent : Dim, Bold);
                Write(x + 70, 398 + i * 36, Clip(rows[i].What, 30), 17, Fg);
            }
        }

        // ---- buttons
        class Choice
        {
            public string Id, Icon, Label;
            public Action Act;
            public bool Lit, Confirm;
        }

        static Choice C(string id, string icon, string label, Action act, bool lit = false, bool confirm = false)
        {
            return new Choice { Id = id, Icon = icon, Label = label, Act = act, Lit = lit, Confirm = confirm };
        }

        static Choice Key(string icon, string label, string combo)
        {
            return C(combo, icon, label, () => Actions.Tap(combo));
        }

        List<Choice> Choices()
        {
            if (tab == "MEDIA")
                return new List<Choice> { Key("E892", "Previous", "prev"), Key("E768", "Play / Pause", "playpause"),
                    Key("E893", "Next", "next"), Key("E993", "Volume −", "voldown"),
                    Key("E995", "Volume +", "volup"), Key("E74F", "Mute", "mute") };
            if (tab == "SYSTEM")
                return new List<Choice> {
                    Key("E8C6", "Screenshot", "win+shift+s"),
                    C("mic", "E720", muted == null ? "Mic: no device" : muted.Value ? "Mic: muted" : "Mic: on",
                      () => muted = Audio.Mic(true), muted == true),
                    C("task", "E9D9", "Task Manager", () => Actions.Open("taskmgr.exe", "")),
                    Key("E7F4", "Show desktop", "win+d"),
                    C("lock", "E72E", "Lock", () => Native.LockWorkStation()),
                    C("sleep", "E708", "Sleep", () => Application.SetSuspendState(PowerState.Suspend, false, false), false, true) };
            if (tab == "TOOLS")
                return new List<Choice> {
                    C("refresh", "E72C", "Refresh all", RefreshAll),
                    C("focus", "E916", focusEnd.HasValue ? "Stop focus" : "Focus " + Settings.Prefs.focus + " min",
                      () => focusEnd = focusEnd.HasValue ? (DateTime?)null : DateTime.Now.AddMinutes(Settings.Prefs.focus),
                      focusEnd.HasValue),
                    C("speed", "EC4A", "Speed test", SpeedTest),
                    C("dead", "E710", "Deadlines", () => Actions.Open("notepad.exe", "\"" + Settings.Deadlines + "\"")),
                    C("edit", "E70F", "Edit buttons", () => Actions.Open("notepad.exe", "\"" + Settings.Buttons + "\"")),
                    C("window", "E740", "Window / Full", () => { full = Settings.Prefs.full = !full; Settings.SavePrefs(); Place(); }),
                    C("quit", "E8BB", "Quit", Close, false, true) };
            if (tab == "SETTINGS") return SettingChoices();
            var group = tab.ToLowerInvariant();
            return config[group].Select((b, i) => C(group + i, b.icon ?? "E768", b.label, () => Say(Actions.Run(b), 3))).ToList();
        }

        static string OnOff(bool value) { return value ? "on" : "off"; }

        // Flip a preference, save it straight away and refresh what depends on it.
        Choice Setting(string id, string icon, string label, bool lit, Action change)
        {
            return C("set-" + id, icon, label, () =>
            {
                change();
                Settings.SavePrefs();
                ApplyAccent();
                Data.Refresh();
            }, lit);
        }

        static T After<T>(IList<T> options, T current)
        {
            return options[(options.IndexOf(current) + 1) % options.Count];
        }

        List<Choice> SettingChoices()
        {
            var p = Settings.Prefs;
            bool startup = Startup.Enabled;
            return new List<Choice> {
                C("set-startup", "E7E8", "Auto start: " + OnOff(startup), () =>
                {
                    Startup.Enabled = !startup;
                    if (!startup) using (Process.Start(Application.ExecutablePath, "--watch")) { }
                }, startup),
                Setting("screen", "E7F4", "Screen: " + p.screen, false, () =>
                {
                    var sizes = new List<string> { "auto" };
                    sizes.AddRange(Screens.All().Select(Screens.Name).Distinct());
                    p.screen = After(sizes, p.screen);
                    Place();
                }),
                Setting("close", "E8BB", "Auto close: " + OnOff(p.autoClose), p.autoClose, () => p.autoClose = !p.autoClose),
                Setting("claude", "E9D9", "Claude usage: " + OnOff(p.claude), p.claude, () => p.claude = !p.claude),
                Setting("github", "E943", "GitHub: " + OnOff(p.github), p.github, () => p.github = !p.github),
                Setting("network", "E701", "Show Wi-Fi: " + OnOff(p.network), p.network, () => p.network = !p.network),
                Setting("accent", "E790", "Accent colour", false, () => p.accent = After(Accents, p.accent)),
                Setting("focus", "E916", "Focus: " + p.focus + " min", false,
                        () => p.focus = After(new[] { 15, 25, 45, 60 }, p.focus)),
                C("set-folder", "E838", "Settings folder", () => Actions.Open(Settings.Folder, "")) };
        }

        static void ApplyAccent()
        {
            try { Accent = Hex(Settings.Prefs.accent); }
            catch (Exception) { Accent = Hex("ff5a36"); }
        }

        void Hit(float x, float y, float w, float h, Action act)
        {
            hits.Add(new KeyValuePair<RectangleF, Action>(new RectangleF(x, y, w, h), act));
        }

        // Flash the pressed key, then run it.
        void Press(string id, Action act)
        {
            pressed = id;
            var release = new System.Windows.Forms.Timer { Interval = 180 };
            release.Tick += delegate { release.Dispose(); pressed = null; if (!IsDisposed) Render(); };
            release.Start();
            try { act(); }
            catch (Exception e) { Say("Failed: " + e.Message, 6); }
        }

        void Fire(Choice c)
        {
            if (c.Confirm && !(armed == c.Id && DateTime.Now < armedUntil))
            {
                armed = c.Id;
                armedUntil = DateTime.Now.AddSeconds(4);
                return;
            }
            armed = null;
            Press(c.Id, c.Act);
        }

        void Deck()
        {
            for (int i = 0; i < Tabs.Length; i++)
            {
                var name = Tabs[i];
                int x = 32 + i * 130;
                bool on = name == tab;
                Write(x + 59, 588, name, 15, on ? Fg : Dim, Bold, 0.5f, 0.5f);
                if (on) Box(x + 24, 608, 70, 3, Accent);
                Hit(x, 566, 118, 48, () => { tab = Settings.Prefs.tab = name; armed = null; Settings.SavePrefs(); });
            }
            if (tab == "MIXER") { Mixer(); return; }
            var choices = Choices();
            int tall = choices.Count <= 6 ? 162 : 76; // one row fills the whole deck
            for (int i = 0; i < Math.Min(choices.Count, 12); i++)
            {
                var c = choices[i];
                int x = 32 + i % 6 * 204, y = 622 + i / 6 * 86;
                bool waiting = armed == c.Id && DateTime.Now < armedUntil, down = pressed == c.Id;
                var fill = down ? Fg : c.Lit || waiting ? Accent : KeyFill;
                var ink = down || c.Lit || waiting ? Bg : Fg;
                Box(x, y, 192, tall, fill, Rule);
                int code;
                if (!int.TryParse(c.Icon, NumberStyles.HexNumber, null, out code)) code = 0xE768;
                Write(x + 96, y + tall / 2 - 11, ((char)code).ToString(), 26, ink, Icons, 0.5f, 0.5f);
                Write(x + 96, y + tall / 2 + 20, waiting ? "Tap again" : Clip(c.Label, 20), 14, ink, Text_, 0.5f, 0.5f);
                Hit(x, y, 192, tall, () => Fire(c));
            }
        }

        void MixKey(string id, int x, int y, int w, int h, string label, int size, Action act, Color? fill = null)
        {
            bool down = pressed == id;
            Box(x, y, w, h, down ? Fg : fill ?? KeyFill, Rule);
            Write(x + w / 2, y + h / 2, label, size, down ? Bg : Fg, Text_, 0.5f, 0.5f);
            Hit(x, y, w, h, () => Press(id, act));
        }

        // One column for master, then one per app: tap the level to mute, - and + to change.
        void Mixer()
        {
            Channel master;
            List<Channel> apps;
            try
            {
                master = Audio.Master(0, false);
                apps = Audio.Sessions(null, 0, false);
            }
            catch (Exception) { Write(640, 700, "No audio device", 18, Dim, Text_, 0.5f, 0.5f); return; }
            int pages = Math.Max((apps.Count + 4) / 5, 1); // master stays on every page
            page %= pages;
            if (pages > 1)
                MixKey("more", 1092, 570, 156, 40, "More  " + (page + 1) + "/" + pages + "  ›", 15, () => page++);
            var shown = new List<Channel> { master };
            shown.AddRange(apps.Skip(page * 5).Take(5));
            for (int i = 0; i < shown.Count; i++)
            {
                var ch = shown[i];
                var target = i == 0 ? null : ch.Name;
                Action<int, bool> adjust = (step, toggle) =>
                {
                    if (target == null) Audio.Master(step, toggle);
                    else Audio.Sessions(target, step, toggle);
                };
                int x = 32 + i * 204;
                MixKey("m" + i, x, 622, 192, 92, "", 14, () => adjust(0, true), ch.Muted ? Accent : KeyFill);
                var ink = ch.Muted ? Bg : Fg;
                Write(x + 96, 640, Clip(ch.Name, 20), 14, ch.Playing || ch.Muted ? ink : Dim, Text_, 0.5f);
                Write(x + 96, 662, ch.Muted ? "Muted" : ch.Level + "%", 34, ink, Light, 0.5f);
                Bar(x, 714, 192, ch.Level, ch.Muted ? Accent : Fg);
                MixKey("down" + i, x, 724, 94, 64, "−", 30, () => adjust(-10, false));
                MixKey("up" + i, x + 98, 724, 94, 64, "+", 30, () => adjust(10, false));
            }
        }

        // ---- actions that live in the window
        void Say(string message, int seconds)
        {
            toast = message;
            toastUntil = DateTime.Now.AddSeconds(seconds);
        }

        void RefreshAll()
        {
            string error;
            config = Settings.Load(out error);
            Data.Refresh();
            Say(error ?? "Refreshing…", 3);
        }

        void SpeedTest()
        {
            Say("Testing speed (uses 10 MB)…", 30);
            var worker = new Thread(() =>
            {
                string result;
                try { result = Actions.SpeedTest(); }
                catch (Exception) { result = "Speed test failed"; }
                try { BeginInvoke((Action)(() => { Say(result, 15); Render(); })); }
                catch (InvalidOperationException) { } // window already closed
            });
            worker.IsBackground = true;
            worker.Start();
        }

        // ---- loop
        // Hide the moment the tab goes, close if it stays gone. False while it is away.
        bool FollowTab()
        {
            if (Screens.Find().HasValue)
            {
                if (missing > 0) { missing = 0; Show(); Place(); Raise(); }
                return true;
            }
            missing++;
            Hide();
            if (missing >= 5) { Close(); Application.ExitThread(); } // about 10 seconds
            return false;
        }

        void Tick()
        {
            ticks++;
            if (auto && Settings.Prefs.autoClose && ticks % 2 == 0 && !FollowTab()) return;
            traffic.Sample();
            if (ticks % 2 == 0)
            {
                long idle, kernel, user;
                Native.GetSystemTimes(out idle, out kernel, out user); // kernel time includes idle
                long total = kernel + user;
                if (busyTotal > 0 && total > busyTotal) cpu = 100.0 * (1 - (idle - idleTime) / (double)(total - busyTotal));
                idleTime = idle;
                busyTotal = total;
            }
            if (ticks % 5 == 0) muted = Audio.Mic(false);
            if (focusEnd.HasValue && DateTime.Now >= focusEnd.Value)
            {
                focusEnd = null;
                Say("Focus done. Take a break.", 60);
                System.Media.SystemSounds.Asterisk.Play();
            }
            if (ticks % 10 == 0 && Screens.Find() != screen) Place(); // tab connected, gone or resized
            else Render();
        }
    }
}
