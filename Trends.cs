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
        private sealed class Point
        {
            public DateTime At;
            public int? Temp;
            public long? Errors, Unsafe, Hours, Cycles;
            public double Free;
        }

        private sealed class Series : List<Point>
        {
            public Point LastPoint { get { return this[Count - 1]; } }
            public int Minutes { get { return (int)(LastPoint.At - this[0].At).TotalMinutes; } }
            public double Age(Point p) { return (LastPoint.At - p.At).TotalSeconds; }
            public double FreeChange { get { return LastPoint.Free - this[0].Free; } }
            public long? Errors { get { return LastPoint.Errors - this[0].Errors; } }
            public long? Unsafe { get { return LastPoint.Unsafe - this[0].Unsafe; } }

            public void Record(Point p)
            {
                if (Count > 0)
                {
                    var last = LastPoint;
                    double gap = (p.At - last.At).TotalSeconds;
                    // A long gap, backwards clock or counter reset breaks continuity.
                    if (gap < 0 || gap > 360 || p.Hours < last.Hours || p.Cycles < last.Cycles ||
                        p.Errors < last.Errors || p.Unsafe < last.Unsafe ||
                        p.Errors < this[0].Errors || p.Unsafe < this[0].Unsafe) Clear();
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
                    record(Key(d), new Point { At = utc, Temp = d.Temperature, Errors = d.MediaErrors,
                        Unsafe = d.UnsafeShutdowns, Hours = d.PowerOnHours, Cycles = d.PowerCycles });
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

        internal List<Issue> Evaluate(StorageState state, int ssdLimit, int hddLimit, int freeLimit)
        {
            var issues = new List<Issue>();
            if (state == null) return issues;
            foreach (var d in state.Disks)
            {
                Series s = Find(Key(d));
                if (s == null) continue;
                int start = s.ConfirmationStart();
                if (start < 1) continue;
                string name = Format.Name(d);
                if (s.Unsafe > 0 && d.UnsafeShutdowns >= s.LastPoint.Unsafe &&
                    s.Skip(start).All(p => p.Unsafe > s[0].Unsafe))
                    issues.Add(new Issue { Disk = d, Key = "trend/shutdown/" + Key(d), Level = 1,
                        Text = name + " — счётчик некорректных отключений вырос на " + s.Unsafe +
                            ". Проверьте питание диска." });
                // Health already reports absolute temperature limits and media errors.
                int limit = Health.TemperatureLimit(d, ssdLimit, hddLimit);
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
