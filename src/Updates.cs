// Looks for a newer release when the dashboard starts. Nothing is downloaded until you tap Update.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace TabDash
{
    class Release
    {
        public Version version;
        public string url, sha256;
    }

    static class Updates
    {
        const string Latest = "https://api.github.com/repos/Starmarine06/TabDash/releases/latest";

        public static volatile Release Found; // newer than this copy, or null

        static Version Current
        {
            get { var v = Assembly.GetExecutingAssembly().GetName().Version; return new Version(v.Major, v.Minor, v.Build); }
        }

        public static void CheckInBackground()
        {
            new Thread(() =>
            {
                // Offline or rate limited: say nothing and try again at the next start.
                try { Check(); }
                catch (Exception e) { Debug.WriteLine("Update check failed: " + e.Message); }
            }) { IsBackground = true }.Start();
        }

        static void Check()
        {
            Found = Newer(Download(Latest), Current);
        }

        // The release described by GitHub's JSON if it is newer and has a checksum to verify, else null.
        static Release Newer(byte[] json, Version current)
        {
            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(System.Text.Encoding.UTF8.GetString(json));
            Version version;
            if (!Version.TryParse(Convert.ToString(data["tag_name"]).TrimStart('v'), out version) || version <= current) return null;
            foreach (Dictionary<string, object> asset in (System.Collections.IEnumerable)data["assets"])
            {
                if (Convert.ToString(asset["name"]) != "TabDash.exe" || !asset.ContainsKey("digest")) continue;
                var digest = Convert.ToString(asset["digest"]);
                if (!digest.StartsWith("sha256:")) continue;
                return new Release { version = version, url = Convert.ToString(asset["browser_download_url"]), sha256 = digest.Substring(7) };
            }
            return null;
        }

        static byte[] Download(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "tabdash-update";
            request.Timeout = 20000;
            using (var response = request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                return memory.ToArray();
            }
        }

        // Downloads the release, checks it, and puts it where the running exe is.
        // Windows allows renaming a running exe, so the old one moves aside first.
        static void Replace(Release release, string exe)
        {
            var bytes = Download(release.url);
            using (var hasher = SHA256.Create())
            {
                var actual = BitConverter.ToString(hasher.ComputeHash(bytes)).Replace("-", "");
                if (!actual.Equals(release.sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("the download does not match the release checksum");
            }
            var fresh = exe + ".new";
            var old = exe + "." + DateTime.Now.Ticks + ".old";
            File.WriteAllBytes(fresh, bytes);
            File.Move(exe, old);
            try { File.Move(fresh, exe); }
            catch (Exception) { File.Move(old, exe); throw; }
        }

        // Replaces this exe and starts the new one. Throws if anything goes wrong, leaving this copy in place.
        public static void Install(bool auto)
        {
            var release = Found;
            if (release == null) return;
            var exe = Application.ExecutablePath;
            Replace(release, exe);
            using (Process.Start(exe, auto ? "--updated --auto" : "--updated")) { }
        }

        // Removes what an earlier update moved aside. A copy still running stays until next time.
        public static void CleanUp()
        {
            var exe = Application.ExecutablePath;
            foreach (var old in Directory.GetFiles(Path.GetDirectoryName(exe), Path.GetFileName(exe) + ".*.old"))
            {
                try { File.Delete(old); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
