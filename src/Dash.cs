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
    partial class Dash : Form, ICanvas
    {
        const int W = 1280, H = 800;
        static readonly Color Bg = Hex("000000"), Fg = Hex("f2f2f2"), Dim = Hex("8a8a8a"), Faint = Hex("505050"),
            Rule = Hex("242424"), KeyFill = Hex("101010");
        static Color Accent = Hex("ff5a36");
        const string Light = "Segoe UI Light", Text_ = "Segoe UI", Bold = "Segoe UI Semibold", Icons = "Segoe MDL2 Assets";
        static readonly string[] Tabs = { "MEDIA", "MIXER", "APPS", "SYSTEM", "TOOLS", "MACROS", "SETTINGS", "CALENDAR", "ALERTS" };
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
        string tab, armed, toast = "";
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
            frames.Tick += delegate { Frame(); };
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
            frames.Stop();
            ScreensOn();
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
                if (op.Area.IntersectsWith(clip)) PaintOp(g, op);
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
        RectangleF clip;
        public void Clip(RectangleF area) { clip = area; }

        void Add(string key, RectangleF bounds, Action<Graphics> paint, string content = null)
        {
            var area = clip;
            if (!area.IsEmpty)
            {
                if (!bounds.IntersectsWith(area)) return;
                bounds.Intersect(area);
                var inner = paint;
                paint = g =>
                {
                    var state = g.Save();
                    g.SetClip(area, CombineMode.Intersect);
                    inner(g);
                    g.Restore(state);
                };
                key += area.ToString();
                if (content != null) content += area.ToString();
            }
            next.Add(new Op { Key = key, Bounds = bounds, Paint = paint, Content = content, Button = lighting });
        }

        public void Box(float x, float y, float w, float h, Color fill, Color? outline = null)
        {
            var r = new RectangleF(x, y, w, h);
            Add("box" + r + fill.ToArgb() + outline + lighting, RectangleF.Inflate(r, 2, 2), g =>
            {
                var at = Moving && glow > 0 ? RectangleF.Inflate(r, -5 * glow, -5 * glow) : r; // a pressed key sinks
                using (var b = new SolidBrush(Faded(Mix(fill, Fg, glow)))) g.FillRectangle(b, at);
                if (outline.HasValue)
                    using (var p = new Pen(Faded(outline.Value))) g.DrawRectangle(p, at.X, at.Y, at.Width, at.Height);
            });
        }

        public void Write(float x, float y, string value, int size, Color color, string family = Text_,
                   float ax = 0, float ay = 0)
        {
            if (string.IsNullOrEmpty(value)) return;
            Font font;
            if (!fonts.TryGetValue(family + size, out font))
                fonts[family + size] = font = new Font(family, size, FontStyle.Regular, GraphicsUnit.Pixel);
            var area = measure.MeasureString(value, font, PointF.Empty, StringFormat.GenericTypographic);
            var at = new PointF(x - area.Width * ax, y - area.Height * ay);
            var content = "text" + at + value + size + family;
            Add(content + color.ToArgb() + lighting,
                RectangleF.Inflate(new RectangleF(at, area), 8, 4), g =>
                {
                    using (var b = new SolidBrush(Faded(glow > 0.45f ? Bg : color)))
                        g.DrawString(value, font, b, at, StringFormat.GenericTypographic);
                }, content);
        }

        void Bar(float x, float y, float w, double percent, Color color)
        {
            Box(x, y, w, 3, Rule);
            Box(x, y, (float)(w * Math.Min(Math.Max(percent, 0), 100) / 100), 3, color);
        }

        void Render(bool newSample = false)
        {
            next = new List<Op>();
            lighting = null;
            hits = new List<KeyValuePair<RectangleF, Action>>();
            clip = RectangleF.Empty;
            if (tab == "CALENDAR" && asking == Asking.Nothing) CalendarView(); // takes the whole upper screen
            else if (tab == "ALERTS" && asking == Asking.Nothing) NotificationsView();
            else
            {
                Skins.Draw(this, Collect(), newSample);
                if (asking == Asking.Nothing) PanelTaps();
            }
            Deck();

            Animate(ops, next);

            // repaint only what appeared, disappeared or changed
            var before = new HashSet<string>(ops.Select(o => o.Key));
            var after = new HashSet<string>(next.Select(o => o.Key));
            var dirty = ops.Where(o => !after.Contains(o.Key)).Concat(next.Where(o => !before.Contains(o.Key))).ToList();
            ops = next;
            foreach (var op in dirty) Repaint(op.Area);
            frames.Start(); // stops itself when nothing is moving
        }

        void PanelTaps()
        {
            foreach (var panel in Skins.Tappable)
            {
                var skin = panel;
                Hit(skin.Box.X, skin.Box.Y, skin.Box.Width, skin.Box.Height, () =>
                    Say(Skins.Tap(skin) ? "Refreshing " + skin.Name + "…" : "Just refreshed", 2));
            }
        }

        // ---- what skins can show
        static string Clip(string s, int n) { return s.Length <= n ? s : s.Substring(0, n - 1) + "…"; }

        public Color Colour(string name, Color fallback)
        {
            switch (name)
            {
                case "fg": return Fg;
                case "dim": return Dim;
                case "faint": return Faint;
                case "rule": return Rule;
                case "accent": return Accent;
                case "bg": return Bg;
            }
            try { return ColorTranslator.FromHtml(name); }
            catch (Exception) { return fallback; }
        }

        Values Collect()
        {
            var v = new Values();
            var s = v.Single;
            var p = Settings.Prefs;
            s["now"] = DateTime.Now;

            bool focusing = false;
            var message = DateTime.Now < toastUntil ? toast : "";
            if (message == "" && focusEnd.HasValue)
            {
                int left = Math.Max((int)(focusEnd.Value - DateTime.Now).TotalSeconds, 0);
                message = string.Format("Focus  {0:00}:{1:00}", left / 60, left % 60);
                focusing = true;
            }
            s["message"] = message;
            s["message.focus"] = focusing;

            var link = Data.Link;
            s["net.label"] = link == "online" ? "ONLINE" : link == "portal" ? "WI-FI LOGIN NEEDED"
                           : link == "offline" ? "OFFLINE" : "CHECKING";
            s["net.alert"] = link == "portal" || link == "offline";
            s["ssid"] = p.network ? Data.Ssid ?? "Wired / unknown" : "Network";
            s["signal"] = Data.Signal;
            s["ip"] = p.network ? traffic.Ip : null;
            s["net.down"] = traffic.Down;
            s["net.up"] = traffic.Up;
            s["net.today"] = traffic.Total;
            double[] pings;
            lock (Data.Pings) pings = Data.Pings.ToArray();
            double ms = pings.Length > 0 ? pings[pings.Length - 1] : -1;
            s["ping"] = ms < 0 ? null : (object)ms;
            s["ping.failed"] = pings.Length > 0 && ms < 0;
            s["ping.loss"] = pings.Length > 0 ? pings.Count(x => x < 0) * 100.0 / pings.Length : 0;
            v.Series["ping.history"] = pings;

            s["cpu"] = cpu;
            s["uptime"] = Native.GetTickCount64() / 1000.0;
            var system = Data.System;
            if (system != null)
            {
                s["mem.used"] = system.UsedGb;
                s["mem.total"] = system.TotalGb;
                s["mem.percent"] = system.MemPercent;
                s["disk.summary"] = string.Join("    ", system.Disks.Take(3)
                    .Select(x => x.Name + " " + x.FreeGb.ToString("0") + " GB free"));
                s["disk.full"] = system.Disks.Any(x => x.Percent >= 92);
                v.Lists["disks"] = system.Disks.Select(x => new Dict { { "name", x.Name }, { "free", x.FreeGb },
                                                                       { "percent", x.Percent } }).ToList();
            }
            var power = SystemInformation.PowerStatus;
            if ((power.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0)
            {
                double pct = Math.Round(power.BatteryLifePercent * 100);
                bool plugged = power.PowerLineStatus == PowerLineStatus.Online;
                int remaining = power.BatteryLifeRemaining;
                s["battery.present"] = true;
                s["battery.percent"] = pct;
                s["battery.low"] = !plugged && pct <= 20;
                s["battery.state"] = plugged ? "charging" : remaining > 0
                    ? remaining / 3600 + "h " + (remaining / 60 % 60).ToString("00") + "m left" : "on battery";
            }

            var apps = Data.Apps;
            if (apps != null)
                v.Lists["apps"] = apps.Select(a => new Dict { { "name", a.Key }, { "memory", a.Value } }).ToList();

            Usage(v);
            GitHubValues(v);

            var deadlines = Data.Deadlines ?? new List<Deadline>();
            s["deadlines.any"] = deadlines.Count > 0;
            v.Lists["deadlines"] = deadlines.Select(x => new Dict { { "days", x.Left },
                { "due", x.Left == 0 ? "today" : x.Left + "d" }, { "what", x.What }, { "urgent", x.Left <= 3 } }).ToList();
            CalendarValues(v);
            NotificationValues(v);
            return v;
        }

        static Dict Entry(Dict body, string key) { return Json.Get(body, key) as Dict; }

        static void Usage(Values v)
        {
            var s = v.Single;
            s["claude.on"] = Settings.Prefs.claude;
            if (!Settings.Prefs.claude) return;
            var c = Data.Claude;
            var error = Data.ClaudeError;
            var body = c == null ? null : c.Body;
            var extra = "";
            foreach (var key in new[] { new[] { "five_hour", "5h" }, new[] { "seven_day", "week" },
                                        new[] { "seven_day_opus", "opus" }, new[] { "seven_day_sonnet", "sonnet" } })
            {
                var entry = Entry(body, key[0]);
                var used = Json.Get(entry, "utilization");
                if (used == null) continue;
                s["claude." + key[1]] = Convert.ToDouble(used);
                var reset = Json.Get(entry, "resets_at") as string;
                if (reset != null)
                    s["claude." + key[1] + ".reset"] =
                        (DateTimeOffset.Parse(reset, CultureInfo.InvariantCulture) - DateTimeOffset.UtcNow).TotalSeconds;
                if (key[1] == "opus" || key[1] == "sonnet")
                    extra += CultureInfo.InvariantCulture.TextInfo.ToTitleCase(key[1]) + " week "
                           + Convert.ToDouble(used).ToString("0") + "%   ";
            }
            s["claude.extra"] = extra;
            s["claude.error"] = error != null;
            if (error != null)
                s["claude.status"] = error == "expired" ? "Sign-in expired: open Claude Code once"
                    : error.EndsWith("NotFoundException") ? "Sign in to Claude Code first" : "Can't refresh (" + error + ")";
            else if (c != null)
            {
                int minutes = (int)(DateTime.UtcNow - c.At).TotalMinutes;
                s["claude.plan"] = c.Plan;
                s["claude.status"] = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(c.Plan) + " plan · " + minutes + "m ago";
            }
            else s["claude.status"] = "Loading…";
        }

        static void GitHubValues(Values v)
        {
            var s = v.Single;
            s["github.on"] = Settings.Prefs.github;
            if (!Settings.Prefs.github) return;
            var g = Data.Hub;
            var error = Data.GitHubError;
            s["github.error"] = error != null;
            s["github.status"] = error == "Win32Exception" ? "Needs the GitHub CLI (gh)"
                : error != null ? "Can't refresh (" + error + ")" : g == null ? "Loading…" : "";
            if (g == null) return;
            s["github.ready"] = true;
            s["github.unread"] = g.Notes.Length;
            s["github.prs"] = g.Mine.Length;
            s["github.review"] = g.Review.Length;
            Func<object, string, string, string> read = (o, a, b) => Json.Text(Json.Get(o as Dict, a) as Dict, b, "");
            v.Lists["github"] = g.Review.Select(o => "review: " + Json.Text(o as Dict, "title", ""))
                .Concat(g.Notes.Select(o => read(o, "repository", "name") + ": " + read(o, "subject", "title")))
                .Concat(g.Mine.Select(o => read(o, "repository", "name") + ": " + Json.Text(o as Dict, "title", "")))
                .DefaultIfEmpty("All clear.").Take(20).Select(text => new Dict { { "text", text } }).ToList();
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
                    C("off", "E7E8", "Screens off", ScreensOff),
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
                    C("motion", "E945", "Animations: " + OnOff(Settings.Prefs.animate),
                      () => { Settings.Prefs.animate = !Settings.Prefs.animate; Settings.SavePrefs(); }, Settings.Prefs.animate),
                    C("window", "E740", "Window / Full", () => { full = Settings.Prefs.full = !full; Settings.SavePrefs(); Place(); }),
                    C("quit", "E8BB", "Quit", Close, false, true) };
            if (tab == "SETTINGS") return SettingChoices();
            if (tab == "CALENDAR") return CalendarChoices();
            if (tab == "ALERTS") return NotificationChoices();
            var group = tab.ToLowerInvariant();
            return config[group].Select((b, i) => C(group + i, b.icon ?? "E768", b.label, () => Say(Actions.Run(b), 3))).ToList();
        }

        static string OnOff(bool value) { return value ? "on" : "off"; }

        // Flip a preference, save it straight away and refresh what depends on it.
        Choice Setting(string id, string icon, string label, bool lit, Action change)
        {
            return C("set-" + id, icon, label, () =>
            {
                bool claude = Settings.Prefs.claude;
                change();
                Settings.SavePrefs();
                ApplyAccent();
                Data.Refresh();
                if (claude != Settings.Prefs.claude) Data.Refresh("claude"); // fill or clear the panel now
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
            var tiles = new List<Choice> {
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
                Setting("updates", "E895", "Update check: " + OnOff(p.updates), p.updates, () =>
                {
                    p.updates = !p.updates;
                    if (p.updates) Updates.CheckInBackground();
                }),
                Setting("claude", "E9D9", "Claude usage: " + OnOff(p.claude), p.claude, () => p.claude = !p.claude),
                Setting("github", "E943", "GitHub: " + OnOff(p.github), p.github, () => p.github = !p.github),
                Setting("network", "E701", "Show Wi-Fi: " + OnOff(p.network), p.network, () => p.network = !p.network),
                Setting("accent", "E790", "Accent colour", false, () => p.accent = After(Accents, p.accent)),
                Setting("focus", "E916", "Focus: " + p.focus + " min", false,
                        () => p.focus = After(new[] { 15, 25, 45, 60 }, p.focus)),
                C("set-layout", "E70F", "Edit layout", () => Actions.Open("notepad.exe", "\"" + Skins.Layout + "\"")),
                C("set-reset", "E72C", "Reset skins", () => { Skins.Reset(); Skins.Reload(true); Say("Old skins moved to a backup folder", 6); },
                  false, true),
                C("set-pin", "E72E", Pin.IsSet ? "Change PIN" : "Set PIN", ChangePin),
                C("set-folder", "E838", "Open folder", () => Actions.Open(Settings.Folder, "")) };
            if (OxideInstalled())
                tiles.Insert(3, Setting("oxide", "E8D6", "Oxide: " + p.oxide, p.oxide != "off",
                                        () => p.oxide = After(new[] { "notify", "close", "off" }, p.oxide)));
            // an update waiting to be installed goes first, where it will be seen
            var release = Updates.Found;
            if (release != null) tiles.Insert(0, C("set-install", "E896", "Update to " + release.version, InstallUpdate, true, true));
            return tiles;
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

        // Flash the pressed key (see Motion.cs), then run it.
        void Press(string id, Action act)
        {
            pressed = id;
            pressedAt = clock.ElapsedMilliseconds;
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
            if (asking != Asking.Nothing) { Pad(); return; }
            for (int i = 0; i < Tabs.Length; i++)
            {
                var name = Tabs[i];
                int x = 32 + i * 116;
                bool on = name == tab;
                Write(x + 52, 588, name, 15, on ? Fg : Dim, Bold, 0.5f, 0.5f);
                if (on) Underline(x + 17, 608, 70);
                Hit(x, 566, 104, 48, () => { tab = Settings.Prefs.tab = name; armed = null; Settings.SavePrefs(); });
            }
            if (tab == "MIXER") { Mixer(); return; }
            var choices = Choices();
            bool paged = choices.Count > 12;
            if (paged) // eleven to a page, plus a key for the next one
            {
                int sheets = (choices.Count + 10) / 11, at = page % sheets;
                choices = choices.Skip(at * 11).Take(11).ToList();
                choices.Add(C("next-page", "E712", "More  " + (at + 1) + "/" + sheets, () => page = at + 1));
            }
            int tall = !paged && choices.Count <= 6 ? 162 : 76; // one row fills the whole deck, pages keep one size
            for (int i = 0; i < Math.Min(choices.Count, 12); i++)
            {
                var c = choices[i];
                int x = 32 + i % 6 * 204, y = 622 + i / 6 * 86;
                bool waiting = armed == c.Id && DateTime.Now < armedUntil;
                var fill = c.Lit || waiting ? Accent : KeyFill;
                var ink = c.Lit || waiting ? Bg : Fg;
                lighting = c.Id;
                Box(x, y, 192, tall, fill, Rule);
                int code;
                if (!int.TryParse(c.Icon, NumberStyles.HexNumber, null, out code)) code = 0xE768;
                Write(x + 96, y + tall / 2 - 11, ((char)code).ToString(), 26, ink, Icons, 0.5f, 0.5f);
                Write(x + 96, y + tall / 2 + 20, waiting ? "Tap again" : Clip(c.Label, 20), 14, ink, Text_, 0.5f, 0.5f);
                Hit(x, y, 192, tall, () => Fire(c));
                lighting = null;
            }
        }

        void MixKey(string id, int x, int y, int w, int h, string label, int size, Action act, Color? fill = null)
        {
            lighting = id;
            Box(x, y, w, h, fill ?? KeyFill, Rule);
            Write(x + w / 2, y + h / 2, label, size, Fg, Text_, 0.5f, 0.5f);
            lighting = null;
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
            Skins.Reload(true);
            Skins.RefreshMeasures();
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

        bool updateSaid, installing;

        void InstallUpdate()
        {
            if (installing) return;
            installing = true;
            Say("Downloading the update…", 30);
            new Thread(() =>
            {
                string error = null;
                try { Updates.Install(auto); }
                catch (Exception e) { error = e.Message; }
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        installing = false;
                        if (error == null) { Close(); Application.ExitThread(); }
                        else { Say("Update failed: " + error, 10); Render(); }
                    }));
                }
                catch (InvalidOperationException) { } // the window closed meanwhile
            }) { IsBackground = true }.Start();
        }

        void Tick()
        {
            ticks++;
            if (!updateSaid && Updates.Found != null)
            {
                updateSaid = true;
                Say("TabDash " + Updates.Found.version + " is out. Install it from SETTINGS", 10);
            }
            GuardBlackout();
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
            Skins.Pump();
            if (ticks % 2 == 0) Skins.Reload(false); // pick up edited skins
            if (ticks % 10 == 0 && Screens.Find() != screen) Place(); // tab connected, gone or resized
            Render(true);
        }
    }
}
