using System;
using System.Collections.Generic;
using System.Linq;

namespace Puls
{
    internal sealed class Issue
    {
        public string Key, Text;
        public int Level;
        public Disk Disk;
        public Volume Volume;
    }

    internal sealed class Health
    {
#if MANAGED_TRAY || FLEET_AGENT
        // Corporate PCs: the disk is replaced while it still works, so there is no warning step.
        internal const int WearWarning = 61, WearCritical = 61;
#else
        internal const int WearWarning = 90, WearCritical = 100;
#endif
        private readonly Load cpu = new Load();
        private readonly Load memory = new Load();

        private sealed class Load
        {
            private DateTime? started, previous;
            internal bool Active;
            internal double Value;

            internal void Observe(double? value, DateTime now)
            {
                if (!previous.HasValue || now < previous.Value || (now - previous.Value).TotalSeconds > 30)
                {
                    Active = false;
                    started = null;
                }
                previous = now;
                if (!(value >= 0 && value <= 100) || value < (Active ? 90 : 95))
                {
                    Active = false;
                    started = null;
                    return;
                }
                Value = value.Value;
                if (!started.HasValue) started = now;
                Active = (now - started.Value).TotalSeconds >= 60;
            }
        }

        internal void Observe(Sample sample, DateTime utcNow)
        {
            cpu.Observe(sample == null ? null : sample.Cpu, utcNow);
            memory.Observe(sample == null ? null : sample.Memory, utcNow);
        }

        internal List<Issue> Evaluate(StorageState storage, int ssdLimit, int hddLimit, int freeLimit)
        {
            var result = new List<Issue>();
            if (storage != null)
            {
                foreach (Disk disk in storage.Disks)
                    CheckDisk(result, disk, TemperatureLimit(disk, ssdLimit, hddLimit));
                foreach (Volume volume in storage.Volumes)
                {
                    if (volume.Total == 0 || volume.Free > volume.Total) continue;
                    double free = 100.0 * volume.Free / volume.Total;
                    if (free > Math.Max(3, freeLimit)) continue;
                    string percent = free > 0 && free < 0.1 ? "<0,1" : free.ToString("0.#");
                    result.Add(new Issue { Key = "free/" + volume.Letter, Level = free <= 3 ? 2 : 1,
                        Text = "На " + volume.Letter + " свободно " + percent + "%. Освободите место.",
                        Volume = volume });
                }
            }
            if (cpu.Active)
                result.Add(new Issue { Key = "cpu", Level = 1,
                    Text = "Загрузка ЦП " + cpu.Value.ToString("0") + "%. Проверьте процессы в диспетчере задач." });
            if (memory.Active)
                result.Add(new Issue { Key = "memory", Level = 1,
                    Text = "Занято " + memory.Value.ToString("0") + "% памяти. Закройте лишние приложения." });
            return result.OrderByDescending(i => i.Level).ToList();
        }

        // Ignore missing, reserved or implausible controller thresholds.
        private static bool ValidLimit(int? temperature)
        {
            return temperature >= 30 && temperature <= 125;
        }

        internal static int TemperatureLimit(Disk d, int ssdLimit, int hddLimit)
        {
            int limit = d.Media == "HDD" ? hddLimit : ssdLimit;
            if (ValidLimit(d.WarningTemperature)) limit = Math.Min(limit, d.WarningTemperature.Value);
            if (ValidLimit(d.CriticalTemperature)) limit = Math.Min(limit, d.CriticalTemperature.Value);
            return limit;
        }

        private static void CheckDisk(List<Issue> result, Disk d, int limit)
        {
            string label = !String.IsNullOrWhiteSpace(d.Letters) ? d.Letters : d.Model;
            if (String.IsNullOrWhiteSpace(label)) label = d.Number >= 0 ? "Диск " + d.Number : "Диск";
            string id = d.Number >= 0 ? d.Number.ToString() : d.Model + "/" + d.Letters;
            Action<string, int, string> add = (key, level, text) =>
                result.Add(new Issue { Key = "disk/" + id + "/" + key, Level = level,
                    Text = label + " — " + text, Disk = d });

            if (d.Health == "Unhealthy")
                add("health", 2, "Windows сообщает о неисправности. Скопируйте важные данные.");
            else if (d.Health == "Warning")
                add("health", 1, "Windows предупреждает о проблеме с диском. Проверьте резервную копию.");

            if (d.CriticalWarning > 0)
                add("nvme", 2, "предупреждение NVMe 0x" + d.CriticalWarning.Value.ToString("X2") +
                    ". Скопируйте важные данные.");
            if (d.MediaErrors > 0 || d.ReadErrorsUncorrected > 0 || d.WriteErrorsUncorrected > 0)
            {
                var counts = new List<string>();
                if (d.MediaErrors > 0) counts.Add("носитель " + d.MediaErrors);
                if (d.ReadErrorsUncorrected > 0) counts.Add("чтение " + d.ReadErrorsUncorrected);
                if (d.WriteErrorsUncorrected > 0) counts.Add("запись " + d.WriteErrorsUncorrected);
                add("errors", 2, "неисправленные ошибки (" + String.Join(", ", counts) + "). Проверьте копию данных.");
            }
            if (d.AvailableSpare >= 0 && d.AvailableSpare < d.SpareThreshold && d.SpareThreshold <= 100)
                add("spare", 2, "резерв блоков " + d.AvailableSpare + "% ниже порога " + d.SpareThreshold + "%.");
            if (d.Wear >= WearWarning)
                add("wear", d.Wear >= WearCritical ? 2 : 1,
                    "износ " + d.Wear + "%. Проверьте резервную копию и запланируйте замену.");
            if (d.Temperature >= limit)
            {
                bool critical = ValidLimit(d.CriticalTemperature) && d.Temperature >= d.CriticalTemperature;
                add("temperature", critical ? 2 : 1, "температура " + d.Temperature + " °C при пороге " +
                    (critical ? d.CriticalTemperature.Value : limit) + " °C. Проверьте охлаждение.");
            }
        }
    }
}
