using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Puls
{
    internal sealed class Preferences
    {
        private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Name = Edition.Profile;
        private static string FilePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name, "settings.ini"); }
        }
        public bool Notify = true, LoadAlerts = true, AutoAi;
        public int SsdLimit = 75, HddLimit = 55, FreeLimit = 10, Poll = 60;
        public bool ReadFailed;
        internal AiProfile Ai = AiProfile.Default("OpenRouter");
        internal readonly ExtraPrefs Extra = new ExtraPrefs();

        private static string Binding(AiProfile profile)
        {
            string value = profile.Provider + "\n" + profile.BaseUrl + "\n" + profile.Model;
            if (profile.RememberKey) value += "\n" + profile.KeyReference;
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }

        internal static Preferences Load()
        {
            var p = new Preferences();
            try
            {
                if (!File.Exists(FilePath)) return p;
                p = Parse(File.ReadAllLines(FilePath), CredentialStore.Windows);
            }
            catch (Exception) { p.ReadFailed = true; }
            return p;
        }

        internal static Preferences Parse(string[] lines, ICredentialStore store = null)
        {
            var p = new Preferences();
            string binding = null;
            bool legacy = false, explicitProfile = false;
            foreach (string line in lines)
            {
                var pair = line.Split(new[] { '=' }, 2);
                if (pair.Length != 2) continue;
                p.Extra.Parse(pair[0], pair[1]);
                switch (pair[0])
                {
                    case "aiProvider": p.Ai.Provider = pair[1]; explicitProfile = true; continue;
                    case "aiModel": p.Ai.Model = pair[1]; explicitProfile = true; continue;
                    case "aiBase": p.Ai.BaseUrl = pair[1]; explicitProfile = true; continue;
                    case "aiKeyRef": p.Ai.KeyReference = pair[1]; explicitProfile = true; continue;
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
            if (p.Ai.Validate(true, true) != null)
            {
                bool required = p.Ai.RememberKey;
                p.Ai = AiProfile.Default("OpenRouter");
                if (required) p.Ai.KeyReference = "unavailable";
                p.ReadFailed = true;
                return p;
            }
            if (p.Ai.RememberKey)
            {
                if (!CredentialStore.Matches(p.Ai)) p.Ai.KeyReference = "unavailable";
                else if (store != null)
                {
                    try { p.Ai.SessionKey = store.Read(p.Ai.KeyReference) ?? ""; }
                    catch (Exception) { p.Ai.SessionKey = ""; }
                }
                if (p.Ai.Validate(true) != null)
                {
                    // Retain the reference for recovery, but never silently try an environment key.
                    p.Ai.SessionKey = "";
                    return p;
                }
            }
            if (explicitProfile) p.AutoAi = Binding(p.Ai) == binding;
            else p.AutoAi = legacy && p.Ai.Provider == "OpenRouter" && p.Ai.Model == "openrouter/free";
            return p;
        }

        private static int Bound(int n, int min, int max) { return Math.Min(max, Math.Max(min, n)); }

        internal string[] Lines()
        {
            if (Ai.Validate(true, true) != null) throw new InvalidDataException();
            bool persistent = !Ai.KeyUnavailable && (Ai.RememberKey || string.IsNullOrEmpty(Ai.SessionKey));
            return new[] {
                "notify=" + (Notify ? "1" : "0"), "loadAlerts=" + (LoadAlerts ? "1" : "0"),
                "aiProvider=" + Ai.Provider, "aiModel=" + Ai.Model, "aiBase=" + Ai.BaseUrl,
                "aiKeyRef=" + (!Ai.RememberKey ? "" : CredentialStore.Matches(Ai) ? Ai.KeyReference : "unavailable"),
                "autoAiFor=" + (AutoAi && persistent ? Binding(Ai) : ""),
                "ssd=" + SsdLimit, "hdd=" + HddLimit, "free=" + FreeLimit, "poll=" + Poll
            }.Concat(Extra.Lines()).ToArray();
        }

        private static bool DeleteKey(ICredentialStore store, string reference)
        {
            try { return store.Delete(reference); }
            catch (Exception) { return false; }
        }

        // Saving an unrelated preference never writes to the credential store. The editor calls
        // this method only after the user chooses Save and confirms any removal of an old key.
        internal string SaveConnection(AiProfile draft, bool remember, ICredentialStore store, Action save)
        {
            const string cleanup = "Проверьте записи PulsTray:API в диспетчере учётных данных Windows.";
            var old = Ai;
            var next = draft.Snapshot();
            string error = next.Validate(true);
            if (error != null) return error;
            if (!string.IsNullOrEmpty(old.SessionKey) &&
                (next.Model.Contains(old.SessionKey) || next.BaseUrl.Contains(old.SessionKey)))
                return "Проверьте адрес и имя модели.";
            if (remember && !AiProfile.ValidKey(next.SessionKey))
                return "Чтобы запомнить ключ, введите его в поле «Ключ API».";
            if (remember && next.SessionKey.Length > CredentialStore.MaximumLength)
                return "Ключ длиннее 2560 символов. Его можно использовать только в этом сеансе.";

            bool same = old.Provider == next.Provider && old.BaseUrl == next.BaseUrl && old.SessionKey == next.SessionKey;
            bool reuse = remember && same && old.RememberKey && !old.KeyUnavailable;
            bool created = remember && !reuse;
            next.KeyReference = reuse ? old.KeyReference : created ? CredentialStore.NewReference(next) : "";
            if (created)
            {
                bool stored;
                try { stored = store.Write(next.KeyReference, next.SessionKey); }
                catch (Exception) { stored = false; }
                if (!stored) return "Не удалось сохранить ключ в диспетчере учётных данных Windows.";
            }

            bool wasAuto = AutoAi;
            Ai = next;
            AutoAi = wasAuto && same && old.Model == next.Model && old.KeyReference == next.KeyReference;
            try { save(); }
            catch (Exception)
            {
                Ai = old;
                AutoAi = wasAuto;
                bool orphan = created && !DeleteKey(store, next.KeyReference);
                return "Настройки не сохранены." + (orphan ? " " + cleanup : "");
            }

            if (!reuse && CredentialStore.Matches(old) && !DeleteKey(store, old.KeyReference))
            {
                // Keep the original key addressable so the user can retry removing it.
                Ai = old;
                AutoAi = wasAuto;
                try { save(); }
                catch (Exception)
                {
                    Ai = next;
                    AutoAi = false;
                    return "Подключение изменено, но прежний ключ удалить не удалось. " + cleanup;
                }
                bool orphan = created && !DeleteKey(store, next.KeyReference);
                return "Не удалось удалить прежний ключ. Изменения отменены." + (orphan ? " " + cleanup : "");
            }
            return null;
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
