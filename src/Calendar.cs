// Calendar: reads private iCal links (Google Calendar's "secret address"), read only.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace TabDash
{
    // One thing in the diary, as it happens on this PC's clock.
    class Occurrence
    {
        public DateTime Start, End;
        public bool AllDay;
        public string Title, Where;

        public bool On(DateTime day) { return Start < day.AddDays(1) && (End > day || Start >= day); }
    }

    class CalendarEvent
    {
        public string Uid = "", Title = "(no title)", Where = "", Rule;
        public DateTime Start;          // wall clock time in Zone
        public TimeSpan Length;
        public bool AllDay, Cancelled;
        public TimeZoneInfo Zone = TimeZoneInfo.Local;
        public DateTime? Replaces;      // UTC instant of the repeat this entry overrides
        public readonly HashSet<DateTime> Skipped = new HashSet<DateTime>();

        public DateTime Instant(DateTime wall)
        {
            if (AllDay) return wall;
            if (Zone.IsInvalidTime(wall)) wall = wall.AddHours(1); // inside a daylight saving gap
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), Zone);
        }
    }

    static class ICal
    {
        [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        static extern int ucal_getWindowsTimeZoneID(string id, int length, StringBuilder result, int capacity, ref int status);

        // Calendar files name zones like "Asia/Kolkata"; Windows has its own names.
        static TimeZoneInfo Zone(string name)
        {
            if (string.IsNullOrEmpty(name)) return TimeZoneInfo.Local;
            try { return TimeZoneInfo.FindSystemTimeZoneById(name); }
            catch (TimeZoneNotFoundException) { }
            try
            {
                var result = new StringBuilder(128);
                int status = 0;
                if (ucal_getWindowsTimeZoneID(name, name.Length, result, result.Capacity, ref status) > 0 && status <= 0)
                    return TimeZoneInfo.FindSystemTimeZoneById(result.ToString());
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (TimeZoneNotFoundException) { }
            return TimeZoneInfo.Local;
        }

        static string Plain(string value)
        {
            return value.Replace("\\n", " ").Replace("\\N", " ").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");
        }

        static bool Time(string value, string parameters, out DateTime time, out bool allDay, out TimeZoneInfo zone)
        {
            allDay = value.Length == 8;
            zone = TimeZoneInfo.Local;
            if (value.EndsWith("Z")) zone = TimeZoneInfo.Utc;
            else
            {
                int at = parameters.IndexOf("TZID=", StringComparison.OrdinalIgnoreCase);
                if (at >= 0) zone = Zone(parameters.Substring(at + 5).Split(';')[0].Trim('"'));
            }
            return DateTime.TryParseExact(value.TrimEnd('Z'), allDay ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss",
                                          CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
        }

        public static List<CalendarEvent> Parse(string text)
        {
            if (!text.Contains("BEGIN:VCALENDAR")) throw new InvalidDataException("not a calendar");
            var lines = text.Replace("\r\n", "\n").Replace("\n ", "").Replace("\n\t", "").Split('\n');
            var events = new List<CalendarEvent>();
            CalendarEvent current = null;
            DateTime end = DateTime.MinValue;
            TimeSpan duration = TimeSpan.Zero;
            var skipped = new List<string[]>();
            string replaces = null, replacesParameters = null;
            int nested = 0; // reminders live inside events and have their own fields
            foreach (var line in lines)
            {
                if (line == "BEGIN:VEVENT")
                {
                    current = new CalendarEvent();
                    end = DateTime.MinValue;
                    duration = TimeSpan.Zero;
                    skipped.Clear();
                    replaces = null;
                    continue;
                }
                if (current == null) continue;
                if (line.StartsWith("BEGIN:")) { nested++; continue; }
                if (line.StartsWith("END:") && nested > 0) { nested--; continue; }
                if (nested > 0) continue;

                if (line == "END:VEVENT")
                {
                    if (current.Start != DateTime.MinValue)
                    {
                        current.Length = end != DateTime.MinValue ? end - current.Start
                            : duration != TimeSpan.Zero ? duration
                            : current.AllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero;
                        foreach (var skip in skipped)
                        {
                            DateTime t; bool d; TimeZoneInfo z;
                            if (Time(skip[0], skip[1], out t, out d, out z)) current.Skipped.Add(Utc(t, d, z));
                        }
                        if (replaces != null)
                        {
                            DateTime t; bool d; TimeZoneInfo z;
                            if (Time(replaces, replacesParameters, out t, out d, out z)) current.Replaces = Utc(t, d, z);
                        }
                        events.Add(current);
                    }
                    current = null;
                    continue;
                }

                // NAME;PARAM=x:value, where quoted parameters may contain colons
                int colon = -1;
                bool quoted = false;
                for (int i = 0; i < line.Length && colon < 0; i++)
                {
                    if (line[i] == '"') quoted = !quoted;
                    else if (line[i] == ':' && !quoted) colon = i;
                }
                if (colon < 0) continue;
                var head = line.Substring(0, colon);
                var value = line.Substring(colon + 1);
                int semi = head.IndexOf(';');
                var name = (semi < 0 ? head : head.Substring(0, semi)).ToUpperInvariant();
                var parameters = semi < 0 ? "" : head.Substring(semi + 1);

                DateTime time; bool allDay; TimeZoneInfo zone;
                switch (name)
                {
                    case "UID": current.Uid = value; break;
                    case "SUMMARY": current.Title = Plain(value); break;
                    case "LOCATION": current.Where = Plain(value); break;
                    case "STATUS": current.Cancelled = value == "CANCELLED"; break;
                    case "RRULE": current.Rule = value; break;
                    case "DTSTART":
                        if (Time(value, parameters, out time, out allDay, out zone))
                        {
                            current.Start = time;
                            current.AllDay = allDay;
                            current.Zone = zone;
                        }
                        break;
                    case "DTEND":
                        if (Time(value, parameters, out time, out allDay, out zone))
                            end = allDay || zone.Id == current.Zone.Id ? time
                                : TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), zone, current.Zone);
                        break;
                    case "DURATION":
                        try { duration = System.Xml.XmlConvert.ToTimeSpan(value); }
                        catch (FormatException) { }
                        break;
                    case "EXDATE":
                        foreach (var one in value.Split(',')) skipped.Add(new[] { one, parameters });
                        break;
                    case "RECURRENCE-ID": replaces = value; replacesParameters = parameters; break;
                }
            }
            return events;
        }

        static DateTime Utc(DateTime wall, bool allDay, TimeZoneInfo zone)
        {
            return new CalendarEvent { AllDay = allDay, Zone = zone }.Instant(wall);
        }

        // Everything that touches [from, to), in local time.
        public static List<Occurrence> Between(List<CalendarEvent> events, DateTime from, DateTime to)
        {
            var overridden = new HashSet<string>(events.Where(e => e.Replaces.HasValue)
                .Select(e => e.Uid + "|" + e.Replaces.Value.Ticks));
            var found = new List<Occurrence>();
            foreach (var e in events)
            {
                if (e.Cancelled) continue;
                var starts = e.Rule == null ? new[] { e.Start } : Repeats(e, to.AddDays(2));
                foreach (var wall in starts)
                {
                    var instant = e.Instant(wall);
                    if (e.Rule != null && (e.Skipped.Contains(instant) || overridden.Contains(e.Uid + "|" + instant.Ticks)))
                        continue;
                    var start = e.AllDay ? wall : instant.ToLocalTime();
                    var finish = start + e.Length;
                    if (start >= to || (finish <= from && start < from)) continue;
                    found.Add(new Occurrence { Start = start, End = finish, AllDay = e.AllDay, Title = e.Title, Where = e.Where });
                }
            }
            return found.OrderBy(o => o.Start).ThenBy(o => !o.AllDay).ThenBy(o => o.Title).ToList();
        }

        static DayOfWeek Day(string code)
        {
            return (DayOfWeek)Array.IndexOf(new[] { "SU", "MO", "TU", "WE", "TH", "FR", "SA" }, code);
        }

        // Wall clock start of every repeat up to `limit`.
        static IEnumerable<DateTime> Repeats(CalendarEvent e, DateTime limit)
        {
            var rule = e.Rule.Split(';').Select(p => p.Split('=')).Where(p => p.Length == 2)
                        .ToDictionary(p => p[0].ToUpperInvariant(), p => p[1].ToUpperInvariant());
            Func<string, string[]> list = key => rule.ContainsKey(key) ? rule[key].Split(',') : new string[0];
            Func<string, int[]> numbers = key => list(key).Select(int.Parse).ToArray();

            string freq = rule.ContainsKey("FREQ") ? rule["FREQ"] : "";
            int interval = rule.ContainsKey("INTERVAL") ? Math.Max(int.Parse(rule["INTERVAL"]), 1) : 1;
            int count = rule.ContainsKey("COUNT") ? int.Parse(rule["COUNT"]) : int.MaxValue;
            DateTime until = DateTime.MaxValue;
            bool untilAllDay; TimeZoneInfo untilZone; DateTime parsed;
            if (rule.ContainsKey("UNTIL") && Time(rule["UNTIL"], "", out parsed, out untilAllDay, out untilZone))
                until = untilAllDay ? parsed.AddDays(1).AddTicks(-1)
                    : untilZone.Id == TimeZoneInfo.Utc.Id ? TimeZoneInfo.ConvertTimeFromUtc(parsed, e.Zone) : parsed;

            var byDay = list("BYDAY");
            var monthDays = numbers("BYMONTHDAY");
            var months = numbers("BYMONTH");
            var positions = numbers("BYSETPOS");
            var first = e.Start;
            var clock = first.TimeOfDay;
            var weekStart = Day(rule.ContainsKey("WKST") ? rule["WKST"] : "MO");
            int made = 0;

            for (int n = 0; n < 20000; n++)
            {
                var days = new List<DateTime>();
                DateTime period;
                if (freq == "DAILY")
                {
                    period = first.Date.AddDays((double)n * interval);
                    if (byDay.Length == 0 || byDay.Any(d => Day(d) == period.DayOfWeek)) days.Add(period);
                }
                else if (freq == "WEEKLY")
                {
                    period = first.Date.AddDays(-(((int)first.DayOfWeek - (int)weekStart + 7) % 7) + 7.0 * n * interval);
                    var wanted = byDay.Length > 0 ? byDay.Select(Day).ToArray() : new[] { first.DayOfWeek };
                    days.AddRange(wanted.Select(d => period.AddDays(((int)d - (int)weekStart + 7) % 7)));
                }
                else if (freq == "MONTHLY")
                {
                    period = new DateTime(first.Year, first.Month, 1).AddMonths(n * interval);
                    days.AddRange(InMonth(period, byDay, monthDays, first.Day));
                }
                else if (freq == "YEARLY")
                {
                    int year = first.Year + n * interval;
                    if (year > 9998) yield break;
                    period = new DateTime(year, 1, 1);
                    foreach (var month in months.Length > 0 ? months : new[] { first.Month })
                        days.AddRange(InMonth(new DateTime(year, month, 1), byDay, monthDays, first.Day));
                }
                else
                {
                    yield return first;
                    yield break;
                }
                if (period > limit) yield break;

                days.Sort();
                if (positions.Length > 0)
                    days = positions.Select(p => p > 0 ? p - 1 : days.Count + p).Where(i => i >= 0 && i < days.Count)
                                    .Select(i => days[i]).OrderBy(d => d).ToList();
                foreach (var day in days)
                {
                    var wall = day + clock;
                    if (wall < first) continue;
                    if (wall > until || made >= count) yield break;
                    made++;
                    yield return wall;
                }
            }
        }

        // BYDAY (optionally "2TU" or "-1FR"), BYMONTHDAY (negative counts from the end) or the start's day.
        static IEnumerable<DateTime> InMonth(DateTime month, string[] byDay, int[] monthDays, int startDay)
        {
            int length = DateTime.DaysInMonth(month.Year, month.Month);
            var all = Enumerable.Range(0, length).Select(i => month.AddDays(i)).ToList();
            if (byDay.Length > 0)
            {
                foreach (var code in byDay)
                {
                    var weekday = Day(code.Substring(code.Length - 2));
                    var matching = all.Where(d => d.DayOfWeek == weekday).ToList();
                    if (code.Length == 2)
                    {
                        foreach (var d in matching.Where(d => monthDays.Length == 0 || monthDays.Contains(d.Day))) yield return d;
                        continue;
                    }
                    int which = int.Parse(code.Substring(0, code.Length - 2));
                    int index = which > 0 ? which - 1 : matching.Count + which;
                    if (index >= 0 && index < matching.Count) yield return matching[index];
                }
                yield break;
            }
            foreach (var number in monthDays.Length > 0 ? monthDays : new[] { startDay })
            {
                int day = number > 0 ? number : length + number + 1;
                if (day >= 1 && day <= length) yield return month.AddDays(day - 1);
            }
        }
    }

    // The saved links, encrypted for this Windows user, and what they currently hold.
    static class Diary
    {
        static volatile List<CalendarEvent> events = new List<CalendarEvent>();
        static volatile int version;
        static readonly Dictionary<string, List<Occurrence>> cache = new Dictionary<string, List<Occurrence>>();
        static int cachedVersion = -1;
        public static DateTime ReadAt;

        // What the last refresh found for each saved link.
        public class LinkInfo { public string Name = "", Error = ""; public int Events; public bool Foreign; }
        static volatile Dictionary<string, LinkInfo> known = new Dictionary<string, LinkInfo>();

        public static int Links { get { return Settings.Prefs.calendars.Count; } }

        // Accepts an https address ending in .ics. Returns a message for the screen.
        public static string Add(string link)
        {
            link = (link ?? "").Trim();
            Uri address;
            if (!Uri.TryCreate(link, UriKind.Absolute, out address) || address.Scheme != Uri.UriSchemeHttps
                || !address.AbsolutePath.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))
                return "Copy the secret iCal address first (it ends in .ics)";
            if (Urls().Contains(link)) return "That calendar is already added";
            var sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(link), null, DataProtectionScope.CurrentUser);
            Settings.Prefs.calendars.Add(Convert.ToBase64String(sealedBytes));
            Settings.SavePrefs();
            return "Calendar added, loading";
        }

        public static void Clear()
        {
            Settings.Prefs.calendars.Clear();
            Settings.SavePrefs();
            events = new List<CalendarEvent>();
            version++;
        }

        public static string RemoveAt(int index)
        {
            var stored = Settings.Prefs.calendars;
            if (index < 0 || index >= stored.Count) return "That calendar is already gone";
            stored.RemoveAt(index);
            Settings.SavePrefs();
            events = new List<CalendarEvent>();
            version++;
            return stored.Count == 0 ? "Calendar removed" : "Calendar removed, " + stored.Count + " left";
        }

        // One entry per saved link, in saved order. Never shows the address itself (it is a secret).
        public static List<LinkInfo> Describe()
        {
            var list = new List<LinkInfo>();
            foreach (var stored in Settings.Prefs.calendars.ToArray())
            {
                string url = null;
                try
                {
                    url = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null,
                                                                          DataProtectionScope.CurrentUser));
                }
                catch (CryptographicException) { }
                LinkInfo info;
                if (url == null) info = new LinkInfo { Name = "Saved by another Windows account", Foreign = true };
                else if (!known.TryGetValue(url, out info))
                {
                    Uri address;
                    info = new LinkInfo { Name = Uri.TryCreate(url, UriKind.Absolute, out address) ? address.Host : "Calendar" };
                }
                list.Add(info);
            }
            return list;
        }

        static List<string> Urls()
        {
            var urls = new List<string>();
            foreach (var stored in Settings.Prefs.calendars.ToArray())
            {
                try
                {
                    urls.Add(Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null,
                                                                             DataProtectionScope.CurrentUser)));
                }
                catch (CryptographicException) { } // saved by another Windows account
            }
            return urls;
        }

        // Runs on a background thread. A failure keeps what was loaded before.
        public static void Read()
        {
            var all = new List<CalendarEvent>();
            var urls = Urls();
            int failed = 0;
            Exception first = null;
            var seen = new Dictionary<string, LinkInfo>();
            for (int i = 0; i < urls.Count; i++)
            {
                var info = new LinkInfo();
                seen[urls[i]] = info;
                // one broken link must not hide the calendars that still work
                try
                {
                    var request = (HttpWebRequest)WebRequest.Create(urls[i]);
                    request.UserAgent = "tabdash/1.3";
                    request.Timeout = request.ReadWriteTimeout = 20000;
                    using (var response = request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        var text = reader.ReadToEnd();
                        var parsed = ICal.Parse(text);
                        foreach (var e in parsed) e.Uid = i + ":" + e.Uid;
                        all.AddRange(parsed);
                        info.Events = parsed.Count;
                        var title = System.Text.RegularExpressions.Regex.Match(text, @"^X-WR-CALNAME:(.+?)\r?$",
                                                                               System.Text.RegularExpressions.RegexOptions.Multiline);
                        info.Name = title.Success ? title.Groups[1].Value.Trim().Replace("\\,", ",").Replace("\\;", ";")
                                                  : new Uri(urls[i]).Host;
                    }
                }
                catch (Exception e)
                {
                    failed++;
                    info.Error = e.Message;
                    try { info.Name = new Uri(urls[i]).Host; } catch (UriFormatException) { info.Name = "Calendar"; }
                    if (first == null) first = e;
                }
            }
            known = seen;
            if (failed < urls.Count || urls.Count == 0)
            {
                events = all;
                ReadAt = DateTime.Now;
                version++;
            }
            if (first != null)
            {
                if (urls.Count == 1) throw first;
                throw new InvalidDataException(failed + " of " + urls.Count + " calendars failed: " + first.Message);
            }
        }

        // Calendar events plus the deadlines file, as all day entries.
        public static List<Occurrence> Between(DateTime from, DateTime to)
        {
            if (cachedVersion != version) { cache.Clear(); cachedVersion = version; }
            var key = from.Ticks + "-" + to.Ticks;
            List<Occurrence> found;
            if (!cache.TryGetValue(key, out found))
            {
                try { found = ICal.Between(events, from, to); }
                catch (Exception) { found = new List<Occurrence>(); } // a rule this reader cannot follow
                if (cache.Count > 20) cache.Clear();
                cache[key] = found;
            }
            var deadlines = (Data.Deadlines ?? new List<Deadline>())
                .Select(d => new Occurrence { Start = DateTime.Today.AddDays(d.Left), End = DateTime.Today.AddDays(d.Left + 1),
                                              AllDay = true, Title = d.What, Where = "deadline" })
                .Where(o => o.Start >= from && o.Start < to);
            return found.Concat(deadlines).OrderBy(o => o.Start).ThenBy(o => !o.AllDay).ToList();
        }

        // Short label for when something happens: Now, 14:00, Tomorrow, Fri 09:00, 12 Dec.
        public static string When(Occurrence o, DateTime now)
        {
            var culture = CultureInfo.InvariantCulture;
            if (!o.AllDay && o.Start <= now && o.End > now) return "Now";
            int days = (o.Start.Date - now.Date).Days;
            if (o.AllDay) return days <= 0 ? "Today" : days == 1 ? "Tomorrow" : days < 7 ? o.Start.ToString("ddd", culture)
                                                                                : o.Start.ToString("d MMM", culture);
            return days == 0 ? o.Start.ToString("HH:mm", culture)
                 : days < 7 ? o.Start.ToString("ddd HH:mm", culture) : o.Start.ToString("d MMM", culture);
        }
    }

    // The full screen month view and its buttons.
    partial class Dash
    {
        DateTime month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        DateTime? picked; // null shows what is coming up

        static readonly string[] Palette = { "5aa9ff", "3ecf8e", "f5b942", "ff7ab6", "b08cff", "4dd0e1", "ff8a65" };

        // The same title always gets the same colour, so a class is recognisable at a glance.
        static string ColourName(Occurrence o)
        {
            if (o.Where == "deadline") return "accent";
            uint hash = 2166136261;
            foreach (char c in o.Title) hash = unchecked((hash ^ c) * 16777619);
            return "#" + Palette[hash % Palette.Length];
        }

        static string Times(Occurrence o)
        {
            return o.AllDay ? "All day" : o.Start.ToString("HH:mm") + " – " + o.End.ToString("HH:mm");
        }

        static bool Running(Occurrence o, DateTime now) { return !o.AllDay && o.Start <= now && o.End > now; }

        static string Countdown(Occurrence o, DateTime now)
        {
            if (o.AllDay)
            {
                int days = (o.Start.Date - now.Date).Days;
                return days <= 0 ? "today" : days == 1 ? "tomorrow" : "in " + days + " days";
            }
            var left = Running(o, now) ? o.End - now : o.Start - now;
            int minutes = Math.Max((int)Math.Ceiling(left.TotalMinutes), 0);
            var span = minutes >= 1440 ? minutes / 1440 + "d " + minutes / 60 % 24 + "h"
                     : minutes >= 60 ? minutes / 60 + "h " + (minutes % 60).ToString("00") + "m" : minutes + " min";
            return (Running(o, now) ? "ends in " : "in ") + span;
        }

        static string DayName(DateTime day, DateTime today)
        {
            int ahead = (day.Date - today).Days;
            return ahead == 0 ? "TODAY" : ahead == 1 ? "TOMORROW"
                 : day.ToString("dddd d MMMM", CultureInfo.InvariantCulture).ToUpperInvariant();
        }

        // Still to come, with the one to look at first: whatever is on now or next at a set time.
        static List<Occurrence> Upcoming(DateTime now, out Occurrence focus)
        {
            var list = Diary.Between(now.Date, now.Date.AddDays(60))
                            .Where(o => o.AllDay || o.End > now || o.Start >= now).ToList();
            focus = list.FirstOrDefault(o => !o.AllDay) ?? list.FirstOrDefault();
            return list;
        }

        // What the dashboard skin shows.
        static void CalendarValues(Values v)
        {
            var now = DateTime.Now;
            Occurrence focus;
            var next = Upcoming(now, out focus);
            v.Single["calendar.linked"] = Diary.Links > 0;
            v.Single["calendar.any"] = next.Count > 0;
            v.Single["calendar.status"] = Data.CalendarError != null ? "Can't refresh (" + Data.CalendarError + ")"
                : Diary.Links == 0 ? "Add your link under CALENDAR" : "";
            v.Single["calendar.error"] = Data.CalendarError != null;
            if (focus != null)
            {
                v.Single["next.title"] = focus.Title;
                v.Single["next.label"] = Running(focus, now) ? "NOW" : "NEXT";
                v.Single["next.countdown"] = Countdown(focus, now);
                v.Single["next.detail"] = Diary.When(focus, now).Replace("Now", "Today") + "  ·  " + Times(focus)
                                        + (focus.Where.Length > 0 ? "  ·  " + focus.Where : "");
                v.Single["next.color"] = ColourName(focus);
            }
            v.Lists["calendar"] = next.Where(o => o != focus).Take(8).Select(o => new Dictionary<string, object> {
                { "when", Diary.When(o, now) }, { "title", o.Title }, { "where", o.Where },
                { "color", ColourName(o) }, { "soon", Running(o, now) } }).ToList();
        }

        // Breaks a title over two lines at a space.
        static string[] TwoLines(string text, int width)
        {
            if (text.Length <= width) return new[] { text, "" };
            int cut = text.LastIndexOf(' ', width);
            if (cut < width / 2) cut = width;
            return new[] { text.Substring(0, cut).Trim(), Clip(text.Substring(cut).Trim(), width) };
        }

        void FocusCard(Occurrence o, DateTime now)
        {
            Box(852, 82, 396, 156, KeyFill);
            if (o == null)
            {
                Write(872, 146, Diary.Links == 0 ? "No calendar linked" : "Nothing coming up", 22, Dim, Light);
                return;
            }
            var colour = Colour(ColourName(o), Accent);
            Box(852, 82, 5, 156, colour);
            Write(872, 92, Running(o, now) ? "NOW" : "NEXT", 13, colour, Bold);
            Write(1234, 92, Countdown(o, now), 15, Fg, Bold, 1);
            var title = TwoLines(o.Title, 30);
            Write(872, 114, title[0], 25, Fg, Light);
            Write(872, 145, title[1], 25, Fg, Light);
            Write(872, 184, DayName(o.Start, now.Date) == "TODAY" ? Times(o)
                  : o.Start.ToString("ddd d MMM", CultureInfo.InvariantCulture) + "  ·  " + Times(o), 16, Dim);
            Write(872, 208, Clip(o.Where, 44), 15, Fg);
            if (Running(o, now) && o.End > o.Start)
            {
                Box(857, 234, 391, 4, Rule);
                Box(857, 234, (float)(391 * (now - o.Start).TotalSeconds / (o.End - o.Start).TotalSeconds), 4, colour);
            }
        }

        // Rows under day headings, as many as fit.
        void Agenda(List<Occurrence> list, DateTime today, DateTime now)
        {
            int y = 250, shown = 0;
            DateTime heading = DateTime.MinValue;
            foreach (var o in list)
            {
                var day = o.Start.Date < today && !picked.HasValue ? today : o.Start.Date;
                if (picked.HasValue) day = picked.Value;
                bool fresh = day != heading;
                if (y + (fresh ? 22 : 0) + 46 > 556) break;
                if (fresh)
                {
                    Write(852, y, DayName(day, today), 12, Dim, Bold);
                    y += 22;
                    heading = day;
                }
                Box(852, y + 2, 4, 38, Colour(ColourName(o), Accent));
                Write(866, y, o.AllDay ? "All" : o.Start.ToString("HH:mm"), 15, Fg, Bold);
                Write(866, y + 21, o.AllDay ? "day" : o.End.ToString("HH:mm"), 13, Dim);
                Write(928, y, Clip(o.Title, 34), 17, Running(o, now) ? Colour(ColourName(o), Accent) : Fg);
                Write(928, y + 23, Clip(o.Where, 46), 12, Dim);
                y += 48;
                shown++;
            }
            if (list.Count == 0)
            {
                if (picked.HasValue) Write(852, y, DayName(picked.Value, today), 12, Dim, Bold);
                Write(852, y + (picked.HasValue ? 26 : 0), picked.HasValue ? "A free day." : "", 16, Faint);
            }
            if (list.Count > shown) Write(1248, 250, "+" + (list.Count - shown) + " more", 12, Dim, Text_, 1);
        }

        bool managing;          // showing the saved links instead of the month
        int armedLink = -1;     // the link whose Remove was tapped once
        DateTime armedLinkUntil;

        // Every saved calendar with a button to drop just that one.
        void LinksView()
        {
            var links = Diary.Describe();
            Write(32, 16, "Calendar links", 40, Fg, Light);
            Write(1248, 22, links.Count + (links.Count == 1 ? " calendar" : " calendars"), 20, Dim, Text_, 1);
            if (links.Count == 0)
            {
                Write(32, 100, "Nothing linked. Copy your secret iCal address, then tap Paste link.", 18, Dim);
                return;
            }
            if (armedLink >= 0 && DateTime.Now > armedLinkUntil) armedLink = -1;
            for (int i = 0; i < links.Count && i < 7; i++)
            {
                var l = links[i];
                int y = 84 + i * 68;
                bool bad = l.Error.Length > 0 || l.Foreign;
                Box(32, y, 1216, 60, KeyFill, bad ? Accent : Rule);
                Box(32, y, 5, 60, bad ? Accent : Colour("#" + Palette[i % Palette.Length], Accent));
                Write(54, y + 6, Clip(l.Name, 60), 22, Fg, Light);
                Write(54, y + 34, l.Foreign ? "Can't be read here. Remove it and paste the link again."
                      : l.Error.Length > 0 ? Clip("Can't refresh: " + l.Error, 90)
                      : Diary.ReadAt == DateTime.MinValue ? "Loading…"
                      : l.Events + (l.Events == 1 ? " event" : " events"), 14, bad ? Accent : Dim);
                bool sure = armedLink == i;
                Box(1056, y + 8, 180, 44, sure ? Accent : Bg, sure ? Accent : Rule);
                Write(1146, y + 18, sure ? "Tap again" : "Remove", 17, sure ? Bg : Fg, Bold, 0.5f);
                int at = i;
                Hit(1056, y + 8, 180, 44, () =>
                {
                    if (armedLink != at) { armedLink = at; armedLinkUntil = DateTime.Now.AddSeconds(4); return; }
                    armedLink = -1;
                    Say(Diary.RemoveAt(at), 5);
                    Data.Refresh();
                });
            }
            if (links.Count > 7) Write(32, 84 + 7 * 68, "+" + (links.Count - 7) + " more. Remove one to see them.", 14, Dim);
        }

        void CalendarView()
        {
            if (managing) { LinksView(); return; }
            var culture = CultureInfo.InvariantCulture;
            var today = DateTime.Today;
            var now = DateTime.Now;
            Write(32, 16, month.ToString("MMMM yyyy", culture), 40, Fg, Light);
            Write(1248, 14, now.ToString("HH:mm", culture), 34, Fg, Light, 1);

            // weeks start on Monday
            var first = month.AddDays(-(((int)month.DayOfWeek + 6) % 7));
            var shown = Diary.Between(first, first.AddDays(42));
            for (int i = 0; i < 7; i++)
                Write(32 + i * 112 + 8, 84, first.AddDays(i).ToString("ddd", culture).ToUpperInvariant(), 13, Dim, Bold);
            for (int i = 0; i < 42; i++)
            {
                var day = first.AddDays(i);
                int x = 32 + i % 7 * 112, y = 106 + i / 7 * 75;
                bool inMonth = day.Month == month.Month, isToday = day == today, isPicked = picked == day;
                Box(x, y, 108, 71, isPicked ? KeyFill : Bg, isPicked ? Fg : isToday ? Accent : Rule);
                Write(x + 8, y + 2, day.Day.ToString(), 17, isToday ? Accent : inMonth ? Fg : Faint, isToday ? Bold : Text_);
                var here = shown.Where(o => o.On(day)).ToList();
                for (int n = 0; n < Math.Min(here.Count, 2); n++)
                {
                    var colour = Colour(ColourName(here[n]), Accent);
                    if (!inMonth) colour = Color.FromArgb(colour.R / 2, colour.G / 2, colour.B / 2);
                    Box(x + 4, y + 28 + n * 20, 100, 18, Color.FromArgb(colour.R / 5, colour.G / 5, colour.B / 5));
                    Box(x + 4, y + 28 + n * 20, 3, 18, colour);
                    Write(x + 11, y + 29 + n * 20, Clip(here[n].Title, 14), 12, inMonth ? Fg : Dim);
                }
                if (here.Count > 2) Write(x + 100, y + 4, "+" + (here.Count - 2), 12, Dim, Text_, 1);
                var chosen = day;
                Hit(x, y, 108, 71, () => picked = picked == chosen ? (DateTime?)null : chosen);
            }

            Occurrence focus;
            var upcoming = Upcoming(now, out focus);
            FocusCard(focus, now);
            Agenda(picked.HasValue ? Diary.Between(picked.Value, picked.Value.AddDays(1))
                                   : upcoming.Where(o => o != focus).ToList(), today, now);

            var status = Data.CalendarError != null ? "Can't refresh (" + Data.CalendarError + ")"
                : Diary.Links == 0 ? "No calendar linked. Copy your secret iCal address, then tap Paste link."
                : Diary.ReadAt == DateTime.MinValue ? "Loading…" : (Diary.Links > 1 ? Diary.Links + " calendars · " : "") + "Updated " + Diary.ReadAt.ToString("HH:mm", culture);
            Write(1248, 58, status, 12, Data.CalendarError != null ? Accent : Dim, Text_, 1);
        }

        List<Choice> CalendarChoices()
        {
            return new List<Choice> {
                C("cal-prev", "E76B", "Previous month", () => { month = month.AddMonths(-1); picked = null; }),
                C("cal-today", "E787", "Today", () => { month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1); picked = null; }),
                C("cal-next", "E76C", "Next month", () => { month = month.AddMonths(1); picked = null; }),
                C("cal-open", "E774", "Open Google", () => Actions.Open("https://calendar.google.com", "")),
                C("cal-paste", "E77F", "Paste link", () =>
                {
                    Say(Diary.Add(Clipboard.ContainsText() ? Clipboard.GetText() : ""), 6);
                    Data.Refresh();
                }),
                C("cal-refresh", "E72C", "Refresh", () => Data.Refresh()),
                C("cal-links", "E71D", managing ? "Month view" : "Links", () => { managing = !managing; armedLink = -1; }, managing),
                C("cal-clear", "E74D", "Remove all", () => { Diary.Clear(); Say("Calendar links removed", 4); }, false, true) };
        }
    }
}
