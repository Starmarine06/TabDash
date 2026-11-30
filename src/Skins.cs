// The skin engine: layout.json places skins, each skins\<name>\skin.json describes what to draw.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Dict = System.Collections.Generic.Dictionary<string, object>;

namespace TabDash
{
    // Reads values out of the loosely typed dictionaries that JSON turns into.
    static class Json
    {
        public static object Get(Dict d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        public static string Text(Dict d, string key, string fallback = null)
        {
            var v = Get(d, key);
            return v == null ? fallback : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static double Number(Dict d, string key, double fallback)
        {
            double n;
            return Values.TryNumber(Get(d, key), out n) ? n : fallback;
        }

        public static List<Dict> Objects(Dict d, string key)
        {
            var list = Get(d, key) as IEnumerable;
            return list == null ? new List<Dict>() : list.OfType<Dict>().ToList();
        }

        public static Dict Read(string path)
        {
            var root = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path)) as Dict;
            if (root == null) throw new InvalidDataException("expected a { } object");
            return root;
        }
    }

    // Everything a skin can show, and how {name:format} is filled in.
    class Values
    {
        static readonly Regex Token = new Regex(@"\{([A-Za-z0-9_.\-]+)(?::([^{}]*))?\}");
        public readonly Dict Single = new Dict();
        public readonly Dictionary<string, List<Dict>> Lists = new Dictionary<string, List<Dict>>();
        public readonly Dictionary<string, double[]> Series = new Dictionary<string, double[]>();
        Values parent;

        public Values() { }
        Values(Values parent) { this.parent = parent; }

        // A narrower scope: a skin's own measures, or one row of a list.
        public Values With(Dict own)
        {
            var child = new Values(this);
            if (own != null) foreach (var pair in own) child.Single[pair.Key] = pair.Value;
            return child;
        }

        public object Find(string name)
        {
            object v;
            if (Single.TryGetValue(name, out v)) return v;
            return parent == null ? null : parent.Find(name);
        }

        public List<Dict> FindList(string name)
        {
            List<Dict> v;
            if (name != null && Lists.TryGetValue(name, out v)) return v;
            return parent == null ? new List<Dict>() : parent.FindList(name);
        }

        public double[] FindSeries(string name)
        {
            double[] v;
            if (name != null && Series.TryGetValue(name, out v)) return v;
            return parent == null ? null : parent.FindSeries(name);
        }

        public bool True(string name)
        {
            var v = Find(name);
            if (v == null) return false;
            if (v is bool) return (bool)v;
            double n;
            if (TryNumber(v, out n)) return n != 0;
            return Convert.ToString(v).Length > 0;
        }

        public static bool TryNumber(object v, out double number)
        {
            number = 0;
            if (v == null || v is bool || v is DateTime) return false;
            return double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture).Trim().TrimEnd('%'),
                                   NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }

        // Fills a template. Null when any value it needs is not available.
        public string Fill(string template)
        {
            if (template == null) return null;
            bool missing = false;
            var result = Token.Replace(template, m =>
            {
                var v = Find(m.Groups[1].Value);
                if (v == null) { missing = true; return ""; }
                return Format(v, m.Groups[2].Value);
            });
            return missing ? null : result;
        }

        public double? FillNumber(string template)
        {
            double n;
            return TryNumber(Fill(template), out n) ? n : (double?)null;
        }

