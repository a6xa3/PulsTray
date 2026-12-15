using System;
using System.Linq;
using Puls;

internal static class TrendTests
{
    private const ulong GiB = 1073741824;
    private static int assertions;

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException("Trends: " + description);
        assertions++;
    }

    internal static int Run()
    {
        assertions = 0;
        var start = new DateTime(2026, 12, 31, 23, 55, 0, DateTimeKind.Utc);
        var t = new Trends();
        var state = new StorageState();
        var d = new Disk { Number = 43, Letters = "Q:", Model = "private name", Media = "SSD",
            Temperature = 50, MediaErrors = 9, UnsafeShutdowns = 12 };
        var v = new Volume { Letter = "Q:", Total = 500 * GiB, Free = 100 * GiB };
        state.Disks.Add(d);
        state.Volumes.Add(v);
        Action<int> observe = seconds => t.Observe(state, start.AddSeconds(seconds));
        Check(t.ForAi(null) == "" && t.Evaluate(null, 75, 55).Count == 0, "missing snapshot");
        for (int i = 0; i <= 4; i++) observe(i * 60);
        Check(t.Evaluate(state, 75, 55).Count == 0, "existing counters and stable temperature");
        d.Temperature = 68;
        d.MediaErrors++;
        d.UnsafeShutdowns++;
        v.Free = 70 * GiB;
        for (int i = 300; i < 360; i++) observe(i);
        Check(t.Evaluate(state, 75, 55).Count == 0, "refreshes cannot bypass confirmation");
        observe(360);
        var alerts = t.Evaluate(state, 75, 55);
        Check(alerts.Count == 3 && alerts.Count(i => i.Volume == v) == 1 &&
            alerts.Count(i => i.Disk == d) == 2, "heat, shutdown and rapid space loss, no duplicate errors");
        Check(t.Evaluate(state, 68, 55, 15).Count == 1, "absolute thresholds take precedence");
        Check(t.Summary(state).Contains("ошибок носителя 1"), "new media errors in summary");
        string output = t.ForAi(state);
        Check(output == "N1 minutes=6 minC=50 maxC=68 deltaC=18 mediaDelta=1 unsafeDelta=1\n" +
            "V1 minutes=6 deltaFreeGiB=-30", "positional labels, numeric values only");
        state.Disks.Insert(0, new Disk { Number = 11, Model = "unrelated" });
        Check(t.ForAi(state).StartsWith("N2 "), "current positions after disk reordering");
        state.Disks.RemoveAt(0);
        d.MediaErrors = 0;
        d.UnsafeShutdowns = 0;
        v.Free = 100 * GiB;
        observe(420);
        Check(t.Evaluate(state, 75, 55).Count == 0 && !t.ForAi(state).Contains("N1"), "counter reset");
        observe(1020);
        Check(t.ForAi(state) == "", "sleep gap");
        observe(60);
        Check(t.ForAi(state) == "", "backward clock");
        d.Temperature = 47;
        for (int i = 2; i <= 70; i++) observe(i * 60);
        Check(t.ForAi(state).StartsWith("N1 minutes=60 minC=47 maxC=47 "), "rolling hour");
        d.Model = "replacement";
        observe(4260);
        Check(!t.ForAi(state).Contains("N1"), "hardware replacement");
        t.Observe(null, start.AddMinutes(72));
        Check(t.ForAi(state) == "", "unavailable storage clears history");
        d.Temperature = 40;
        d.Media = "HDD";
        for (int i = 0; i < 3; i++) observe(i * 300);
        d.Temperature = 48;
        observe(900);
        Check(t.Evaluate(state, 75, 55).Count == 0, "single spike on slow polling");
        observe(1200);
        Check(t.Evaluate(state, 75, 55).Single().Disk == d, "confirmed HDD rise at 5-minute polling");
        d.Temperature = null;
        observe(1500);
        Check(t.Evaluate(state, 75, 55).Count == 0 && !t.ForAi(state).Contains("maxC"), "missing sensor");
        for (int i = 0; i < 16; i++)
        {
            state.Disks.Add(new Disk { Number = i, Model = "private", Temperature = 45 });
            state.Volumes.Add(new Volume { Letter = "private" + i, Total = 500 * GiB, Free = 100 * GiB });
        }
        observe(1560);
        observe(1620);
        output = t.ForAi(state);
        Check(output.Split('\n').Length == 20 && !output.Contains("private") &&
            !output.Contains("N9 ") && !output.Contains("V13 "), "report cap and privacy");
        ActivityTests(start);
        ThermalTests(start);
        return assertions;
    }

    private static void ActivityTests(DateTime start)
    {
        var trends = new Trends();
        var state = new StorageState();
        var disk = new Disk { Model = "synthetic", HostReadCommands = 111111, HostWriteCommands = 222222,
            DataUnitsRead = 333333, DataUnitsWritten = 444444, ControllerBusyMinutes = 555555,
            ErrorLogEntries = 666666, WarningTempMinutes = 555, CriticalTempMinutes = 444 };
        state.Disks.Add(disk);
        Action<int> at = seconds => trends.Observe(state, start.AddSeconds(seconds));
        Func<string> ai = () => trends.ForAi(state);
        Func<string> summary = () => trends.DiskSummary(disk);
        Check(trends.DiskSummary(null) == "" && summary() == "", "no drive history");
        at(0);
        Check(summary() == "" && ai() == "", "no extrapolation from cumulative readings");
        disk.HostReadCommands += 17;
        disk.HostWriteCommands += 41;
        disk.DataUnitsRead += 1000;
        disk.DataUnitsWritten++;
        disk.ControllerBusyMinutes++;
        disk.ErrorLogEntries += 7;
        at(60);
        string text = summary();
        Check(text.Contains("За 1 мин") && text.Contains("17 оп.") && text.Contains("41 оп.") &&
            text.Contains("512 МБ") && text.Contains("512 КБ"), "I/O count and NVMe units");
        Check(text.Contains("журнале ошибок NVMe") && text.Contains("+7") && text.Contains("+1 мин"),
            "error log and controller activity");
        Check(trends.Evaluate(state, 75, 55).Count == 0, "log growth alone is not a failure");
        Check(ai() == "N1 minutes=1 intervalSec=60 readOps=17 writeOps=41 readMB=512 writeMB=0.512 busyMin=1 logDelta=7",
            "allowlisted numeric deltas only");
        var other = new Disk { Number = 1, HostReadCommands = 17 };
        state.Disks.Insert(0, other);
        at(120);
        Check(ai().StartsWith("N2 ") && trends.DiskSummary(other) == "", "device history survives reordering");
        state.Disks.Remove(other);
        disk.HostReadCommands = null;
        at(180);
        Check(!ai().Contains("readOps=") && ai().Contains("writeOps=41"), "missing command counter");
        disk.HostReadCommands = 9;
        at(240);
        Check(summary() == "", "rebaseline recovered I/O");
        disk.HostReadCommands += 3;
        at(300);
        Check(summary().Contains("3 оп.") && ai().Contains("intervalSec=60 readOps=3"), "resume I/O after gap");
        disk.HostWriteCommands = 1;
        at(360);
        Check(summary() == "", "counter reset");
        disk.ControllerBusyMinutes += 15;
        at(420);
        Check(!ai().Contains("busyMin="), "reject impossible busy minute jump");
        disk.Model = "substitute";
        at(480);
        Check(summary() == "", "replacement does not inherit commands");
        disk.DataUnitsWritten = long.MaxValue;
        disk.HostWriteCommands = long.MaxValue;
        at(540);
        Check(ai().Contains("writeMB=4722366482869417657.344") && !summary().Contains("-"),
            "volume conversion does not overflow signed integers");
        disk.HostWriteCommands = -1;
        at(600);
        Check(!ai().Contains("writeOps="), "reject negative counters");
        at(989);
        Check(summary() == "", "long sampling pause resets I/O");
        state.Disks.Add(new Disk { Model = disk.Model });
        at(1050);
        Check(summary() == "", "ambiguous device identity");
    }

    private static void ThermalTests(DateTime start)
    {
        var trends = new Trends();
        var state = new StorageState();
        var disk = new Disk { Temperature = 47, WarningTempMinutes = 11, CriticalTempMinutes = 7,
            ThermalTransitions1 = 30, ThermalTransitions2 = 4, ThermalSeconds1 = 9999, ThermalSeconds2 = 222 };
        state.Disks.Add(disk);
        Action<int> at = seconds => trends.Observe(state, start.AddSeconds(seconds));
        Func<Issue> alert = () => trends.Evaluate(state, 75, 55).SingleOrDefault();
        at(0);
        at(60);
        Check(alert() == null && trends.DiskSummary(disk) == "", "ignore preexisting thermal history");
        disk.WarningTempMinutes++;
        at(120);
        Check(alert() != null && alert().Level == 1 && alert().Disk == disk &&
            trends.ForAi(state).Contains("warnMin=1"), "new warning minutes");
        disk.CriticalTempMinutes++;
        at(180);
        Check(alert().Text.Contains("критического") && alert().Level == 1,
            "one advisory for a past critical event");
        disk.Temperature = 76;
        disk.WarningTempMinutes++;
        at(240);
        Check(alert() == null, "absolute temperature alert takes precedence");
        disk.Temperature = 55;
        at(300);
        Check(alert() == null, "no delayed duplicate when cooling down");
        disk.CriticalWarning = 2;
        disk.CriticalTempMinutes++;
        at(360);
        Check(alert() == null, "controller temperature flag takes precedence");
        disk.CriticalWarning = 0;
        at(420);
        disk.ThermalTransitions1++;
        disk.ThermalSeconds1 += 59;
        disk.ThermalSeconds2 += 60;
        at(480);
        Check(alert() == null, "duration and transition must be in the same thermal stage");
        disk.ThermalSeconds1++;
        at(540);
        Check(alert().Text.Contains("T1") && trends.DiskSummary(disk).Contains("T1"), "sustained stage one");
        disk.ThermalTransitions2++;
        disk.ThermalSeconds2 += 60;
        at(600);
        Check(alert().Text.Contains("T2") && trends.ForAi(state).Contains("t2Sec=120"), "stage two takes priority");
        for (int i = 11; i <= 26; i++) at(i * 60);
        Check(alert() == null && trends.DiskSummary(disk).Contains("T2"), "alert expires before hourly summary");
        disk.CriticalTempMinutes += 1000;
        at(1620);
        Check(alert() == null && !trends.ForAi(state).Contains("criticalMin="), "ignore impossible thermal jumps");
        disk.CriticalTempMinutes = null;
        at(1680);
        Check(alert() == null, "missing thermal counters");
        disk.CriticalTempMinutes = 0;
        disk.ThermalSeconds1 = 0;
        at(1740);
        Check(alert() == null && trends.DiskSummary(disk) == "", "thermal counter reset");
    }
}
