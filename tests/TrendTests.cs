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
        return assertions;
    }
}