        static string Format(object v, string format)
        {
            var culture = CultureInfo.InvariantCulture;
            double n;
            if (format == "speed" && TryNumber(v, out n))
                return n >= 1048576 ? (n / 1048576).ToString("0.0", culture) + " MB/s" : (n / 1024).ToString("0", culture) + " KB/s";
            if (format == "bytes" && TryNumber(v, out n))
                return n >= 1073741824 ? (n / 1073741824).ToString("0.00", culture) + " GB" : (n / 1048576).ToString("0", culture) + " MB";
            if (format == "span" && TryNumber(v, out n))
            {
                long m = (long)(Math.Max(n, 0) / 60), d = m / 1440, h = m / 60 % 24;
                m %= 60;
                return d > 0 ? d + "d " + h + "h" : h > 0 ? h + "h " + m.ToString("00") + "m" : m + "m";
            }
            if (format.Length == 0) return Convert.ToString(v, culture);
            try
            {
                if (v is string && TryNumber(v, out n)) return n.ToString(format, culture);
                var formattable = v as IFormattable;
                return formattable != null ? formattable.ToString(format, culture) : Convert.ToString(v, culture);
            }
            catch (FormatException) { return Convert.ToString(v, culture); }
        }
    }

    // A skin's own data source: a command, a web address or a file.
    class Measure
    {
        public string Name, Type, Run, Args, Url, FilePath, JsonPath, Pattern, Folder;
        public int Every;
        DateTime due = DateTime.MinValue;
        int busy;
        public volatile string Error;
        volatile object value;
        volatile List<Dict> rows;

        public object Value { get { return value; } }
        public List<Dict> Rows { get { return rows; } }

        public void Due() { due = DateTime.MinValue; }

        public void Pump()
        {
            if (DateTime.UtcNow < due || Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            due = DateTime.UtcNow.AddSeconds(Every);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Take(Read()); Error = null; }
                catch (Exception e) { Error = e.Message; }
                finally { Interlocked.Exchange(ref busy, 0); }
            });
        }

        static string Expand(string s) { return Environment.ExpandEnvironmentVariables(s ?? ""); }

        string Read()
        {
            if (Type == "file")
                return File.ReadAllText(Path.Combine(Folder, Expand(FilePath)));
            if (Type == "web")
            {
                var request = (HttpWebRequest)WebRequest.Create(Url);
                request.UserAgent = "tabdash/1.1";
                request.Timeout = request.ReadWriteTimeout = 15000;
                using (var response = request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                {
                    var buffer = new char[262144]; // enough for any panel, never a whole download
                    int got = reader.ReadBlock(buffer, 0, buffer.Length);
                    return new string(buffer, 0, got);
                }
            }
            if (Type != "command") throw new InvalidDataException("unknown measure type '" + Type + "'");
            var info = new ProcessStartInfo(Expand(Run), Expand(Args));
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            info.WorkingDirectory = Folder;
            using (var p = Process.Start(info))
            {
                var output = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { p.Kill(); throw new TimeoutException("command took over 20 s"); }
                return output.Result;
            }
        }

        // Turns the raw text into a single value plus rows for lists.
        void Take(string text)
        {
            object result = text.Trim();
            if (!string.IsNullOrEmpty(JsonPath))
            {
                result = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text);
                foreach (Match step in Regex.Matches(JsonPath, @"[^.\[\]]+"))
                {
                    var array = result as object[];
                    int index;
                    if (array != null)
                        result = int.TryParse(step.Value, out index) && index >= 0 && index < array.Length ? array[index] : null;
                    else
                        result = Json.Get(result as Dict, step.Value);
                }
            }
            else if (!string.IsNullOrEmpty(Pattern))
            {
                var match = Regex.Match(text, Pattern, RegexOptions.Multiline, TimeSpan.FromSeconds(1));
                result = match.Success ? match.Groups[match.Groups.Count > 1 ? 1 : 0].Value.Trim() : null;
            }

            var items = result as object[];
            if (items != null)
            {
                rows = items.Take(50).Select(o => o as Dict ?? new Dict { { "value", o } }).ToList();
                value = items.Length;
                return;
            }
            var s = result as string;
            rows = s == null ? new List<Dict>()
                : s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(50)
                   .Select(l => new Dict { { "line", l } }).ToList();
            value = s != null && s.Length == 0 ? null : result;
        }
    }

    class Skin
    {
        public string Name, Error;
        public RectangleF Box;
        public string[] Feeds = new string[0]; // built-in data this panel shows
        public int? Every;                     // pace for those feeds; 0 means only on a tap
        public bool Tappable;
        public List<Dict> Items = new List<Dict>();
        public List<Measure> Measures = new List<Measure>();
    }

    // What the dashboard offers a skin to draw with.
    interface ICanvas
    {
        void Clip(RectangleF area);
        void Box(float x, float y, float w, float h, Color fill, Color? outline = null);
        void Write(float x, float y, string value, int size, Color color, string family, float ax = 0, float ay = 0);
        Color Colour(string name, Color fallback);
    }

    static class Skins
    {
        public static readonly string Folder = Path.Combine(Settings.Folder, "skins");
        public static readonly string Layout = Path.Combine(Settings.Folder, "layout.json");

        static List<Skin> loaded = new List<Skin>();
        static List<float[]> lines = new List<float[]>();
        static readonly Dictionary<string, List<double>> history = new Dictionary<string, List<double>>();
        static string stamp, layoutError;

        // Writes any default file that is missing. Existing files are never overwritten.
        public static void WriteDefaults()
        {
            var assembly = Assembly.GetExecutingAssembly();
            bool firstRun = !Directory.Exists(Folder);
            foreach (var name in assembly.GetManifestResourceNames())
            {
                string target;
                if (name == "layout.json") target = Layout;
                else if (name.StartsWith("skin."))
                {
                    if (!firstRun) continue; // a skin you deleted stays deleted
                    target = Path.Combine(Folder, name.Substring(5, name.Length - 10), "skin.json");
                }
                else continue;
                if (File.Exists(target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using (var from = assembly.GetManifestResourceStream(name))
                using (var to = File.Create(target))
                    from.CopyTo(to);
            }
        }

        // Adds default skins introduced after someone's first run, without touching their own edits.
        public static void Upgrade()
        {
            if (Settings.Prefs.layout >= 2) return;
            // the calendar took the deadlines panel's place (deadlines show up inside it)
            if (Settings.Prefs.layout < 1) Swap("deadlines", "calendar", Layout + ".bak");
            // notifications took the GitHub panel's place
            Swap("github", "notifications", Layout + ".v1.bak");
            Settings.Prefs.layout = 2;
            Settings.SavePrefs();
        }

        // Writes the new skin if it is missing, then gives it the old one's place in the layout.
        static void Swap(string old, string added, string backup)
        {
            var target = Path.Combine(Folder, added, "skin.json");
            if (!File.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream("skin." + added + ".json"))
                using (var to = File.Create(target))
                    from.CopyTo(to);
            }
            var layout = File.ReadAllText(Layout);
            if (layout.Contains("\"" + old + "\"") && !layout.Contains("\"" + added + "\""))
            {
                File.Copy(Layout, backup, true);
                File.WriteAllText(Layout, layout.Replace("\"" + old + "\"", "\"" + added + "\""));
            }
        }

        // Moves the current skins and layout aside, then writes fresh ones.
        public static string Reset()
        {
            var backup = Path.Combine(Settings.Folder, "backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(backup);
            if (Directory.Exists(Folder)) Directory.Move(Folder, Path.Combine(backup, "skins"));
            if (File.Exists(Layout)) File.Move(Layout, Path.Combine(backup, "layout.json"));
            WriteDefaults();
            stamp = null;
            return backup;
        }

        // Changes whenever a file that matters is edited, added or removed.
        static string Stamp()
        {
            var files = new List<string> { Layout };
            if (Directory.Exists(Folder))
                files.AddRange(Directory.GetDirectories(Folder).Select(d => Path.Combine(d, "skin.json")));
            return string.Join("|", files.Where(File.Exists).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks));
        }

        // True when something was (re)loaded.
        public static bool Reload(bool force)
        {
            try
            {
                var now = Stamp();
                if (!force && now == stamp) return false;
                stamp = now;
            }
            catch (IOException) { return false; }
            history.Clear();
            try
            {
                var root = Json.Read(Layout);
                var next = Json.Objects(root, "skins").Select(Load).ToList();
                var drawn = new List<float[]>();
                var raw = Json.Get(root, "lines") as IEnumerable;
                if (raw != null)
                    foreach (var line in raw.OfType<object[]>())
                        if (line.Length == 4) drawn.Add(line.Select(o => Convert.ToSingle(o, CultureInfo.InvariantCulture)).ToArray());
                loaded = next;
                Pace();
                lines = drawn;
                layoutError = null;
            }
            catch (Exception e) { layoutError = "layout.json: " + e.Message; } // keep the last good layout
            return true;
        }

        static Skin Load(Dict place)
        {
            var skin = new Skin { Name = Json.Text(place, "skin", "") };
            skin.Box = new RectangleF((float)Json.Number(place, "x", 0), (float)Json.Number(place, "y", 0),
                                      (float)Json.Number(place, "w", 380), (float)Json.Number(place, "h", 200));
            try
            {
                var folder = Path.Combine(Folder, skin.Name);
                var root = Json.Read(Path.Combine(folder, "skin.json"));
                skin.Items = Json.Objects(root, "items");
                // "data" names the built-in feeds; without it the folder name decides
                var data = Json.Text(root, "data") ?? (skin.Name == "network" ? "link ping wifi" : skin.Name);
                skin.Feeds = data.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
                                 .Where(n => Data.Find(n) != null).ToArray();
                double pace = Json.Number(root, "every", -1);
                skin.Every = pace < 0 ? (int?)null : (int)pace;
                var measures = Json.Get(root, "measures") as Dict;
                if (measures != null)
                    foreach (var pair in measures)
                    {
                        var m = pair.Value as Dict;
                        if (m == null) continue;
                        var type = Json.Text(m, "type", "");
                        skin.Measures.Add(new Measure
                        {
                            Name = pair.Key, Type = type, Folder = folder,
                            Run = Json.Text(m, "run"), Args = Json.Text(m, "args"), Url = Json.Text(m, "url"),
                            FilePath = Json.Text(m, "path"), JsonPath = Json.Text(m, "json"), Pattern = Json.Text(m, "regex"),
                            Every = Seconds(Json.Number(m, "every", 60), type)
                        });
                    }
                skin.Tappable = Json.Text(root, "click", "refresh") == "refresh"
                                && (skin.Feeds.Length > 0 || skin.Measures.Count > 0);
            }
            catch (Exception e) { skin.Error = e.Message; }
            return skin;
        }

        // 0 means once when loaded, then only on a tap.
        static int Seconds(double every, string type)
        {
            return every <= 0 ? int.MaxValue : (int)Math.Max(every, type == "web" ? 10 : 2);
        }

        // Hands each feed the pace its panels ask for; the quickest timed one wins.
        static void Pace()
        {
            foreach (var feed in Data.Sources)
            {
                var asked = loaded.Where(s => s.Every.HasValue && s.Feeds.Contains(feed.Name))
                                  .Select(s => s.Every.Value).ToList();
                var timed = asked.Where(e => e > 0).ToList();
                feed.Chosen = asked.Count == 0 ? (int?)null : timed.Count > 0 ? timed.Min() : 0;
            }
        }

        public static IEnumerable<Skin> Tappable { get { return loaded.Where(s => s.Tappable); } }

        // A tap on a panel: read its data now, unless that just happened.
        public static bool Tap(Skin skin)
        {
            bool read = false;
            foreach (var name in skin.Feeds)
            {
                if ((DateTime.UtcNow - Data.Find(name).LastRun).TotalSeconds < 10) continue;
                Data.Refresh(name);
                read = true;
            }
            foreach (var m in skin.Measures) { m.Due(); read = true; }
            return read;
        }

        public static void Pump()
        {
            foreach (var m in loaded.SelectMany(s => s.Measures)) m.Pump();
        }

        public static void RefreshMeasures()
        {
            foreach (var m in loaded.SelectMany(s => s.Measures)) m.Due();
        }

        // ---- drawing
        public static void Draw(ICanvas canvas, Values globals, bool newSample)
        {
            foreach (var l in lines)
                canvas.Box(l[0], l[1], l[2], l[3], canvas.Colour("rule", Color.Gray));
            int n = 0;
            foreach (var skin in loaded)
            {
                n++;
                canvas.Clip(skin.Box);
                try
                {
                    if (skin.Error != null) { Problem(canvas, skin, skin.Error); continue; }
                    var scope = globals.With(null);
                    foreach (var m in skin.Measures)
                    {
                        scope.Single[m.Name] = m.Value;
                        scope.Single[m.Name + ".error"] = m.Error;
                        scope.Lists[m.Name] = m.Rows ?? new List<Dict>();
                    }
                    for (int i = 0; i < skin.Items.Count; i++)
                        Item(canvas, skin.Items[i], scope, skin.Box.X, skin.Box.Y, n + ":" + i, newSample);
                }
                catch (Exception e) { Problem(canvas, skin, e.Message); }
            }
            canvas.Clip(RectangleF.Empty);
            if (layoutError != null)
                canvas.Write(32, 82, layoutError, 14, canvas.Colour("accent", Color.Red), "Segoe UI");
        }

        static void Problem(ICanvas canvas, Skin skin, string message)
        {
            var text = skin.Name + ": " + message;
            canvas.Write(skin.Box.X, skin.Box.Y + 6, text.Length > 60 ? text.Substring(0, 59) + "…" : text, 13,
                         canvas.Colour("accent", Color.Red), "Segoe UI");
        }

        static string Family(string name)
        {
            switch (name)
            {
                case null: case "regular": return "Segoe UI";
                case "light": return "Segoe UI Light";
                case "semibold": return "Segoe UI Semibold";
                case "icon": return "Segoe MDL2 Assets";
                default: return name; // any installed font
            }
        }

        static bool Alert(Dict item, Values v, double? number)
        {
            var when = Json.Text(item, "alertWhen");
            if (when != null && v.True(when)) return true;
            var source = Json.Text(item, "alertValue");
            if (source != null) number = v.FillNumber(source);
            if (number == null) return false;
            return number >= Json.Number(item, "alertAbove", double.MaxValue)
                || number <= Json.Number(item, "alertBelow", double.MinValue);
        }

        static Color Paint(ICanvas canvas, Dict item, Values v, double? number, string fallback)
        {
            bool alert = Alert(item, v, number);
            var name = alert ? Json.Text(item, "alertColor", "accent") : Json.Text(item, "color", fallback);
            if (!alert && number == 0 && Json.Text(item, "zeroColor") != null) name = Json.Text(item, "zeroColor");
            if (name.StartsWith("{")) name = v.Fill(name) ?? fallback;
            return canvas.Colour(name, Color.White);
        }

        static void Item(ICanvas canvas, Dict item, Values v, float ox, float oy, string id, bool newSample)
        {
            var show = Json.Text(item, "show");
            var hide = Json.Text(item, "hide");
            if (show != null && !v.True(show)) return;
            if (hide != null && v.True(hide)) return;
            float x = ox + (float)Json.Number(item, "x", 0), y = oy + (float)Json.Number(item, "y", 0);
            float w = (float)Json.Number(item, "w", 100), h = (float)Json.Number(item, "h", 3);
            var type = Json.Text(item, "type", "text");
            var template = Json.Text(item, "value");

            if (type == "list")
            {
                var rows = v.FindList(Json.Text(item, "source"));
                int count = Math.Min(rows.Count, (int)Json.Number(item, "rows", 4));
                float step = (float)Json.Number(item, "step", 30);
                var parts = Json.Objects(item, "items");
                for (int r = 0; r < count; r++)
                {
                    var row = v.With(rows[r]);
                    for (int i = 0; i < parts.Count; i++)
                        Item(canvas, parts[i], row, x, y + r * step, id + ":" + r + ":" + i, newSample);
                }
            }
            else if (type == "box")
            {
                canvas.Box(x, y, w, h, Paint(canvas, item, v, null, "rule"));
            }
            else if (type == "bar")
            {
                var number = v.FillNumber(template);
                double max = Json.Number(item, "max", 100);
                var colour = Paint(canvas, item, v, number, "fg");
                canvas.Box(x, y, w, h, canvas.Colour(Json.Text(item, "track", "rule"), Color.Gray));
                if (number.HasValue && max > 0)
                    canvas.Box(x, y, (float)(w * Math.Min(Math.Max(number.Value / max, 0), 1)), h, colour);
            }
            else if (type == "graph")
            {
                int points = (int)Math.Min(Math.Max(Json.Number(item, "points", 60), 2), 300);
                double max = Math.Max(Json.Number(item, "max", 100), 0.0001);
                var samples = v.FindSeries(Json.Text(item, "source"));
                if (samples == null) // no ready-made history: record the value once a second
                {
                    List<double> kept;
                    if (!history.TryGetValue(id, out kept)) history[id] = kept = new List<double>();
                    if (newSample)
                    {
                        kept.Add(v.FillNumber(template) ?? -1);
                        if (kept.Count > points) kept.RemoveRange(0, kept.Count - points);
                    }
                    samples = kept.ToArray();
                }
                float pitch = w / points;
                int first = Math.Max(samples.Length - points, 0);
                for (int i = first; i < samples.Length; i++)
                {
                    double s = samples[i]; // negative means a failed sample: full height, alert colour
                    float height = s < 0 ? h : (float)Math.Min(Math.Max(h * s / max, 2), h);
                    var colour = s < 0 ? canvas.Colour("accent", Color.Red) : Paint(canvas, item, v, s, "faint");
                    canvas.Box(x + (points - (samples.Length - first) + i - first) * pitch, y + h - height,
                               Math.Max(pitch - 2.5f, 1), height, colour);
                }
            }
            else
            {
                var text = v.Fill(template) ?? v.Fill(Json.Text(item, "empty"));
                if (string.IsNullOrEmpty(text)) return;
                int max = (int)Json.Number(item, "max", 200);
                if (max > 1 && text.Length > max) text = text.Substring(0, max - 1) + "…";
                var align = Json.Text(item, "align", "left");
                var colour = Paint(canvas, item, v, v.FillNumber(template), "fg");
                canvas.Write(x, y, text, (int)Math.Min(Math.Max(Json.Number(item, "size", 16), 6), 300), colour,
                             Family(Json.Text(item, "font")), align == "right" ? 1 : align == "center" ? 0.5f : 0,
                             Json.Text(item, "valign") == "middle" ? 0.5f : 0);
            }
        }
    }
}
