using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Puls
{
    // The dispatcher owns this rolling history. No samples or device keys are written to disk.
    internal sealed class Trends
    {
        private const double GiB = 1073741824.0;
        private enum Counter
        {
            Reads, Writes, UnitsRead, UnitsWritten, Busy, Log,
            Warning, Critical, Enter1, Enter2, Seconds1, Seconds2, Count
        }

        private sealed class Point
        {
            public DateTime At;
            public int? Temp;
            public long? Errors, Unsafe, Hours, Cycles;
            public double Free;
            public bool TemperatureFlag;
            public long?[] Counters;

            public static Point FromDisk(Disk d, DateTime utc)
            {
                var counters = new long?[(int)Counter.Count];
                counters[(int)Counter.Reads] = d.HostReadCommands;
                counters[(int)Counter.Writes] = d.HostWriteCommands;
                counters[(int)Counter.UnitsRead] = d.DataUnitsRead;
                counters[(int)Counter.UnitsWritten] = d.DataUnitsWritten;
                counters[(int)Counter.Busy] = d.ControllerBusyMinutes;
                counters[(int)Counter.Log] = d.ErrorLogEntries;
                counters[(int)Counter.Warning] = d.WarningTempMinutes;
                counters[(int)Counter.Critical] = d.CriticalTempMinutes;
                counters[(int)Counter.Enter1] = d.ThermalTransitions1;
                counters[(int)Counter.Enter2] = d.ThermalTransitions2;
                counters[(int)Counter.Seconds1] = d.ThermalSeconds1;
                counters[(int)Counter.Seconds2] = d.ThermalSeconds2;
                for (int i = 0; i < counters.Length; i++)
                    if (counters[i] < 0) counters[i] = null;
                return new Point { At = utc, Temp = d.Temperature, Errors = d.MediaErrors,
                    Unsafe = d.UnsafeShutdowns, Hours = d.PowerOnHours, Cycles = d.PowerCycles,
                    TemperatureFlag = (d.CriticalWarning.GetValueOrDefault() & 2) != 0, Counters = counters };
            }
        }

        private sealed class Series : List<Point>
        {
            public Point LastPoint { get { return this[Count - 1]; } }
            public int Minutes { get { return (int)(LastPoint.At - this[0].At).TotalMinutes; } }
            public double Age(Point p) { return (LastPoint.At - p.At).TotalSeconds; }
            public double FreeChange { get { return LastPoint.Free - this[0].Free; } }
            public long? Errors { get { return LastPoint.Errors - this[0].Errors; } }
            public long? Unsafe { get { return LastPoint.Unsafe - this[0].Unsafe; } }

            private bool Rewound(Point p)
            {
                if (p.Counters == null) return false;
                for (int i = 0; i < p.Counters.Length; i++)
                    if (p.Counters[i] < LastPoint.Counters[i]) return true;
                return false;
            }

            // After a missing I/O reading, compare only consecutive samples with the same coverage.
            public int IoStart()
            {
                for (int i = Count - 2; i >= 0; i--)
                    for (int n = (int)Counter.Reads; n <= (int)Counter.UnitsWritten; n++)
                        if (LastPoint.Counters[n].HasValue && !this[i].Counters[n].HasValue) return i + 1;
                return 0;
            }

            public long? Delta(Counter counter, int first)
            {
                if (first < 0 || first >= Count - 1) return null;
                int n = (int)counter;
                // Never interpolate a missing value or turn a reset into a large unsigned jump.
                for (int i = first; i < Count; i++)
                    if (!this[i].Counters[n].HasValue) return null;
                long? delta = LastPoint.Counters[n] - this[first].Counters[n];
                if (delta < 0) return null;
                double seconds = Age(this[first]);
                if ((counter == Counter.Busy || counter == Counter.Warning || counter == Counter.Critical) &&
                    delta > Math.Ceiling(seconds / 60)) return null;
                if ((counter == Counter.Seconds1 || counter == Counter.Seconds2) &&
                    delta > Math.Ceiling(seconds)) return null;
                return delta;
            }

            public void Record(Point p)
            {
                if (Count > 0)
                {
                    var last = LastPoint;
                    double gap = (p.At - last.At).TotalSeconds;
                    // A long gap, backwards clock or counter reset breaks continuity.
                    if (gap < 0 || gap > 360 || p.Hours < last.Hours || p.Cycles < last.Cycles ||
                        p.Errors < last.Errors || p.Unsafe < last.Unsafe ||
                        p.Errors < this[0].Errors || p.Unsafe < this[0].Unsafe || Rewound(p)) Clear();
                    else
                    {
                        RemoveAll(x => (p.At - x.At).TotalMinutes > 60);
                        if (gap < 30) return;
                    }
                }
                Add(p);
            }

            // Confirm for a full minute, even at the 30-second polling setting.
            public int ConfirmationStart()
            {
                return FindLastIndex(p => Age(p) >= 60);
            }
        }

        private Dictionary<string, Series> history = new Dictionary<string, Series>();
        private static string Key(Disk d) { return "d/" + d.Number + "/" + d.Size + "/" + d.Model; }
        private static string Key(Volume v) { return "v/" + v.Letter + "/" + v.Total; }
        private Series Find(string key)
        {
            Series s;
            return history.TryGetValue(key, out s) ? s : null;
        }

        internal void Observe(StorageState state, DateTime utc)
        {
            var next = new Dictionary<string, Series>();
            Action<string, Point> record = (key, p) =>
            {
                if (next.ContainsKey(key)) { next[key] = null; return; }
                var s = Find(key) ?? new Series();
                s.Record(p);
                next.Add(key, s);
            };
            if (state != null)
            {
                foreach (var d in state.Disks)
                    record(Key(d), Point.FromDisk(d, utc));
                foreach (var v in state.Volumes)
                    if (v.Total > 0 && v.Free <= v.Total)
                        record(Key(v), new Point { At = utc, Free = v.Free / GiB });
            }
            history = next; // Disconnected devices and ambiguous identities never share history.
        }

        internal List<Issue> Evaluate(StorageState state, int ssdLimit, int hddLimit)
        {
            return Evaluate(state, ssdLimit, hddLimit, 10);
        }

        private static string ThermalNotice(Series s, int limit)
        {
            // Report recent controller events only. An absolute alarm already covers its interval.
            int first = s.FindLastIndex(p => s.Age(p) > 900 || p.Temp >= limit || p.TemperatureFlag) + 1;
            if (first >= s.Count - 1) return null;
            long? critical = s.Delta(Counter.Critical, first), warning = s.Delta(Counter.Warning, first);
            if (critical > 0) return "время критического нагрева выросло на " + critical + " мин";
            if (warning > 0) return "время в зоне температурного предупреждения выросло на " + warning + " мин";
            // NVMe thermal management is not proof of reduced throughput. Keep the two stages separate.
            long? second = s.Delta(Counter.Seconds2, first), initial = s.Delta(Counter.Seconds1, first);
            if (second >= 60 && s.Delta(Counter.Enter2, first) > 0)
                return "контроллер включал терморегулирование T2 на " + second + " с";
            if (initial >= 60 && s.Delta(Counter.Enter1, first) > 0)
                return "контроллер включал терморегулирование T1 на " + initial + " с";
            return null;
        }

        internal List<Issue> Evaluate(StorageState state, int ssdLimit, int hddLimit, int freeLimit)
        {
            var issues = new List<Issue>();
            if (state == null) return issues;
            foreach (var d in state.Disks)
            {
                Series s = Find(Key(d));
                if (s == null) continue;
                int start = s.ConfirmationStart();
                string name = Format.Name(d);
                if (start >= 1 && s.Unsafe > 0 && d.UnsafeShutdowns >= s.LastPoint.Unsafe &&
                    s.Skip(start).All(p => p.Unsafe > s[0].Unsafe))
                    issues.Add(new Issue { Disk = d, Key = "trend/shutdown/" + Key(d), Level = 1,
                        Text = name + " — счётчик некорректных отключений вырос на " + s.Unsafe +
                            ". Проверьте питание диска." });
                // Health already reports absolute temperature limits and media errors.
                int limit = Health.TemperatureLimit(d, ssdLimit, hddLimit);
                if (d.Temperature >= limit || (d.CriticalWarning.GetValueOrDefault() & 2) != 0) continue;
                string notice = ThermalNotice(s, limit);
                if (notice != null)
                {
                    issues.Add(new Issue { Disk = d, Key = "trend/thermal/" + Key(d), Level = 1,
                        Text = name + " — " + notice + ". Проверьте охлаждение." });
                    continue;
                }
                if (start < 1) continue;
                if (s.Minutes < 5 || !(d.Temperature >= limit - 10 && d.Temperature < limit)) continue;
                var earlier = s.Take(start).Where(p => s.Age(p) <= 1800 && p.Temp.HasValue).ToList();
                if (earlier.Count < 3 || s.Age(earlier[0]) < 300) continue;
                int baseline = earlier.Select(p => p.Temp.Value).OrderBy(t => t).ElementAt(earlier.Count / 2);
                int trigger = Math.Max(limit - 10, baseline + (d.Media == "HDD" ? 8 : 12));
                if (d.Temperature >= trigger && s.Skip(start).All(p => p.Temp >= trigger && p.Temp < limit))
                    issues.Add(new Issue { Disk = d, Key = "trend/heat/" + Key(d), Level = 1,
                        Text = name + " — температура выросла с " + baseline + " до " +
                            d.Temperature + " °C и держится выше обычной. Проверьте нагрузку." });
            }
            foreach (var v in state.Volumes)
            {
                Series s = Find(Key(v));
                if (s == null || s.Minutes < 5 || v.Total == 0 || v.Free > v.Total ||
                    100.0 * v.Free / v.Total <= Math.Max(3, freeLimit)) continue;
                int start = s.ConfirmationStart();
                var before = s.FirstOrDefault(p => s.Age(p) <= 16 * 60);
                if (start < 1 || before == null || s.Age(before) < 300) continue;
                double loss = before.Free - v.Free / GiB;
                // Require both a substantial absolute loss and a notable share of free space.
                double minimum = Math.Max(10, before.Free * 0.15);
                if (loss >= minimum && s.Skip(start).All(p => before.Free - p.Free >= minimum))
                    issues.Add(new Issue { Volume = v, Key = "trend/space/" + v.Letter, Level = 1,
                        Text = "На " + v.Letter + " за " + (int)(s.Age(before) / 60) + " мин стало на " +
                            loss.ToString("0.#") + " ГиБ меньше свободного места. Проверьте запись файлов." });
            }
            return issues;
        }

        private static void Activity(List<string> lines, string title, long? commands, long? units)
        {
            if (!commands.HasValue && !units.HasValue) return;
            // Each data unit represents 1,000 blocks of 512 bytes, rounded up by the controller.
            string volume = units.HasValue ? (units > 0 ? "≈" : "") + Format.Amount(units.Value * 512000.0) : "—";
            lines.Add(title + "  ·  " + (commands.HasValue ? Format.Count(commands, " оп.") : "—") + "  ·  " + volume);
        }

        internal string DiskSummary(Disk disk)
        {
            Series s = disk == null ? null : Find(Key(disk));
            if (s == null || s.Count < 2) return "";
            int first = s.IoStart();
            var lines = new List<string>();
            Activity(lines, "Чтение", s.Delta(Counter.Reads, first), s.Delta(Counter.UnitsRead, first));
            Activity(lines, "Запись", s.Delta(Counter.Writes, first), s.Delta(Counter.UnitsWritten, first));
            Action<Counter, string, string> eventLine = (key, title, unit) => {
                long? n = s.Delta(key, first);
                if (n > 0) lines.Add(title + "  ·  +" + Format.Count(n, unit));
            };
            eventLine(Counter.Busy, "Занятость контроллера", " мин");
            eventLine(Counter.Log, "Записей в журнале ошибок NVMe", "");
            eventLine(Counter.Warning, "Нагрев до уровня предупреждения", " мин");
            eventLine(Counter.Critical, "Критический нагрев", " мин");
            eventLine(Counter.Enter1, "Переходов в режим T1", "");
            eventLine(Counter.Seconds1, "Время в режиме T1", " с");
            eventLine(Counter.Enter2, "Переходов в режим T2", "");
            eventLine(Counter.Seconds2, "Время в режиме T2", " с");
            if (lines.Count == 0) return "";
            int seconds = (int)s.Age(s[first]);
            lines.Insert(0, "За " + (seconds >= 60 ? (seconds / 60) + " мин" : seconds + " с"));
            return String.Join(Environment.NewLine, lines);
        }

        internal string Summary(StorageState state)
        {
            if (state == null || history.Count == 0) return "Ожидаю данные о дисках.";
            var lines = new List<string>();
            foreach (var d in state.Disks)
            {
                Series s = Find(Key(d));
                if (s == null) continue;
                if (s.Errors > 0) lines.Add(Format.Name(d) + "  ·  новых ошибок носителя " + s.Errors);
                if (s.Unsafe > 0) lines.Add(Format.Name(d) + "  ·  некорректных отключений +" + s.Unsafe);
            }
            int afterCounters = lines.Count;
            foreach (var d in state.Disks)
            {
                Series s = Find(Key(d));
                if (s == null || s.Minutes < 5 || !s.LastPoint.Temp.HasValue) continue;
                int? low = s.Min(p => p.Temp), high = s.Max(p => p.Temp);
                lines.Add(Format.Name(d) + "  ·  " + low + (low == high ? "" : "–" + high) +
                    " °C за " + s.Minutes + " мин");
            }
            foreach (var v in state.Volumes)
            {
                Series s = Find(Key(v));
                if (s == null || s.Minutes < 5) continue;
                string delta = Math.Abs(s.FreeChange) < 0.05 ? "место почти без изменений" :
                    "свободно на " + Math.Abs(s.FreeChange).ToString("0.#") + " ГиБ " +
                    (s.FreeChange < 0 ? "меньше" : "больше");
                string line = v.Letter + "  ·  " + delta + " за " + s.Minutes + " мин";
                if (Math.Abs(s.FreeChange) >= 1) lines.Insert(afterCounters, line);
                else lines.Add(line);
            }
            if (lines.Count > 0) return String.Join(Environment.NewLine, lines.Take(3));
            int minutes = history.Values.Where(s => s != null).Select(s => s.Minutes).DefaultIfEmpty().Max();
            return minutes < 5 ? "Наблюдаю за дисками · " + minutes + " из 5 мин" :
                "Недостаточно данных для сравнения.";
        }

        // Whitelist positional labels and numeric deltas only. No local keys, names or dates.
        internal string ForAi(StorageState state)
        {
            if (state == null) return "";
            var lines = new List<string>();
            for (int i = 0; i < Math.Min(8, state.Disks.Count); i++)
            {
                Series s = Find(Key(state.Disks[i]));
                if (s == null || s.Minutes < 1) continue;
                var values = new List<string>();
                if (s.LastPoint.Temp.HasValue)
                {
                    values.Add("minC=" + s.Min(p => p.Temp).Value.ToString(CultureInfo.InvariantCulture));
                    values.Add("maxC=" + s.Max(p => p.Temp).Value.ToString(CultureInfo.InvariantCulture));
                    if (s[0].Temp.HasValue) values.Add("deltaC=" +
                        (s.LastPoint.Temp.Value - s[0].Temp.Value).ToString(CultureInfo.InvariantCulture));
                }
                if (s.Errors.HasValue) values.Add("mediaDelta=" + s.Errors.Value.ToString(CultureInfo.InvariantCulture));
                if (s.Unsafe.HasValue) values.Add("unsafeDelta=" + s.Unsafe.Value.ToString(CultureInfo.InvariantCulture));
                int first = s.IoStart();
                var activity = new List<string>();
                Action<Counter, string> add = (counter, label) => {
                    long? n = s.Delta(counter, first);
                    if (n == null || (n == 0 && counter > Counter.UnitsWritten)) return;
                    string number = (counter == Counter.UnitsRead || counter == Counter.UnitsWritten) ?
                        (n.Value * 0.512m).ToString("0.###", CultureInfo.InvariantCulture) :
                        n.Value.ToString(CultureInfo.InvariantCulture);
                    activity.Add(label + "=" + number);
                };
                add(Counter.Reads, "readOps");
                add(Counter.Writes, "writeOps");
                add(Counter.UnitsRead, "readMB");
                add(Counter.UnitsWritten, "writeMB");
                add(Counter.Busy, "busyMin");
                add(Counter.Log, "logDelta");
                add(Counter.Warning, "warnMin");
                add(Counter.Critical, "criticalMin");
                add(Counter.Enter1, "t1Events");
                add(Counter.Enter2, "t2Events");
                add(Counter.Seconds1, "t1Sec");
                add(Counter.Seconds2, "t2Sec");
                if (activity.Count > 0)
                {
                    values.Add("intervalSec=" + ((int)s.Age(s[first])).ToString(CultureInfo.InvariantCulture));
                    values.AddRange(activity);
                }
                if (values.Count > 0) lines.Add("N" + (i + 1) + " minutes=" + s.Minutes +
                    " " + String.Join(" ", values));
            }
            for (int i = 0; i < Math.Min(12, state.Volumes.Count); i++)
            {
                Series s = Find(Key(state.Volumes[i]));
                if (s == null || s.Minutes < 1) continue;
                lines.Add("V" + (i + 1) + " minutes=" + s.Minutes + " deltaFreeGiB=" +
                    s.FreeChange.ToString("0.##", CultureInfo.InvariantCulture));
            }
            return String.Join("\n", lines);
        }
    }
}
