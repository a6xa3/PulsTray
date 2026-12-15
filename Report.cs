using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Puls
{
    internal static class Report
    {
        private const int MaxDisks = 8, MaxVolumes = 12;
        private const string Missing = "н/д";
        private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

        internal static string Data(Monitor m)
        {
            return Data(m.Current, m.History, m.StorageData, m.Issues, m.Pref, m.Trends, m.Net, m.Events,
                m.Pref.Extra.KeepHistory ? m.Baseline : null);
        }

        // Build from allowed values only. Device strings and local issue messages are never copied.
        internal static string Data(Sample now, IList<Sample> history, StorageState state,
            List<Issue> issues, Preferences pref, Trends trends, NetworkWatch network = null, StorageEvents events = null,
            string baseline = null)
        {
            var text = new StringBuilder();
            text.AppendLine("н/д — нет данных. Сигнал 0 — нет оповещения, 1 — внимание, 2 — критический.");
            text.AppendFormat(Culture, "Сейчас ЦП {0}, ОЗУ {1}, активность дисков {2}. Чтение {3}, запись {4}.",
                Percent(now.Cpu), Percent(now.Memory), Percent(now.DiskBusy),
                Speed(now.ReadSpeed), Speed(now.WriteSpeed)).AppendLine();
            var recent = history.Skip(Math.Max(0, history.Count - 31)).ToList();
            text.AppendFormat(Culture, "Среднее по доступным замерам за последнюю минуту · ЦП {0}, ОЗУ {1}.",
                Average(recent.Select(s => s.Cpu)), Average(recent.Select(s => s.Memory))).AppendLine();
            if (pref.LoadAlerts)
                text.AppendFormat(Culture, "Сигнал длительной нагрузки (≥95% в течение минуты) · ЦП {0}, ОЗУ {1}.",
                    Level(issues.Where(i => i.Key == "cpu")), Level(issues.Where(i => i.Key == "memory"))).AppendLine();
            else text.AppendLine("Контроль длительной нагрузки отключён.");
            if (network != null) text.AppendLine(network.ForAi());
            if (events != null) text.AppendLine("Журнал Windows, весь ПК. " + events.ForAi());
            if (!string.IsNullOrEmpty(baseline)) text.AppendLine("Сводка за 7 дней по доступным замерам. " + baseline);
            if (state == null)
                return text.Append("Опрос накопителей ещё не завершён.").ToString();
            if (!String.IsNullOrEmpty(state.Error)) text.AppendLine("Часть данных о дисках недоступна.");
            if (state.Disks.Count > MaxDisks || state.Volumes.Count > MaxVolumes)
                text.AppendLine("Отчёт ограничен первыми 8 накопителями и 12 томами.");

            for (int i = 0; i < Math.Min(MaxDisks, state.Disks.Count); i++)
            {
                Disk d = state.Disks[i];
                string media = d.Media == "SSD" ? "SSD" : d.Media == "HDD" ? "HDD" : "другой";
                text.AppendFormat(Culture, "N{0} · {1} · Windows «{2}» · сигнал {3}. ",
                    i + 1, media, Format.WindowsHealth(d), Level(issues.Where(x => x.Disk == d)));
                text.AppendFormat(Culture, "Температура {0}, порог {1} °C, критическая {2}. ",
                    d.Temperature >= -60 && d.Temperature <= 150 ? d.Temperature.Value.ToString(Culture) + " °C" : Missing,
                    Health.TemperatureLimit(d, pref.SsdLimit, pref.HddLimit),
                    d.CriticalTemperature >= 30 && d.CriticalTemperature <= 125 ? Count(d.CriticalTemperature, " °C") : Missing);
                text.AppendFormat(Culture, "Износ {0}, резерв {1}, порог резерва {2}. Флаги NVMe {3}. ",
                    Count(d.Wear, "%"), Percent(d.AvailableSpare), Percent(d.SpareThreshold), Count(d.CriticalWarning));
                text.AppendFormat(Culture, "Ошибки носителя {0}, неисправленные при чтении {1}, при записи {2}. ",
                    Count(d.MediaErrors), Count(d.ReadErrorsUncorrected), Count(d.WriteErrorsUncorrected));
                text.AppendFormat(Culture, "Некорректные отключения {0}. Всего прочитано {1}, записано {2}.",
                    Count(d.UnsafeShutdowns), Gigabytes(d.DataUnitsRead), Gigabytes(d.DataUnitsWritten)).AppendLine();
                var rate = Endurance.Get(d, pref);
                if (rate.Tbw > 0) text.AppendFormat(Culture, "Ресурс записи {0} ТБ ({1}), использовано {2}. ",
                    rate.Tbw, rate.Manual ? "введено вручную" : "сопоставлено по модели и ёмкости", rate.Share);
                if (d.HostReadCommands != null || d.HostWriteCommands != null)
                    text.AppendFormat(Culture, "Команд чтения {0}, записи {1}. Средний запрос {2} / {3}. Запись за 24 часа наработки {4}. Контроллер занят {5} времени. ",
                        Count(d.HostReadCommands), Count(d.HostWriteCommands),
                        Endurance.RequestSize(d.DataUnitsRead, d.HostReadCommands),
                        Endurance.RequestSize(d.DataUnitsWritten, d.HostWriteCommands),
                        Endurance.Rate(d.DataUnitsWritten, d.PowerOnHours), Endurance.Busy(d));
                if (d.Bus == "NVMe" || d.ErrorLogEntries.HasValue)
                    text.AppendFormat(Culture, "Записей в журнале контроллера {0}. Самый горячий датчик {1}. " +
                        "История нагрева со слов контроллера (мин) — предупреждение {2}, критический {3}. Переходов терморегуляции T1/T2 {4}/{5}.",
                        Count(d.ErrorLogEntries), Format.Temperature(d.HotSensor), Count(d.WarningTempMinutes),
                        Count(d.CriticalTempMinutes), Count(d.ThermalTransitions1), Count(d.ThermalTransitions2));
                text.AppendLine();
            }
            if (state.Volumes.Count > 0) text.AppendFormat(Culture, "Порог свободного места {0}%.", pref.FreeLimit).AppendLine();
            for (int i = 0; i < Math.Min(MaxVolumes, state.Volumes.Count); i++)
            {
                Volume v = state.Volumes[i];
                string free = v.Total == 0 || v.Free > v.Total ? Missing : Percent(100.0 * v.Free / v.Total);
                text.AppendFormat(Culture, "V{0} · диск {1} · свободно {2} · сигнал {3}.", i + 1,
                    Parent(state, v), free, Level(issues.Where(x => x.Volume == v))).AppendLine();
            }
            string changes = trends.ForAi(state);
            if (!String.IsNullOrEmpty(changes)) text.AppendLine("Изменения за время наблюдения").AppendLine(changes);
            return Limit(text.ToString().TrimEnd());
        }

        private static string Level(IEnumerable<Issue> items)
        {
            return items.Select(i => i.Level).Where(n => n == 1 || n == 2).DefaultIfEmpty().Max().ToString(Culture);
        }

        private static string Count(long? value, string unit = "")
        {
            return value >= 0 ? value.Value.ToString(Culture) + unit : Missing;
        }

        private static string Gigabytes(long? units)
        {
            return units >= 0 ? (units.Value * 0.000512m).ToString("0.#", Culture) + " ГБ" : Missing;
        }

        private static string Percent(double? value)
        {
            if (value > 0 && value < 0.1) return "<0.1%";
            return value >= 0 && value <= 100 ? value.Value.ToString("0.#", Culture) + "%" : Missing;
        }

        private static string Speed(double? bytes)
        {
            return bytes >= 0 && bytes <= ulong.MaxValue ? (bytes.Value / 1000000).ToString("0.##", Culture) + " МБ/с" : Missing;
        }

        private static string Average(IEnumerable<double?> samples)
        {
            var values = samples.Where(v => v >= 0 && v <= 100).ToList();
            return values.Count == 0 ? Missing : Percent(values.Average()) + " (" + values.Count.ToString(Culture) + " зам.)";
        }

        private static string Limit(string text)
        {
            const int maxBytes = 12 * 1024;
            const string note = "Часть данных пропущена.";
            if (Encoding.UTF8.GetByteCount(text) < maxBytes) return text;
            var result = new StringBuilder();
            int remaining = maxBytes - Encoding.UTF8.GetByteCount(note);
            foreach (string line in text.Split('\n'))
            {
                remaining -= Encoding.UTF8.GetByteCount(line) + 1;
                if (remaining <= 0) break;
                result.Append(line).Append('\n');
            }
            return result.Append(note).ToString();
        }

        private static bool ValidLetter(string s)
        {
            return s != null && s.Length == 2 && s[0] >= 'A' && s[0] <= 'Z' && s[1] == ':';
        }

        private static IEnumerable<string> Letters(Disk d)
        {
            return (d.Letters ?? "").Split('·').Select(s => s.Trim()).Where(ValidLetter);
        }

        private static string Parent(StorageState state, Volume v)
        {
            if (!ValidLetter(v.Letter)) return Missing;
            int found = -1;
            for (int i = 0; i < state.Disks.Count; i++)
            {
                if (!Letters(state.Disks[i]).Contains(v.Letter)) continue;
                if (i >= MaxDisks || found >= 0) return Missing;
                found = i;
            }
            return found < 0 ? Missing : "N" + (found + 1).ToString(Culture);
        }

        // Local UI only. Never include this lookup in the request or the remote prompt.
        internal static string Legend(StorageState state)
        {
            if (state == null) return "";
            var disks = state.Disks.Take(MaxDisks).Select((d, i) =>
            {
                string names = String.Join(", ", Letters(d));
                if (names.Length == 0) names = d.Number >= 0 ? "диск " + d.Number : Missing;
                return "N" + (i + 1) + " = " + names;
            });
            var volumes = state.Volumes.Take(MaxVolumes).Select((v, i) =>
                "V" + (i + 1) + " = " + (ValidLetter(v.Letter) ? v.Letter : Missing));
            return String.Join(Environment.NewLine, new[] { String.Join(" · ", disks), String.Join(" · ", volumes) }
                .Where(line => line.Length > 0));
        }
    }
}
