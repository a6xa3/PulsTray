using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Puls
{
    internal sealed class Preferences
    {
        private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Name = "PulsTray";
        private static string FilePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name, "settings.ini"); }
        }
        public bool Notify = true, LoadAlerts = true, AutoAi;
        public int SsdLimit = 75, HddLimit = 55, FreeLimit = 10, Poll = 60;
        public bool ReadFailed;
        internal AiProfile Ai = AiProfile.Default("OpenRouter");

        private static string Binding(AiProfile profile)
        {
            string value = profile.Provider + "\n" + profile.BaseUrl + "\n" + profile.Model;
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }

        internal static Preferences Load()
        {
            var p = new Preferences();
            try
            {
                if (!File.Exists(FilePath)) return p;
                p = Parse(File.ReadAllLines(FilePath));
            }
            catch (Exception) { p.ReadFailed = true; }
            return p;
        }

        internal static Preferences Parse(string[] lines)
        {
            var p = new Preferences();
            string binding = null;
            bool legacy = false, explicitProfile = false;
            foreach (string line in lines)
            {
                var pair = line.Split(new[] { '=' }, 2);
                if (pair.Length != 2) continue;
                switch (pair[0])
                {
                    case "aiProvider": p.Ai.Provider = pair[1]; explicitProfile = true; continue;
                    case "aiModel": p.Ai.Model = pair[1]; explicitProfile = true; continue;
                    case "aiBase": p.Ai.BaseUrl = pair[1]; explicitProfile = true; continue;
                    case "autoAiFor": binding = pair[1]; continue;
                }
                int n;
                if (!int.TryParse(pair[1], out n)) continue;
                switch (pair[0])
                {
                    case "notify": p.Notify = n != 0; break;
                    case "loadAlerts": p.LoadAlerts = n != 0; break;
                    case "autoOpenRouterFree": legacy = n == 1; break;
                    case "ssd": p.SsdLimit = Bound(n, 40, 95); break;
                    case "hdd": p.HddLimit = Bound(n, 35, 75); break;
                    case "free": p.FreeLimit = Bound(n, 3, 30); break;
                    case "poll": if (n == 30 || n == 60 || n == 120 || n == 300) p.Poll = n; break;
                }
            }
            if (p.Ai.Validate(true) != null)
            {
                p.Ai = AiProfile.Default("OpenRouter");
                p.ReadFailed = true;
            }
            else if (explicitProfile) p.AutoAi = Binding(p.Ai) == binding;
            else p.AutoAi = legacy && p.Ai.Provider == "OpenRouter" && p.Ai.Model == "openrouter/free";
            return p;
        }

        private static int Bound(int n, int min, int max) { return Math.Min(max, Math.Max(min, n)); }

        internal string[] Lines()
        {
            if (Ai.Validate(true) != null) throw new InvalidDataException();
            return new[] {
                "notify=" + (Notify ? "1" : "0"), "loadAlerts=" + (LoadAlerts ? "1" : "0"),
                "aiProvider=" + Ai.Provider, "aiModel=" + Ai.Model, "aiBase=" + Ai.BaseUrl,
                "autoAiFor=" + (AutoAi && string.IsNullOrEmpty(Ai.SessionKey) ? Binding(Ai) : ""),
                "ssd=" + SsdLimit, "hdd=" + HddLimit, "free=" + FreeLimit, "poll=" + Poll
            };
        }

        internal void Save()
        {
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temp, Lines(), Encoding.UTF8);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                ReadFailed = false;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static bool Elevated
        {
            get
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        internal static string Executable { get { return System.Reflection.Assembly.GetExecutingAssembly().Location; } }
        private static string StartupCommand { get { return "\"" + Executable + "\" --tray"; } }

        internal static bool StartsWithWindows
        {
            get
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunPath))
                    return key != null && string.Equals(key.GetValue(Name) as string, StartupCommand, StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunPath))
                {
                    if (value) key.SetValue(Name, StartupCommand);
                    else if (StartsWithWindows) key.DeleteValue(Name, false);
                }
            }
        }

        internal static void RestartElevated()
        {
            var start = new ProcessStartInfo(Executable, "--handoff " + Process.GetCurrentProcess().Id)
                { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(Executable) };
            using (var process = Process.Start(start))
                if (process == null) throw new InvalidOperationException();
        }
    }
}
