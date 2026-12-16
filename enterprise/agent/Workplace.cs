using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Puls
{
    // One quick reading. Null always means "could not tell" and never raises an issue.
    internal sealed class WorkplaceState
    {
        public bool? OneDriveOff, ClientStall, AntivirusOff, Unencrypted, RebootPending, IntuneStopped;
        public int? Queue, SignatureAge;
    }

    // The slow part: a walk through the synced folders. Left is null when the answer is unknown.
    internal sealed class WorkplaceWalk
    {
        public List<string> Left;
        public DateTime? LastUpdate;
    }

    // Rules only, no Windows calls: the tests run them on their own clock.
    internal sealed class Workplace
    {
        private const int Hour = 60, WalkEvery = 120, WalkAgain = 30, StalledItems = 5, Most = 100000; // The gateway takes no more.

        private sealed class Lasting
        {
            private double? minutes;
            internal bool Over(bool? condition, double passed, double limit)
            {
                minutes = condition == true ? minutes.HasValue && passed >= 0 ? minutes + passed : 0 : null;
                return minutes >= limit;
            }
        }

        private readonly Lasting off = new Lasting(), stall = new Lasting(), standing = new Lasting(), antivirus = new Lasting(),
            signatures = new Lasting(), plain = new Lasting(), reboot = new Lasting(), intune = new Lasting();
        private readonly List<KeyValuePair<string, int>> quick = new List<KeyValuePair<string, int>>();
        private Dictionary<string, double> left;
        private DateTime? observed;
        private double awake, walkedAt, movedAt;
        private bool walked;
        private int stuck;
        private int? queue;

        internal readonly SortedDictionary<string, int> Codes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        internal int? Waiting, SignatureAge, UpdateAge;

        internal bool WalkDue { get { return !walked || awake - walkedAt >= (stuck > 0 ? WalkAgain : WalkEvery); } }

        internal bool Fresh(DateTime now)
        {
            return observed.HasValue && now >= observed.Value && (now - observed.Value).TotalMinutes <= 30;
        }

        // online: the gateway confirms the heartbeats, so OneDrive has a network to work with.
        internal void Observe(WorkplaceState state, DateTime now, bool online)
        {
            state = state ?? new WorkplaceState();
            double passed = observed.HasValue ? (now - observed.Value).TotalMinutes : 0;
            observed = now;
            // A longer gap is sleep. OneDrive and antivirus updates had no time to work either.
            double working = online && passed > 0 && passed <= 10 ? passed : 0;
            awake += working;
            bool? still = state.Queue.HasValue && queue.HasValue ? (bool?)(state.Queue > 0 && state.Queue >= queue) : null;
            queue = state.Queue;
            SignatureAge = state.SignatureAge;

            quick.Clear();
            Action<bool, string, int> add = (active, code, level) =>
            {
                if (active) quick.Add(new KeyValuePair<string, int>(code, level));
            };
            add(off.Over(state.OneDriveOff, working, Hour), "onedrive", 1);
            // The client rewrites its log about once an hour and a log is good for two, so one record cannot last this long.
            add(stall.Over(state.ClientStall, working, 130), "syncstall", 2);
            add(standing.Over(still, working, 4 * Hour), "syncqueue", 1);
            add(antivirus.Over(state.AntivirusOff, working, 10), "antivirus", 2);
            add(signatures.Over(state.SignatureAge > 3, working, Hour), "signatures", 1);
            add(plain.Over(state.Unencrypted, working, Hour), "bitlocker", 1);
            add(intune.Over(state.IntuneStopped, working, Hour), "intune", 1);
            // Windows waits for a restart in calendar days, asleep or not.
            add(reboot.Over(state.RebootPending, passed, 7 * 24 * Hour), "reboot", 1);
            Combine();
        }

        // An item is stuck when a walk two working hours later still finds it without the cloud mark:
        // a file moved into OneDrive keeps its old dates, and after a holiday the client needs time to catch up.
        internal void Walked(WorkplaceWalk walk, DateTime now)
        {
            walked = true;
            walkedAt = awake;
            var before = left;
            left = null;
            stuck = 0;
            UpdateAge = null;
            if (walk != null && walk.LastUpdate.HasValue)
                UpdateAge = (int)Math.Min(Most, Math.Max(0, (now - walk.LastUpdate.Value).TotalDays));
            if (walk != null && walk.Left != null)
            {
                left = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (string item in walk.Left)
                {
                    double since;
                    if (before == null || !before.TryGetValue(item, out since)) since = awake;
                    left[item] = since;
                    if (awake - since >= WalkEvery) stuck++;
                }
                if (before == null || before.Keys.Any(item => !left.ContainsKey(item))) movedAt = awake;
            }
            Combine();
        }

        private void Combine()
        {
            Codes.Clear();
            foreach (var item in quick) Codes[item.Key] = item.Value;
            // A walk that hangs must not keep its last verdict for ever.
            bool known = left != null && awake - walkedAt <= 2 * WalkEvery;
            // While items leave the list one by one, it is a long upload and not a stall.
            if (known && stuck >= StalledItems && awake - movedAt >= WalkEvery) Codes["syncstall"] = 2;
            else if (known && stuck > 0) Codes["syncqueue"] = 1;
            if (UpdateAge > 45) Codes["updates"] = 1;
            Waiting = queue.HasValue || known ? (int?)Math.Min(Most, Math.Max(queue ?? 0, known ? left.Count : 0)) : null;
        }
    }

    // Reads only. File names and accounts stay in this process; the heartbeat gets numbers and codes.
    internal static class WorkplaceReader
    {
        private const string Accounts = @"\Software\Microsoft\OneDrive\Accounts";
        private const int ItemsKept = 50000, ItemsSeen = 2000000;

        private sealed class Account
        {
            internal string Sid, Name, Profile;
            internal List<string> Folders = new List<string>();
        }

        // Loaded hives: people signed in to Windows now, and accounts of services and tasks.
        private static List<string> People()
        {
            return Registry.Users.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"\AS-1-(?:12-1|5-21)-[0-9-]+\z")).ToList();
        }

        // Work accounts only. The personal OneDrive is nobody's business here.
        private static List<Account> WorkAccounts(IEnumerable<string> people)
        {
            var found = new List<Account>();
            foreach (string sid in people)
                using (var root = Registry.Users.OpenSubKey(sid + Accounts))
                using (var profile = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid))
                {
                    if (root == null || profile == null) continue;
                    foreach (string name in root.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"\ABusiness[0-9]+\z")))
                        using (var key = root.OpenSubKey(name))
                        {
                            string folder = key == null ? null : key.GetValue("UserFolder") as string;
                            if (String.IsNullOrEmpty(folder)) continue;
                            var account = new Account { Sid = sid, Name = name, Profile = profile.GetValue("ProfileImagePath") as string };
                            account.Folders.Add(folder);
                            using (var tenants = key.OpenSubKey("Tenants"))
                                if (tenants != null)
                                    foreach (string tenant in tenants.GetSubKeyNames())
                                        using (var libraries = tenants.OpenSubKey(tenant))
                                            if (libraries != null) account.Folders.AddRange(libraries.GetValueNames());
                            found.Add(account);
                        }
                }
            return found;
        }

        private static T? Try<T>(Func<T?> read) where T : struct
        {
            try { return read(); }
            catch (Exception) { return null; }
        }

        internal static WorkplaceState Read()
        {
            var state = new WorkplaceState();
            try { ReadOneDrive(state); }
            catch (Exception) { }
            try { ReadAntivirus(state); }
            catch (Exception) { }
            state.Unencrypted = Try<bool>(Unencrypted);
            state.RebootPending = Try<bool>(RebootPending);
            state.IntuneStopped = Try<bool>(IntuneStopped);
            return state;
        }

        private static void ReadOneDrive(WorkplaceState state)
        {
            // Only somebody with a desktop is expected to have OneDrive running.
            var desktops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool known = Storage.Query("SELECT Handle, Name, CommandLine FROM Win32_Process WHERE Name = 'OneDrive.exe' OR Name = 'explorer.exe'",
                delegate(ManagementBaseObject row)
                {
                    bool client = String.Equals(row["Name"] as string, "OneDrive.exe", StringComparison.OrdinalIgnoreCase);
                    if (client && Convert.ToString(row["CommandLine"], CultureInfo.InvariantCulture)
                        .IndexOf("/client=Personal", StringComparison.OrdinalIgnoreCase) >= 0) return;
                    using (var owner = ((ManagementObject)row).InvokeMethod("GetOwnerSid", null, null))
                        (client ? clients : desktops).Add(Convert.ToString(owner["Sid"], CultureInfo.InvariantCulture));
                }, @"root\cimv2");
            var people = People().Where(desktops.Contains).ToList();
            if (!known || people.Count == 0) return;
            var accounts = WorkAccounts(people);
            state.OneDriveOff = accounts.Count == 0 || accounts.Any(a => !clients.Contains(a.Sid));
            ReadClientLogs(state, accounts);
        }

        internal static Dictionary<string, int> ClientLog(string text)
        {
            var values = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(text,
                @"^[ \t]*(FilesToUpload|ChangesToSend|syncStallDetected|scanStateStallDetected)[ \t]*=[ \t]*([0-9]{1,9})[ \t\r]*$",
                RegexOptions.Multiline | RegexOptions.CultureInvariant))
                if (!values.ContainsKey(m.Groups[1].Value))
                    values.Add(m.Groups[1].Value, Int32.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            return values;
        }

        private static void ReadClientLogs(WorkplaceState state, List<Account> accounts)
        {
            foreach (Account account in accounts)
            {
                try
                {
                    string file = Path.Combine(account.Profile, @"AppData\Local\Microsoft\OneDrive\logs", account.Name, "SyncDiagnostics.log");
                    // The client rewrites the log about once an hour. An old one says nothing about today.
                    if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalHours > 2) continue;
                    var buffer = new byte[65536];
                    int size;
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        size = stream.Read(buffer, 0, buffer.Length);
                    var log = ClientLog(Encoding.UTF8.GetString(buffer, 0, size));
                    int files, changes, stall, scan;
                    if (log.TryGetValue("FilesToUpload", out files) && log.TryGetValue("ChangesToSend", out changes))
                        state.Queue = (state.Queue ?? 0) + Math.Min(100000, Math.Max(files, changes));
                    if (log.TryGetValue("syncStallDetected", out stall) | log.TryGetValue("scanStateStallDetected", out scan))
                        state.ClientStall = state.ClientStall == true || stall > 0 || scan > 0;
                }
                catch (Exception) { } // No log yet, or it is being replaced: unknown.
            }
        }

        [DllImport("wscapi.dll")]
        private static extern int WscGetSecurityProviderHealth(int providers, out int health);

        private static void ReadAntivirus(WorkplaceState state)
        {
            bool? on = null;
            int? age = null;
            Storage.Query("SELECT RealTimeProtectionEnabled, AntivirusSignatureAge FROM MSFT_MpComputerStatus",
                delegate(ManagementBaseObject row)
                {
                    on = row["RealTimeProtectionEnabled"] as bool?;
                    if (row["AntivirusSignatureAge"] != null)
                        age = (int)Math.Min(100000, Convert.ToInt64(row["AntivirusSignatureAge"], CultureInfo.InvariantCulture));
                }, @"root\Microsoft\Windows\Defender");
            if (on == true) { state.AntivirusOff = false; state.SignatureAge = age; return; }
            if (on == null) return;
            // Defender steps aside for another antivirus. Windows Security Center knows whether that one works: 0 good, 1 not watched.
            state.AntivirusOff = Try<bool>(delegate
            {
                int health;
                if (WscGetSecurityProviderHealth(4, out health) != 0 || health == 1) return null;
                if (health == 0) return false;
                // "Poor" also means old signatures. The product itself says whether its protection is on.
                bool working = false;
                bool known = Storage.Query("SELECT productState FROM AntiVirusProduct", delegate(ManagementBaseObject row)
                {
                    working |= (Convert.ToInt64(row["productState"], CultureInfo.InvariantCulture) & 0xF000) == 0x1000;
                }, @"root\SecurityCenter2");
                return known ? (bool?)!working : null;
            });
        }

        private static bool? Unencrypted()
        {
            string drive = Path.GetPathRoot(Environment.SystemDirectory).Substring(0, 2);
            bool? plain = null;
            Storage.Query("SELECT DriveLetter, ProtectionStatus FROM Win32_EncryptableVolume", delegate(ManagementBaseObject row)
            {
                if (!String.Equals(row["DriveLetter"] as string, drive, StringComparison.OrdinalIgnoreCase) || row["ProtectionStatus"] == null) return;
                uint status = Convert.ToUInt32(row["ProtectionStatus"], CultureInfo.InvariantCulture);
                if (status < 2) plain = status == 0;
            }, @"root\cimv2\Security\MicrosoftVolumeEncryption");
            return plain;
        }

        private static bool? RebootPending()
        {
            using (var update = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
            using (var servicing = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
                return update != null || servicing != null;
        }

        private static bool? IntuneStopped()
        {
            using (var service = new ServiceController("IntuneManagementExtension"))
                return service.Status != ServiceControllerStatus.Running && service.Status != ServiceControllerStatus.StartPending;
        }

        internal static WorkplaceWalk Walk()
        {
            var walk = new WorkplaceWalk { LastUpdate = Try<DateTime>(LastUpdate) };
            try
            {
                var roots = Roots(WorkAccounts(People()).SelectMany(a => a.Folders));
                if (roots.Count > 0) walk.Left = NotUploaded(roots, Ignored(IgnoreList()), DateTime.UtcNow.AddDays(-1));
            }
            catch (Exception) { } // Unknown.
            return walk;
        }

        internal static bool Brings(string package, int revision)
        {
            return Regex.IsMatch(package, @"~(?:10\.0\.)?[0-9]{5}\." + revision.ToString(CultureInfo.InvariantCulture) + @"(?:\.|\z)", RegexOptions.CultureInvariant);
        }

        // Install time of the build Windows runs now. Not the newest Package_for_RollupFix: a PC with hotpatch gets that one
        // once a quarter and stays up to date in between. Nothing found for the current build means unknown.
        private static DateTime? LastUpdate()
        {
            long newest = 0;
            using (var windows = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            using (var packages = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages"))
            {
                if (windows == null || packages == null || !(windows.GetValue("UBR") is int)) return null;
                int revision = (int)windows.GetValue("UBR");
                foreach (string name in packages.GetSubKeyNames().Where(n => Brings(n, revision)))
                    using (var package = packages.OpenSubKey(name))
                    {
                        if (package == null || !(package.GetValue("InstallTimeHigh") is int) || !(package.GetValue("InstallTimeLow") is int)) continue;
                        newest = Math.Max(newest, ((long)(int)package.GetValue("InstallTimeHigh") << 32) | (uint)(int)package.GetValue("InstallTimeLow"));
                    }
            }
            return newest > 0 ? (DateTime?)DateTime.FromFileTimeUtc(newest) : null;
        }

        private static IEnumerable<string> IgnoreList()
        {
            var masks = new List<string>();
            foreach (string name in new[] { "EnableODIgnoreListFromGPO", "EnableODIgnoreFolderListFromGPO" })
                using (var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\OneDrive\" + name))
                    if (policy != null) masks.AddRange(policy.GetValueNames().Select(n => policy.GetValue(n) as string));
            return masks;
        }

        // What OneDrive never uploads: its built-in list (client 26.228) and the administrator's exclusions.
        internal static Func<string, bool> Ignored(IEnumerable<string> policy)
        {
            var masks = policy.Where(p => !String.IsNullOrWhiteSpace(p)).Concat(new[] { "~*", "*.tmp", "*.lnk", "*.db-wal",
                    "*.laccdb", "*.tpm", "desktop.ini", "thumbs.db", "ehthumbs.db", ".ds_store", ".lock", "node_modules" })
                .Select(p => Regex.Escape(p.Trim()).Replace(@"\*", ".*").Replace(@"\?", "."));
            var any = new Regex(@"\A(?:" + String.Join("|", masks) + @")\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return any.IsMatch;
        }

        internal static List<string> Roots(IEnumerable<string> folders)
        {
            var roots = new List<string>();
            foreach (string folder in folders.Where(f => f != null && Regex.IsMatch(f, @"\A[A-Za-z]:\\[^\\]"))
                .Select(f => f.TrimEnd('\\')).OrderBy(f => f.Length))
                if (!roots.Any(r => (folder + "\\").StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))) roots.Add(folder);
            return roots;
        }

        private static string Type(string path)
        {
            string name = path.Substring(path.LastIndexOf('\\') + 1);
            return name.Contains(".") ? name.Substring(name.LastIndexOf('.')) : "";
        }

        // Employees and the tenant can exclude file types too, and the service cannot see those lists.
        // A type that OneDrive has never uploaded from this PC is taken for excluded. Folders end with a backslash.
        internal static bool Uploadable(string path, HashSet<string> uploaded)
        {
            return path.EndsWith("\\", StringComparison.Ordinal) || uploaded.Contains(Type(path));
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        private struct Found
        {
            internal uint Attributes;
            internal long Created, Accessed, Written;
            internal uint SizeHigh, SizeLow, Tag, Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] internal string ShortName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(string pattern, int info, out Found found, int search, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr handle, out Found found);
        [DllImport("kernel32.dll")]
        private static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")]
        private static extern bool SetThreadPriority(IntPtr thread, int priority);
        [DllImport("ntdll.dll")]
        private static extern sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);

        // Names and attributes only: no file is opened, nothing is downloaded. Background priority for CPU and disk.
        // shortcut: 50000 items kept and 2 million seen, enough to tell a stall; raise if a PC syncs more.
        internal static List<string> NotUploaded(List<string> roots, Func<string, bool> ignored, DateTime before)
        {
            // By default Windows hides the cloud mark from a program like this one, and every file looks local.
            if (RtlSetProcessPlaceholderCompatibilityMode(2) < 0) return null;
            var uploaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> result = null;
            int seen = 0;
            SetThreadPriority(GetCurrentThread(), 0x10000);
            try
            {
                foreach (string root in roots)
                {
                    var left = NotMarked(root, ignored, before.ToFileTimeUtc(), uploaded, ref seen);
                    if (left == null) continue;
                    if (result == null) result = new List<string>();
                    result.AddRange(left.Take(ItemsKept - result.Count));
                }
            }
            finally { SetThreadPriority(GetCurrentThread(), 0x20000); }
            return result == null ? null : result.Where(path => Uploadable(path, uploaded)).ToList();
        }

        // Null without a single mark: Files On-Demand is off for this folder, and this method cannot tell.
        private static List<string> NotMarked(string root, Func<string, bool> ignored, long before, HashSet<string> uploaded, ref int seen)
        {
            const uint hiddenOrSystem = 6, directory = 16, reparse = 0x400;
            var left = new List<string>();
            var folders = new Stack<string>();
            folders.Push(root);
            bool marks = false;
            while (folders.Count > 0 && seen < ItemsSeen)
            {
                string folder = folders.Pop();
                Found item;
                IntPtr handle = FindFirstFileExW(@"\\?\" + folder + @"\*", 1, out item, 0, IntPtr.Zero, 2);
                if (handle == new IntPtr(-1)) continue;
                try
                {
                    do
                    {
                        if (item.Name == "." || item.Name == "..") continue;
                        seen++;
                        bool link = (item.Attributes & reparse) != 0, cloud = link && (item.Tag & 0xFFFF0FFF) == 0x9000001A;
                        bool inner = (item.Attributes & directory) != 0;
                        marks |= cloud;
                        if (cloud && !inner) uploaded.Add(Type(item.Name));
                        // An excluded folder may carry an old mark, new files in it stay local all the same.
                        if ((link && !cloud) || ignored(item.Name) || (!cloud && (item.Attributes & hiddenOrSystem) != 0)) continue;
                        string path = folder + "\\" + item.Name;
                        if (inner) folders.Push(path);
                        if (!cloud && left.Count < ItemsKept && Math.Max(item.Created, item.Written) < before) left.Add(inner ? path + "\\" : path);
                    } while (FindNextFileW(handle, out item));
                }
                finally { FindClose(handle); }
            }
            return marks ? left : null;
        }
    }
}
