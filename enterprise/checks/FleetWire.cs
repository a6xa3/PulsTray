using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Puls;

internal static class FleetWire
{
    public static void Main(string[] args)
    {
        // The Go test uses the same fixed clock, even after a slow cold build.
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var state = new AgentSnapshot(now.AddSeconds(-120));
        var storage = new StorageState();
        var disk = new Disk { Model = "SENSITIVE", Letters = "X:", Media = "SSD", Bus = "NVMe",
            Number = 0, Health = "Healthy", Wear = 5, Temperature = 42, MediaErrors = 0, CriticalWarning = 0 };
        storage.Disks.Add(disk);
        storage.Volumes.Add(new Volume { Letter = "X:", Total = 100, Free = 20 });
        state.SystemReading(new Sample { Cpu = 25, Memory = 50 }, now);
        string[] cases = { "ok", "warn", "crit" };
        for (int i = 0; i < cases.Length; i++)
        {
            if (i == 1) disk.Temperature = 76;
            if (i == 2) disk.MediaErrors = 1;
            state.DiskReading(storage, now);
            state.Work.Observe(new WorkplaceState { SignatureAge = 1, Queue = 0 }, now, true);
            state.Work.Walked(new WorkplaceWalk { Left = new List<string> { "X:\\SENSITIVE" }, LastUpdate = now.AddDays(-12 - 40 * i) }, now);
            var report = state.Snapshot(now);
            string json = report.Json();
            if (json.Contains("SENSITIVE") || json.Contains("X:") || report.level != i)
                throw new InvalidDataException("Unexpected synthetic report");
            File.WriteAllText(Path.Combine(args[0], cases[i] + ".json"), json, new UTF8Encoding(false));
        }
    }
}
