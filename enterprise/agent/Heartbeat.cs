using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

namespace Puls
{
    // The only object serialized for the gateway. Identity is established separately by mTLS.
    internal sealed class Heartbeat
    {
        public int schema = 1;
        public long sentAt;
        public int level;
        public double? cpuPct, memoryPct, minFreePct;
        public int? maxDiskC, maxWearPct;
        public int diskCount, smartCount;
        public string[] issues;
        public string agentVersion = FleetAgent.Version;
        // Since 1.4. The gateway takes all three or none. Null: unknown.
        public int? syncWaiting, avAgeDays, updateAgeDays;

        internal string Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = 4096, RecursionLimit = 3 }.Serialize(this);
        }
    }

    internal sealed class AgentSnapshot
    {
        private readonly Health health = new Health();
        internal readonly Workplace Work = new Workplace();
        private readonly DateTime started;
        private DateTime lastSystem, lastDisk;
        private Sample system;
        private StorageState disks;
        private bool systemFailed, diskFailed;

        internal AgentSnapshot(DateTime start) { started = start; }

        private static double? Pct(double? n)
        {
            return n >= 0 && n <= 100 ? (double?)Math.Round(n.Value, 1) : null;
        }

        internal void SystemReading(Sample reading, DateTime at)
        {
            if (at < started) return;
            health.Observe(reading, at);
            systemFailed = reading == null || (!Pct(reading.Cpu).HasValue && !Pct(reading.Memory).HasValue);
            if (systemFailed) return;
            system = reading;
            lastSystem = at;
        }

        internal void DiskReading(StorageState reading, DateTime at)
        {
            if (at < started) return;
            diskFailed = reading == null || (reading.Disks.Count == 0 &&
                !reading.Volumes.Any(v => v.Total > 0 && v.Free <= v.Total));
            if (diskFailed) return;
            disks = reading;
            lastDisk = at;
        }

        internal bool Warm(DateTime now)
        {
            return (system != null && system.Cpu.HasValue && disks != null) ||
                (now - started).TotalSeconds >= 15;
        }

        private static bool Smart(Disk disk)
        {
            return disk.CriticalWarning >= 0 || disk.Wear >= 0 || disk.MediaErrors >= 0 ||
                disk.ReadErrorsUncorrected >= 0 || disk.WriteErrorsUncorrected >= 0;
        }

        private static string Code(Issue issue)
        {
            if (issue.Volume != null) return "space";
            if (issue.Disk == null) return issue.Key == "cpu" || issue.Key == "memory" ? issue.Key : "partial";
            // The original issue key can contain a model name. Only map known suffixes to constant codes.
            switch (issue.Key.Substring(issue.Key.LastIndexOf('/') + 1))
            {
                case "temperature": return "temperature";
                case "wear": return "wear";
                case "spare": return "spare";
                case "errors": return "media";
                case "health": return "health";
                case "nvme": return "nvme";
                default: return "partial";
            }
        }

        internal Heartbeat Snapshot(DateTime now)
        {
            var report = new Heartbeat { sentAt = new DateTimeOffset(now).ToUnixTimeSeconds() };
            double systemAge = (now - (system == null ? started : lastSystem)).TotalSeconds;
            double diskAge = (now - (disks == null ? started : lastDisk)).TotalSeconds;
            bool stale = systemAge >= 180 || diskAge >= 180 || systemAge < 0 || diskAge < 0 ||
                (system == null && disks == null && Warm(now));
            bool partial = diskFailed || systemFailed || system == null || disks == null || systemAge > 15 || diskAge > 90;
            if (system != null && systemAge >= 0 && systemAge <= 15 && !systemFailed)
            {
                report.cpuPct = Pct(system.Cpu);
                report.memoryPct = Pct(system.Memory);
            }
            if (!report.cpuPct.HasValue || !report.memoryPct.HasValue) partial = true;
            if (disks != null && diskAge >= 0 && diskAge < 180)
            {
                report.diskCount = Math.Min(4096, disks.Disks.Count);
                report.smartCount = Math.Min(report.diskCount, disks.Disks.Count(Smart));
                report.maxDiskC = disks.Disks.Select(d => d.Temperature).Where(n => n >= -60 && n <= 150).Max();
                report.maxWearPct = disks.Disks.Select(d => d.Wear).Where(n => n >= 0 && n <= 255).Max();
                report.minFreePct = Pct(disks.Volumes.Where(v => v.Total > 0 && v.Free <= v.Total)
                    .Select(v => (double?)(100.0 * v.Free / v.Total)).Min());
                if (!String.IsNullOrEmpty(disks.Error) || report.diskCount == 0 ||
                    report.diskCount != disks.Disks.Count || report.smartCount < report.diskCount ||
                    disks.Disks.Any(d => d.Health == "Unknown") || !report.minFreePct.HasValue) partial = true;
            }
            var codes = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var issue in health.Evaluate(disks, 75, 55, 10))
            {
                codes.Add(Code(issue));
                report.level = Math.Max(report.level, issue.Level);
            }
            if (Work.Fresh(now))
            {
                foreach (var code in Work.Codes) { codes.Add(code.Key); report.level = Math.Max(report.level, code.Value); }
                report.syncWaiting = Work.Waiting;
                report.avAgeDays = Work.SignatureAge;
                report.updateAgeDays = Work.UpdateAge;
            }
            if (partial) { codes.Add("partial"); report.level = Math.Max(1, report.level); }
            if (stale) { codes.Add("stale"); report.level = 2; }
            report.issues = codes.ToArray();
            return report;
        }
    }
}
