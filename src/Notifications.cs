// Notifications: reads the toasts in the Windows notification centre, read only.
// Nothing is saved or sent anywhere.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Windows.Foundation;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using Dict = System.Collections.Generic.Dictionary<string, object>;

namespace TabDash
{
    class Notice
    {
        public DateTime At;
        public string App, Title, Body;

        public string Age(DateTime now)
        {
            var age = now - At;
            return age.TotalMinutes < 1 ? "now" : age.TotalHours < 1 ? (int)age.TotalMinutes + "m"
                 : age.TotalDays < 1 ? (int)age.TotalHours + "h" : (int)age.TotalDays + "d";
        }
    }

    static class Toasts
    {
        const int Kept = 60;

        // Data.NotificationError turns UnauthorizedAccessException into "expired".
        public static void Read()
        {
            if (!Settings.Prefs.notifications) { Data.Notices = null; return; } // off: nothing is read
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed)
                throw new UnauthorizedAccessException();

            var pending = listener.GetNotificationsAsync(NotificationKinds.Toast);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (pending.Status == AsyncStatus.Started)
            {
                if (DateTime.UtcNow > until) throw new TimeoutException();
                System.Threading.Thread.Sleep(20);
            }

            var found = new List<Notice>();
            foreach (var toast in pending.GetResults().OrderByDescending(t => t.CreationTime).Take(Kept))
                try
                {
                    var binding = toast.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                    if (binding == null) continue;
                    var text = binding.GetTextElements().Select(t => OneLine(t.Text)).Where(t => t.Length > 0).ToList();
                    if (text.Count == 0) continue;
                    found.Add(new Notice
                    {
                        At = toast.CreationTime.LocalDateTime,
                        App = AppName(toast),
                        Title = text[0],
                        Body = string.Join("  ", text.Skip(1))
                    });
                }
                catch (Exception) { } // one app's broken toast must not hide the rest
            Data.Notices = found;
        }

        static string AppName(UserNotification toast)
        {
            try { return OneLine(toast.AppInfo.DisplayInfo.DisplayName); }
            catch (Exception) { return "Windows"; } // some desktop apps have no app info
        }

        static string OneLine(string text)
        {
            return string.Join(" ", (text ?? "").Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        }
    }

    partial class Dash
    {
        const int PerPage = 7;
        int notePage;

        static string NoticeStatus()
        {
            var error = Data.NotificationError;
            if (!Settings.Prefs.notifications) return "Off. Turn on under ALERTS.";
            if (error == "expired") return "Allow notification access in Windows Settings";
            if (error != null) return "Can't refresh (" + error + ")";
            var list = Data.Notices;
            return list == null ? "Loading…" : list.Count == 0 ? "Nothing new." : "";
        }

        static void NotificationValues(Values v)
        {
            var now = DateTime.Now;
            var list = Settings.Prefs.notifications ? Data.Notices ?? new List<Notice>() : new List<Notice>();
            v.Single["notifications.on"] = Settings.Prefs.notifications;
            v.Single["notifications.count"] = list.Count;
            v.Single["notifications.status"] = NoticeStatus();
            v.Single["notifications.error"] = Data.NotificationError != null;
            v.Lists["notifications"] = list.Take(10).Select(n => new Dict {
                { "app", n.App }, { "title", n.Title }, { "body", n.Body }, { "age", n.Age(now) },
                { "line", n.Body.Length > 0 ? n.Title + ": " + n.Body : n.Title } }).ToList();
        }

        void NotificationsView()
        {
            var now = DateTime.Now;
            var list = Settings.Prefs.notifications ? Data.Notices ?? new List<Notice>() : new List<Notice>();
            int pages = Math.Max((list.Count + PerPage - 1) / PerPage, 1);
            notePage = Math.Min(Math.Max(notePage, 0), pages - 1);

            Write(32, 16, "Notifications", 40, Fg, Light);
            Write(1248, 14, now.ToString("HH:mm", CultureInfo.InvariantCulture), 34, Fg, Light, 1);
            if (pages > 1) Write(1248, 66, "Page " + (notePage + 1) + " of " + pages, 14, Dim, Text_, 1);

            var status = NoticeStatus();
            if (status.Length > 0) Write(32, 100, status, 18, Data.NotificationError != null ? Accent : Dim);

            int y = status.Length > 0 && list.Count > 0 ? 130 : 94;
            foreach (var n in list.Skip(notePage * PerPage).Take(PerPage))
            {
                Box(32, y, 1216, 1, Rule);
                Write(32, y + 10, Clip(n.App, 20), 15, Accent, Bold);
                Write(32, y + 33, n.Age(now) == "now" ? "now" : n.Age(now) + " ago", 13, Dim);
                Write(220, y + 7, Clip(n.Title, 100), 18, Fg, Bold);
                Write(220, y + 32, Clip(n.Body, 125), 15, Dim);
                y += 62;
            }
        }

        List<Choice> NotificationChoices()
        {
            var on = Settings.Prefs.notifications;
            return new List<Choice> {
                Setting("notifications", "EA8F", "Show: " + OnOff(on), on, () =>
                {
                    Settings.Prefs.notifications = !on;
                    notePage = 0;
                }),
                C("note-newer", "E76B", "Newer", () => notePage--),
                C("note-older", "E76C", "Older", () => notePage++),
                C("note-refresh", "E72C", "Refresh", () => Data.Refresh()),
                C("note-centre", "EA8F", "Windows centre", () => Actions.Tap("win+n")),
                C("note-access", "E713", "Access settings", () => Actions.Open("ms-settings:privacy-notifications", "")) };
        }
    }
}
