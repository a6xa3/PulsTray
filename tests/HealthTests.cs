using System;
using System.Collections.Generic;
using System.Linq;
using Puls;

internal static partial class Tests
{
    private static List<Issue> Evaluate(Health health, StorageState storage = null)
    {
        return health.Evaluate(storage, 70, 55, 10);
    }

    private static void LoadTests()
    {
        var health = new Health();
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Action<int, double?, double?> sample = (seconds, cpu, memory) =>
            health.Observe(new Sample { Cpu = cpu, Memory = memory }, start.AddSeconds(seconds));
        Check(Evaluate(health).Count == 0, "Startup");
        for (int i = 0; i < 60; i++) sample(i, 95, 98);
        Check(Evaluate(health).Count == 0, "No premature alerts");
        sample(60, 95, 100);
        Check(Evaluate(health).Count == 2, "Sustained high load");
        sample(62, 90, 89.9);
        Check(Evaluate(health).Single().Key == "cpu", "Hysteresis");
        sample(64, 89.9, 94);
        Check(Evaluate(health).Count == 0, "Both cleared");
        for (int i = 65; i <= 126; i++) sample(i, i == 93 ? 94.9 : 95, 95);
        Check(Evaluate(health).Single().Key == "memory", "CPU streak broken");
        sample(130, 99, null);
        Check(Evaluate(health).Count == 0, "Missing sample");
        sample(300, 99, 99);
        Check(Evaluate(health).Count == 0, "Suspended");
        sample(330, 99, 99);
        sample(360, 99, 99);
        Check(Evaluate(health).Count == 2, "Alerts after wake");
        sample(0, 99, 99);
        Check(Evaluate(health).Count == 0, "Clock reversal");
        sample(30, 99, 99);
        sample(60, 99, 99);
        health.Observe(null, start.AddSeconds(62));
        Check(Evaluate(health).Count == 0, "Load alerts disabled");
        for (int i = 63; i <= 130; i++) sample(i, double.NaN, 101);
        Check(Evaluate(health).Count == 0, "Ignore invalid samples");
    }

    private static void StorageTests()
    {
        var health = new Health();
        var storage = new StorageState();
        var disk = new Disk { Number = 0, Letters = "C:", Media = "SSD" };
        var volume = new Volume { Letter = "D:" };
        storage.Disks.Add(disk);
        storage.Volumes.Add(volume);
        Func<List<Issue>> issues = () => Evaluate(health, storage);
        Check(issues().Count == 0, "Unavailable state");
        disk.Health = "Warning";
        Check(issues().Single().Level == 1, "Windows warning");
        disk.Health = "Unhealthy";
        Check(issues().Single().Level == 2, "Windows critical");
        disk.Health = "Healthy";
        disk.Temperature = 69;
        disk.WarningTemperature = 0;
        disk.CriticalTemperature = 255;
        Check(issues().Count == 0, "Ignore bad thresholds");
        disk.Temperature = 70;
        Check(issues().Single().Level == 1, "SSD equal to limit");
        disk.WarningTemperature = 66;
        disk.CriticalTemperature = 71;
        disk.Temperature = 66;
        Check(issues().Single().Level == 1 && Health.TemperatureLimit(disk, 70, 55) == 66, "Device warning");
        disk.Temperature = 71;
        Check(issues().Single().Level == 2, "Device critical");
        disk.Media = "HDD";
        disk.Temperature = 55;
        Check(issues().Single().Level == 1 && Health.TemperatureLimit(disk, 70, 55) == 55, "HDD limit");
        disk.Media = "SSD";
        disk.Temperature = null;
        disk.Wear = 90;
        Check(issues().Single().Level == 1, "Wear warning");
        disk.Wear = 100;
        Check(issues().Single().Level == 2, "Wear at 100");
        disk.Wear = 101;
        Check(issues().Single().Level == 2, "Wear over 100");
        disk.Wear = 89;
        disk.AvailableSpare = 10;
        disk.SpareThreshold = 10;
        Check(issues().Count == 0, "Equal spare threshold");
        disk.AvailableSpare = 9;
        Check(issues().Single().Level == 2, "Spare critical");
        disk.AvailableSpare = null;
        disk.CriticalWarning = 8;
        Check(issues().Single().Level == 2, "Controller warning");
        disk.CriticalWarning = 0;
        disk.MediaErrors = 1;
        Check(issues().Single().Level == 2, "Media errors");
        disk.MediaErrors = 0;
        disk.ReadErrorsUncorrected = 1;
        Check(issues().Single().Level == 2, "Read errors");
        disk.ReadErrorsUncorrected = 0;
        disk.WriteErrorsUncorrected = 1;
        Check(issues().Single().Level == 2, "Write errors");
        disk.WriteErrorsUncorrected = 0;
        volume.Total = 100;
        volume.Free = 11;
        Check(issues().Count == 0, "Enough space");
        volume.Free = 10;
        Check(issues().Single().Level == 1, "Volume warning");
        volume.Free = 3;
        disk.Health = "Warning";
        var ordered = issues();
        Check(ordered.Count == 2 && ordered[0].Level == 2 && ordered[1].Level == 1, "Critical first");
        Check(ordered[0].Volume == volume && ordered[0].Disk == null && ordered[1].Disk == disk &&
            ordered[1].Volume == null, "Related objects");
        Check(ordered.All(i => !String.IsNullOrEmpty(i.Text)) &&
            ordered.Select(i => i.Key).Distinct().Count() == 2, "Messages with distinct keys");
        disk.Health = "Healthy";
        Check(health.Evaluate(storage, 70, 55, 1).Single().Level == 2, "Critical free space floor");
        volume.Free = 101;
        Check(issues().Count == 0, "Invalid free space");
        storage.Disks.Add(new Disk { Number = 1, Media = "SSD", Temperature = 73 });
        disk.Temperature = 73;
        Check(issues().Select(i => i.Key).Distinct().Count() == 2, "Separate keys per disk");
    }
}
