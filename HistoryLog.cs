using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Puls
{
    // A snapshot is encoded on the dispatcher. Only immutable numbers and hashed
    // tokens cross to the writer. No worker starts until the first eligible sample.
    internal sealed class HistoryLog
    {
        private enum Col
        {
            PulsV1UtcSeconds, Type, Token,
            CpuPct, RamPct, TotalRamB, AvailableRamB, ReadBps, WriteBps, DiskBusyPct, UptimeSec,
            Health, TemperatureC, HotSensorC, SensorCount, WearPct, SparePct, SpareLimitPct,
            CriticalFlags, WarningC, CriticalC, Hours, Cycles, UnsafeShutdowns, MediaErrors,
            ReadErrors, WriteErrors, UnitsRead, UnitsWritten, ReadCommands, WriteCommands,
            BusyMin, ErrorLogEntries, WarningMin, CriticalMin, ThermalCount1, ThermalCount2,
            ThermalSec1, ThermalSec2, DiskSizeB,
            VolumeTotalB, VolumeFreeB,
            LinkUp, LinkBitRate, InBps, OutBps, InBytes, OutBytes, InErrors, OutErrors, Drops,
            SessionInB, SessionOutB, GatewayWindowCount, GatewayWindowLost, GatewayMeanMs, GatewayPeakMs,
            RouterUptimeSec, RouterLoad, RouterRamPct, WanCount, WanUp, WanInB, WanOutB, WanErrors, WanDrops
        }

        private const int MaxFile = 32 * 1024 * 1024;
        private static readonly string[] Fields = Enum.GetNames(typeof(Col));
        private static readonly string Header = String.Join(",", Fields);
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly object Files = new object();
        private volatile bool writing;
        private DateTimeOffset previous;
        internal volatile string Error;

        internal static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Edition.Profile, "History"); }
        }

        internal void Record(Monitor m)
        {
            if (m == null || !m.Pref.Extra.KeepHistory || writing || !m.IsCurrent || m.Current == null) return;
            DateTimeOffset now = DateTimeOffset.Now;
            if (now >= previous && (now - previous).TotalSeconds < 60) return;
            if (!m.Current.Cpu.HasValue && !m.Current.Memory.HasValue &&
                (m.StorageData == null || m.StorageData.Disks.Count + m.StorageData.Volumes.Count == 0)) return;
            previous = now;
            try
            {
                var net = m.Net;
                double age = (now.LocalDateTime - net.DeviceTime).TotalSeconds;
                string text = Capture(now, m.Current, m.StorageData, net.Active,
                    m.Pref.Extra.Ping && net.PingError == null ? net.Replies : null,
                    age >= 0 && age <= 130 ? net.Device : null, m.LastScan);
                writing = true;
                Task.Run(() =>
                {
                    try
                    {
                        if ((DateTimeOffset.Now - now).Duration().TotalSeconds > 60) return;
                        Append(Folder, now, text);
                        Error = null;
                    }
                    catch (Exception) { Error = "Не удалось записать локальную историю."; }
                    finally { writing = false; }
                });
            }
            catch (Exception) { writing = false; Error = "Не удалось подготовить историю."; }
        }

        private static string Token(Disk d, StorageState state)
        {
            if (String.IsNullOrEmpty(d.HistoryToken) ||
                state.Disks.Count(other => other.HistoryToken == d.HistoryToken) != 1) return "";
            return "D" + ExtraPrefs.Hash(d.HistoryToken + "/" + d.Size.ToString(Inv)).Substring(0, 24);
        }

        private static string Number(object value)
        {
            if (value is double)
            {
                double n = (double)value;
                return Double.IsNaN(n) || Double.IsInfinity(n) ? "" : n.ToString("0.###", Inv);
            }
            if (value is long || value is ulong || value is int) return Convert.ToString(value, Inv);
            return "";
        }

        private static long? WanSum(Router device, Func<Wan, long?> field)
        {
            var values = device.Ports.Where(p => p.Up).Select(field).ToList();
            if (values.Count == 0 || values.Any(n => !n.HasValue || n < 0)) return null;
            decimal sum = values.Sum(n => (decimal)n.Value);
            return sum <= Int64.MaxValue ? (long?)sum : null;
        }

        internal static string Capture(DateTimeOffset now, Sample s, StorageState state,
            Link link, IList<long?> replies, Router device, DateTimeOffset? lastScan = null)
        {
            var output = new StringBuilder();
            string stamp = now.ToUnixTimeSeconds().ToString(Inv);
            // Repeated snapshots between slow disk polls are a single SMART observation.
            string diskStamp = (lastScan ?? now).ToUnixTimeSeconds().ToString(Inv);
            Action<int, string, Col, object[]> row = (type, token, start, data) =>
            {
                var cells = new string[Fields.Length];
                cells[0] = type == 2 || type == 3 ? diskStamp : stamp;
                cells[1] = type.ToString(Inv);
                cells[2] = token;
                for (int i = 0; i < data.Length; i++) cells[(int)start + i] = Number(data[i]);
                output.AppendLine(String.Join(",", cells));
            };
            if (state != null)
            {
                int i = 0;
                foreach (var d in state.Disks)
                {
                    string token = Token(d, state);
                    if (token.Length == 0) token = "X" + (++i).ToString(Inv);
                    int health = d.Health == "Healthy" ? 0 : d.Health == "Warning" ? 1 :
                        d.Health == "Unhealthy" ? 2 : -1;
                    row(2, token, Col.Health, new object[] { health, d.Temperature, d.HotSensor, d.SensorCount,
                        d.Wear, d.AvailableSpare, d.SpareThreshold, d.CriticalWarning, d.WarningTemperature,
                        d.CriticalTemperature, d.PowerOnHours, d.PowerCycles, d.UnsafeShutdowns, d.MediaErrors,
                        d.ReadErrorsUncorrected, d.WriteErrorsUncorrected, d.DataUnitsRead, d.DataUnitsWritten,
                        d.HostReadCommands, d.HostWriteCommands, d.ControllerBusyMinutes, d.ErrorLogEntries,
                        d.WarningTempMinutes, d.CriticalTempMinutes, d.ThermalTransitions1, d.ThermalTransitions2,
                        d.ThermalSeconds1, d.ThermalSeconds2, d.Size });
                }
                int n = 0;
                foreach (var v in state.Volumes)
                    row(3, "V" + (++n).ToString(Inv), Col.VolumeTotalB, new object[] { v.Total, v.Free });
            }
            // End every group with current-time rows, even if the latest SMART data is older.
            row(1, "", Col.CpuPct, new object[] { s.Cpu, s.Memory,
                s.TotalRam > 0 ? (ulong?)s.TotalRam : null, s.TotalRam > 0 ? (ulong?)s.AvailableRam : null,
                s.ReadSpeed, s.WriteSpeed, s.DiskBusy, (long)s.Uptime.TotalSeconds });
            if (link != null)
            {
                var probes = link.Up && replies != null && replies.Count > 0 ? replies : null;
                string token = "L" + ExtraPrefs.Hash("link-v1/" + link.Id).Substring(0, 24);
                row(4, token, Col.LinkUp, new object[] { link.Up ? 1 : 0, link.LinkSpeed, link.Download,
                    link.Upload, link.Received, link.Sent, link.ReceiveErrors, link.SendErrors, link.Discards,
                    link.SessionReceived, link.SessionSent, probes == null ? (int?)null : probes.Count,
                    probes == null ? (int?)null : probes.Count(n => !n.HasValue),
                    probes == null ? (double?)null : probes.Average(), probes == null ? (long?)null : probes.Max() });
            }
            if (device != null && device.Ok)
                row(5, "", Col.RouterUptimeSec, new object[] {
                    device.Uptime.HasValue ? (long?)device.Uptime.Value.TotalSeconds : null, device.Load,
                    device.Memory, device.Ports.Count, device.Ports.Count(p => p.Up),
                    WanSum(device, p => p.Received), WanSum(device, p => p.Sent),
                    WanSum(device, p => p.Errors), WanSum(device, p => p.Discards) });
            return output.ToString();
        }

        private static string FileName(DateTime day) { return "puls-v1-" + day.ToString("yyyyMMdd", Inv) + ".csv"; }

        private static void CheckFolder(string root)
        {
            if (!Path.IsPathRooted(root)) throw new IOException();
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
        }

        private static bool IsLink(string file)
        {
            return (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0;
        }

        private static bool IsHistory(Stream stream)
        {
            if (stream.Length < Header.Length + 2) return false;
            var bytes = new byte[Header.Length + 2];
            return stream.Read(bytes, 0, bytes.Length) == bytes.Length &&
                Encoding.ASCII.GetString(bytes) == Header + "\r\n";
        }

        private static void Prune(string root, DateTime today)
        {
            foreach (string file in Directory.EnumerateFiles(root, "puls-v1-????????.csv", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                DateTime day;
                if (name.Length != 20 || !DateTime.TryParseExact(name.Substring(8, 8), "yyyyMMdd",
                    Inv, DateTimeStyles.None, out day) || name != FileName(day) ||
                    day >= today.AddDays(-6) || IsLink(file)) continue;
                using (var stream = File.OpenRead(file)) if (!IsHistory(stream)) continue;
                if (!IsLink(file)) File.Delete(file);
            }
        }

        private static void Append(string root, DateTimeOffset now, string snapshot)
        {
            lock (Files)
            {
                CheckFolder(root);
                Directory.CreateDirectory(root);
                CheckFolder(root);
                string file = Path.Combine(root, FileName(now.Date));
                bool exists = File.Exists(file);
                if (exists && IsLink(file)) throw new IOException();
                using (var stream = new FileStream(file, exists ? FileMode.Open : FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.Read))
                {
                    if (exists && !IsHistory(stream)) throw new IOException();
                    if (stream.Length + snapshot.Length > MaxFile) throw new IOException();
                    string prefix = exists ? "" : Header + "\r\n";
                    if (exists)
                    {
                        // A restart (including an administrator handoff) must not duplicate
                        // the last minute. Inspect only the bounded tail, never the full file.
                        var tail = new byte[(int)Math.Min(4096, stream.Length)];
                        stream.Seek(-tail.Length, SeekOrigin.End);
                        int size = stream.Read(tail, 0, tail.Length);
                        string end = Encoding.ASCII.GetString(tail, 0, size);
                        if (!end.EndsWith("\n", StringComparison.Ordinal)) prefix = "\r\n";
                        string last = end.TrimEnd('\r', '\n');
                        int start = last.LastIndexOf('\n') + 1;
                        int comma = last.IndexOf(',', start);
                        long stamp;
                        if (comma > start && Int64.TryParse(last.Substring(start, comma - start),
                            NumberStyles.None, Inv, out stamp) && stamp <= now.ToUnixTimeSeconds() &&
                            now.ToUnixTimeSeconds() - stamp < 60) return;
                    }
                    byte[] data = Encoding.ASCII.GetBytes(prefix + snapshot);
                    stream.Seek(0, SeekOrigin.End);
                    stream.Write(data, 0, data.Length);
                }
                Prune(root, now.Date);
            }
        }

        internal static string Summary(StorageState state, int days)
        {
            try { return Summarize(Folder, state, days, DateTimeOffset.Now); }
            catch (Exception) { return "Не удалось прочитать локальную историю."; }
        }

        internal static string ForAi(StorageState state)
        {
            try { return ReadWindow(Folder, state, 7, DateTimeOffset.Now, true); }
            catch (Exception) { return ""; }
        }

        private static double? Peak(string field, double? previous, int min, int max)
        {
            double n;
            return Double.TryParse(field, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                Inv, out n) && n >= min && n <= max && (!previous.HasValue || n > previous) ? n : previous;
        }

        private sealed class Totals
        {
            private static readonly Col[] Watched = { Col.Hours, Col.Cycles, Col.MediaErrors, Col.UnsafeShutdowns,
                Col.ReadErrors, Col.WriteErrors, Col.UnitsRead, Col.UnitsWritten, Col.ReadCommands, Col.WriteCommands,
                Col.ErrorLogEntries, Col.WarningMin, Col.CriticalMin };
            private readonly Dictionary<Col, long> first = new Dictionary<Col, long>();
            private readonly Dictionary<Col, long> last = new Dictionary<Col, long>();
            private readonly HashSet<Col> comparable = new HashSet<Col>();
            private double? hot, sensor;
            private bool reset;
            private long time, since;
            private int count;

            public void Add(long at, string[] fields)
            {
                if (at <= time) return;
                foreach (var key in Watched)
                {
                    long value, old;
                    if (last.TryGetValue(key, out old) &&
                        Int64.TryParse(fields[(int)key], NumberStyles.None, Inv, out value) && value < old)
                    {
                        first.Clear(); last.Clear(); comparable.Clear(); hot = sensor = null;
                        count = 0;
                        reset = true;
                        break;
                    }
                }
                bool measured = false;
                foreach (var key in Watched)
                {
                    long value;
                    if (!Int64.TryParse(fields[(int)key], NumberStyles.None, Inv, out value)) continue;
                    measured = true;
                    if (!first.ContainsKey(key)) first[key] = value;
                    else comparable.Add(key);
                    last[key] = value;
                }
                if (!measured && !Peak(fields[(int)Col.TemperatureC], null, -60, 150).HasValue &&
                    !Peak(fields[(int)Col.HotSensorC], null, -60, 150).HasValue) return;
                hot = Peak(fields[(int)Col.TemperatureC], hot, -60, 150);
                sensor = Peak(fields[(int)Col.HotSensorC], sensor, -60, 150);
                if (count++ == 0) since = at;
                time = at;
            }

            private long? Change(Col key)
            {
                return comparable.Contains(key) ? last[key] - first[key] : (long?)null;
            }

            private decimal? Gigabytes(Col key) { return Change(key) * 0.000512m; }

            public string Numeric()
            {
                if (count == 0) return "";
                var values = new List<string> { "samples=" + count.ToString(Inv) };
                if (time > since) values.Add("spanSec=" + (time - since).ToString(Inv));
                if (hot.HasValue) values.Add("maxC=" + hot.Value.ToString(Inv));
                if (sensor.HasValue) values.Add("maxSensorC=" + sensor.Value.ToString(Inv));
                if (reset || comparable.Count > 0) values.Add("reset=" + (reset ? "1" : "0"));
                Action<string, decimal?> add = (name, value) => {
                    if (value.HasValue) values.Add(name + "=" + value.Value.ToString("0.######", Inv));
                };
                add("mediaDelta", Change(Col.MediaErrors));
                add("unsafeDelta", Change(Col.UnsafeShutdowns));
                add("readErrorsDelta", Change(Col.ReadErrors));
                add("writeErrorsDelta", Change(Col.WriteErrors));
                add("readGB", Gigabytes(Col.UnitsRead));
                add("writtenGB", Gigabytes(Col.UnitsWritten));
                add("logDelta", Change(Col.ErrorLogEntries));
                add("warnMinDelta", Change(Col.WarningMin));
                add("criticalMinDelta", Change(Col.CriticalMin));
                return String.Join(" ", values);
            }

            public string Describe()
            {
                var stats = new List<string>();
                if (reset) stats.Add("после сброса счётчиков");
                if (count == 1) stats.Add("один замер");
                if (hot.HasValue) stats.Add("пик " + hot + " °C");
                var read = Gigabytes(Col.UnitsRead);
                var written = Gigabytes(Col.UnitsWritten);
                if (read.HasValue) stats.Add("прочитано " + read.Value.ToString("0.######") + " ГБ");
                if (written.HasValue) stats.Add("записано " + written.Value.ToString("0.######") + " ГБ");
                var reads = Change(Col.ReadCommands);
                var writes = Change(Col.WriteCommands);
                if (reads.HasValue || writes.HasValue)
                    stats.Add("команд чт./зап. " + Format.Count(reads) + " / " + Format.Count(writes));
                Action<Col, string> add = (key, label) => {
                    var delta = Change(key);
                    if (delta.HasValue) stats.Add(label + " +" + delta);
                };
                add(Col.MediaErrors, "ошибки носителя");
                add(Col.ReadErrors, "ошибки чтения");
                add(Col.WriteErrors, "ошибки записи");
                add(Col.UnsafeShutdowns, "нештатные отключения");
                add(Col.ErrorLogEntries, "записи журнала NVMe");
                add(Col.WarningMin, "нагрев выше порога, мин");
                add(Col.CriticalMin, "критический нагрев, мин");
                return stats.Count == 0 ? "мало данных" : String.Join(" · ", stats);
            }
        }

        private static string Summarize(string root, StorageState state, int days, DateTimeOffset now)
        {
            return ReadWindow(root, state, days, now, false);
        }

        // Stream bounded rows. An untrusted, oversized line must never cause a large
        // allocation. Ignore incomplete final rows and non-sensor records.
        private static IEnumerable<string[]> Rows(Stream stream)
        {
            byte[] block = new byte[16384], line = new byte[2048];
            int n, used = 0;
            while ((n = stream.Read(block, 0, block.Length)) > 0)
                for (int i = 0; i < n; i++)
                {
                    byte b = block[i];
                    if (b == 10)
                    {
                        if (used > 0 && used < line.Length)
                        {
                            int comma = Array.IndexOf(line, (byte)',', 0, used);
                            if (comma > 0 && comma + 2 < used && (line[comma + 1] == '1' || line[comma + 1] == '2'))
                                yield return Encoding.ASCII.GetString(line, 0, used).Split(',');
                        }
                        used = 0;
                    }
                    else if (b != 13 && used < line.Length) line[used++] = b;
                }
        }

        private static string ReadWindow(string root, StorageState state, int days, DateTimeOffset now, bool ai)
        {
            days = days == 1 ? 1 : 7;
            CheckFolder(root);
            var totals = new Dictionary<string, Totals>();
            var labels = new List<KeyValuePair<string, Totals>>();
            if (state != null)
                foreach (var disk in state.Disks)
                {
                    if (ai && labels.Count >= 8) break;
                    string token = Token(disk, state);
                    string label = ai ? "N" + (labels.Count + 1).ToString(Inv) :
                        !String.IsNullOrWhiteSpace(disk.Letters) ? disk.Letters :
                        "Накопитель " + (labels.Count + 1);
                    var group = token.Length > 0 ? new Totals() : null;
                    if (group != null) totals[token] = group;
                    labels.Add(new KeyValuePair<string, Totals>(label, group));
                }
            int count = 0;
            double? cpu = null, ram = null;
            DateTime day = now.Date.AddDays(1 - days);
            TimeSpan offset = now.Offset == TimeZoneInfo.Local.GetUtcOffset(now) ?
                TimeZoneInfo.Local.GetUtcOffset(day) : now.Offset;
            long start = new DateTimeOffset(day, offset).ToUnixTimeSeconds();
            long end = now.ToUnixTimeSeconds(), lastSystem = 0;
            for (int i = days - 1; i >= 0; i--)
            {
                string file = Path.Combine(root, FileName(now.Date.AddDays(-i)));
                lock (Files)
                {
                    if (!File.Exists(file) || IsLink(file)) continue;
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (stream.Length > MaxFile || !IsHistory(stream)) continue;
                        foreach (string[] cells in Rows(stream))
                        {
                            long time;
                            if (cells.Length != Fields.Length || !Int64.TryParse(cells[0], NumberStyles.None,
                                Inv, out time) || time < start || time > end) continue;
                            if (cells[1] == "1" && time > lastSystem)
                            {
                                lastSystem = time;
                                count++;
                                cpu = Peak(cells[(int)Col.CpuPct], cpu, 0, 100);
                                ram = Peak(cells[(int)Col.RamPct], ram, 0, 100);
                            }
                            Totals disk;
                            if (cells[1] == "2" && totals.TryGetValue(cells[2], out disk)) disk.Add(time, cells);
                        }
                    }
                }
            }
            if (ai)
            {
                if (count == 0) return "";
                string header = "historyDays=" + days.ToString(Inv) + " samples=" + count.ToString(Inv);
                if (cpu.HasValue) header += " cpuMaxPct=" + cpu.Value.ToString("0.#", Inv);
                if (ram.HasValue) header += " ramMaxPct=" + ram.Value.ToString("0.#", Inv);
                var numeric = new List<string> { header };
                foreach (var pair in labels)
                {
                    string stats = pair.Value == null ? "" : pair.Value.Numeric();
                    if (stats.Length > 0) numeric.Add(pair.Key + " " + stats);
                }
                return String.Join("\n", numeric);
            }
            if (count == 0) return "За выбранный период ещё нет замеров.";
            var lines = new List<string> {
                (days == 1 ? "Сегодня" : "За 7 дней") + " · замеров " + count,
                "Пиковая нагрузка · ЦП " + Format.Percent(cpu) + " · память " + Format.Percent(ram)
            };
            foreach (var pair in labels)
                lines.Add(pair.Key + " · " + (pair.Value == null ? "нет устойчивой привязки" : pair.Value.Describe()));
            return String.Join(Environment.NewLine, lines);
        }
    }
}
