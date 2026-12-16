using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Puls
{
    internal static class Format
    {
        internal static string Percent(double? value) { return value.HasValue ? value.Value.ToString("0") + "%" : "—"; }
        internal static string Temperature(int? n) { return n.HasValue ? n + " °C" : "—"; }
        internal static string Count(long? n, string unit = "") { return n.HasValue ? n.Value.ToString("N0") + unit : "—"; }

        internal static string Amount(double bytes, bool binary = false)
        {
            double unit = binary ? 1024 : 1000;
            string[] names = binary ? new[] { "Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ" } :
                new[] { "Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ" };
            int i = 0;
            while (bytes >= unit && i < names.Length - 1) { bytes /= unit; i++; }
            return bytes.ToString(bytes >= 100 || i == 0 ? "0" : bytes >= 10 ? "0.#" : "0.##") + " " + names[i];
        }

        internal static string Units(long? n) { return n.HasValue ? Amount(n.Value * 512000.0) : "—"; }
        internal static string Speed(double? n) { return n.HasValue ? Amount(n.Value) + "/с" : "—"; }
        internal static string Uptime(TimeSpan t)
        {
            return (t.Days > 0 ? t.Days + " д " : "") + t.Hours + " ч " + t.Minutes + " мин";
        }
        internal static string WindowsHealth(Disk d)
        {
            switch (d.Health)
            {
                case "Healthy": return "В норме";
                case "Warning": return "Внимание";
                case "Unhealthy": return "Неисправен";
                default: return "Нет данных";
            }
        }
        internal static string Name(Disk d)
        {
            return !string.IsNullOrEmpty(d.Letters) ? d.Letters :
                (d.Number >= 0 ? "Диск " + d.Number : d.Model);
        }
    }

    // Only the dispatcher mutates the snapshot. Worker reads never overlap within a sampler.
    internal sealed class Monitor : IDisposable
    {
        private readonly Metrics metrics = new Metrics();
        private readonly Health health = new Health();
        internal readonly Trends Trends = new Trends();
        private readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
        private bool sampling, stopped;
        private DateTime previousSample, scanStarted;
        internal readonly Preferences Pref = Preferences.Load();
        internal readonly NetworkWatch Net;
        internal readonly HistoryLog Journal = new HistoryLog();
        internal UpdateManager Updates { get; set; }
        internal StorageEvents Events;
        internal string Baseline = "";
        private string historyGroup = "";
        private DateTime historyRead;
        private DateTime nextEventRead;
        private bool readingEvents;
        internal Monitor()
        {
            if (Edition.Managed) { Pref.AutoAi = false; Pref.Extra.PollRouter = false; }
            Net = new NetworkWatch(Pref.Extra);
        }
        internal readonly List<Sample> History = new List<Sample>();
        internal Sample Current = new Sample();
        internal StorageState StorageData;
        internal List<Issue> Issues = new List<Issue>();
        internal DateTime LastScan;
        internal bool Scanning;
        internal bool IsCurrent
        {
            get
            {
                var age = (DateTime.UtcNow - previousSample).TotalSeconds;
                var drives = (DateTime.UtcNow - LastScan).TotalSeconds;
                return !Scanning && age >= 0 && age < 8 && drives >= 0 && drives <= Pref.Poll + 5;
            }
        }
        internal event Action<bool> Changed;

        internal bool Slow { get { return Scanning && (DateTime.UtcNow - scanStarted).TotalSeconds > 20; } }
        internal int Status
        {
            get
            {
                if (Issues.Count > 0) return Issues[0].Level;
                if (StorageData == null || !string.IsNullOrEmpty(StorageData.Error) ||
                    Slow || !Current.Memory.HasValue || (!Current.Cpu.HasValue && History.Count > 1) ||
                    (History.Count > 2 && Current.ReadSpeed == null && Current.WriteSpeed == null &&
                     Current.DiskBusy == null)) return -1;
                return 0;
            }
        }

        internal void Start()
        {
            timer.Interval = TimeSpan.FromSeconds(2);
            timer.Tick += Tick;
            timer.Start();
            Tick(null, EventArgs.Empty);
        }

        private void Tick(object sender, EventArgs e)
        {
            var elapsed = DateTime.UtcNow - LastScan;
            if (elapsed.TotalSeconds >= Pref.Poll || elapsed.TotalSeconds < 0) Scan();
            if (!sampling) SampleSystem();
            Net.Tick();
            if (!readingEvents && DateTime.UtcNow >= nextEventRead) ReadEvents();
        }

        private async void ReadEvents()
        {
            readingEvents = true;
            try { Events = await Task.Run(() => StorageEvents.Read()); }
            catch (Exception) { Events = new StorageEvents(); }
            finally { readingEvents = false; nextEventRead = DateTime.UtcNow.AddMinutes(15); }
            if (!stopped && Changed != null) Changed(true);
        }

        private async void SampleSystem()
        {
            sampling = true;
            Sample sample;
            try { sample = await Task.Run(() => metrics.Read()); }
            catch (Exception) { sample = new Sample(); }
            finally { sampling = false; }
            if (stopped) return;
            DateTime now = DateTime.UtcNow;
            if ((now - previousSample).TotalSeconds > 8 || now < previousSample) History.Clear();
            previousSample = now;
            Current = sample;
            History.Add(sample);
            if (History.Count > 31) History.RemoveAt(0);
            health.Observe(Pref.LoadAlerts ? sample : null, now);
            Publish(false);
            if (IsCurrent && History.Count > 1) Journal.Record(this);
        }

        internal async void Scan()
        {
            if (stopped || Scanning) return;
            scanStarted = DateTime.UtcNow;
            Scanning = true;
            Publish(false);
            StorageState data;
            try { data = await Task.Run(() => Storage.Read()); }
            catch (Exception) { data = new StorageState { Error = "Не удалось опросить диски. Повторите проверку." }; }
            if (stopped) return;
            LastScan = DateTime.UtcNow;
            StorageData = data;
            if (Pref.Extra.KeepHistory) ReadHistory(data);
            Trends.Observe(data, LastScan);
            Scanning = false;
            Publish(true);
        }

        private async void ReadHistory(StorageState state)
        {
            string group = string.Join("|", state.Disks.Select(d => d.HistoryToken + "/" + d.Size + "/" + d.Number));
            if (group == historyGroup && DateTime.UtcNow >= historyRead &&
                DateTime.UtcNow - historyRead < TimeSpan.FromMinutes(15)) return;
            if (group != historyGroup) Baseline = "";
            historyGroup = group;
            DateTime started = historyRead = DateTime.UtcNow;
            string report = await Task.Run(() => HistoryLog.ForAi(state));
            if (!stopped && started == historyRead && Pref.Extra.KeepHistory) Baseline = report;
        }

        internal void Publish(bool refresh)
        {
            if (!Pref.LoadAlerts) health.Observe(null, DateTime.UtcNow);
            Issues = health.Evaluate(StorageData, Pref.SsdLimit, Pref.HddLimit, Pref.FreeLimit);
            Issues.AddRange(Net.Signals());
            if (StorageData != null)
            {
                Issues.AddRange(Trends.Evaluate(StorageData, Pref.SsdLimit, Pref.HddLimit, Pref.FreeLimit));
                foreach (var d in StorageData.Disks)
                {
                    if (!d.DataUnitsWritten.HasValue) continue;
                    var rating = Endurance.Get(d, Pref);
                    if (rating.Percent >= 90 && !(d.Wear >= Health.WearWarning))
                        Issues.Add(new Issue { Key = "tbw/" + d.Number + "/" + d.Model, Disk = d, Level = 1,
                            Text = Format.Name(d) + " — записано " + rating.Share + " от TBW. Проверьте копию данных и условия гарантии." });
                }
            }
            if (Issues.Count > 1) Issues = Issues.OrderByDescending(i => i.Level).ToList();
            if (Changed != null) Changed(refresh);
        }

        public void Dispose()
        {
            stopped = true;
            Net.Stop();
            timer.Stop();
            timer.Tick -= Tick;
            // Do not block shutdown on a slow performance counter provider.
            if (!sampling) metrics.Dispose();
            else Task.Run(() => metrics.Dispose());
        }
    }

    internal sealed class AlertGate
    {
        private sealed class Sent { internal DateTime At; internal int Level; }
        private readonly Dictionary<string, Sent> sent = new Dictionary<string, Sent>();
        private Dictionary<string, int> active = new Dictionary<string, int>();

        internal List<Issue> NewItems(List<Issue> issues, DateTime now)
        {
            var next = new Dictionary<string, int>();
            var result = new List<Issue>();
            foreach (var issue in issues)
            {
                if (next.ContainsKey(issue.Key)) continue;
                next.Add(issue.Key, issue.Level);
                int prior;
                if (active.TryGetValue(issue.Key, out prior) && prior >= issue.Level) continue;
                Sent last;
                if (sent.TryGetValue(issue.Key, out last) && last.Level >= issue.Level &&
                    now >= last.At && now - last.At < TimeSpan.FromMinutes(30)) continue;
                sent[issue.Key] = new Sent { At = now, Level = issue.Level };
                result.Add(issue);
            }
            active = next;
            return result;
        }
    }
}
