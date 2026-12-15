using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Puls;

internal static class HistoryLogTests
{
    private static int assertions;
    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("History: " + description);
        assertions++;
    }

    internal static int Run()
    {
        assertions = 0;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var save = (Action<string, DateTimeOffset, string>)Delegate.CreateDelegate(
            typeof(Action<string, DateTimeOffset, string>), typeof(HistoryLog).GetMethod("Append", flags));
        var read = (Func<string, StorageState, int, DateTimeOffset, string>)Delegate.CreateDelegate(
            typeof(Func<string, StorageState, int, DateTimeOffset, string>), typeof(HistoryLog).GetMethod("Summarize", flags));
        var window = (Func<string, StorageState, int, DateTimeOffset, bool, string>)Delegate.CreateDelegate(
            typeof(Func<string, StorageState, int, DateTimeOffset, bool, string>), typeof(HistoryLog).GetMethod("ReadWindow", flags));
        var now = new DateTimeOffset(2025, 1, 8, 9, 0, 0, TimeSpan.FromHours(3));
        var sample = new Sample { Cpu = 16.25, Memory = 47, ReadSpeed = Double.NaN };
        var state = new StorageState();
        const string secret = "Synthetic-Private-Value";
        var disk = new Disk { HistoryToken = secret, Model = secret, Letters = "Q:", Temperature = 60,
            PowerOnHours = 50, MediaErrors = 1, UnsafeShutdowns = 4, DataUnitsWritten = 1000,
            HostReadCommands = 11, HostWriteCommands = 13, CriticalWarning = 0, DataUnitsRead = 0,
            HotSensor = 72, WarningTempMinutes = 0, CriticalTempMinutes = 2, ErrorLogEntries = 4 };
        state.Disks.Add(disk);
        state.Volumes.Add(new Volume { Letter = "Q:", Total = 5000, Free = 1000 });
        var link = new Link { Id = secret, Name = secret, Address = secret, Dns = secret, Gateway = secret,
            Download = 1024, Up = true };
        var device = new Router { Ok = true, Error = secret, Memory = 45 };
        device.Ports.Add(new Wan { Name = secret, Up = true, Received = 88, Sent = 42 });
        Func<DateTimeOffset, string> capture = at => HistoryLog.Capture(at, sample, state, link,
            new long?[] { null, 2, 4 }, device);
        string csv = capture(now);
        string token = csv.Split('\n').Single(l => l.Contains(",2,D")).Split(',')[2];
        Check(!csv.Contains(secret) && !csv.Contains("Q:") && !csv.Contains("NaN"), "no raw identifiers");
        Check(Regex.IsMatch(csv, @"\A[0-9A-FLVX,.\r\n-]+\z") && csv.Contains(",16.25,47,"),
            "numeric data and synthetic tokens, invariant formatting");
        var rows = csv.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Check(rows.Length == 5 && rows.Select(s => s.Split(',').Length).Distinct().Count() == 1, "uniform schema");
        Check(rows[3].Contains(",3,1,3,4,") && rows[4].Contains(",45,1,1,88,42,"), "gateway and WAN aggregates");

        string root = Path.Combine(Path.GetTempPath(), "PulsHistoryTest-" + Guid.NewGuid().ToString("N"));
        string wrong = Path.Combine(root, "puls-v1-20241230.csv");
        string other = Path.Combine(root, "notes.csv");
        string old = Path.Combine(root, "puls-v1-20250101.csv");
        string kept = Path.Combine(root, "puls-v1-20250102.csv");
        string today = Path.Combine(root, "puls-v1-20250108.csv");
        Directory.CreateDirectory(root);
        try
        {
            Check(read(root, state, 1, now).Contains("нет замеров"), "empty history");
            Check(window(root, state, 7, now, true) == "", "no samples is not zero");
            File.WriteAllText(other, secret);
            File.WriteAllText(wrong, secret);
            save(root, now.AddDays(-7), capture(now.AddDays(-7)));
            save(root, now.AddDays(-6), capture(now.AddDays(-6)));
            Check(File.Exists(old) && File.Exists(kept), "old and retained days created");
            disk.DataUnitsWritten += 1953125;
            disk.DataUnitsRead += 1000;
            disk.WarningTempMinutes += 5;
            disk.CriticalTempMinutes += 1;
            disk.ErrorLogEntries += 4;
            disk.HostReadCommands += 3;
            disk.HostWriteCommands += 7;
            disk.MediaErrors++;
            disk.UnsafeShutdowns += 2;
            disk.Temperature = 48;
            sample.Cpu = 93;
            save(root, now, capture(now));
            long length = new FileInfo(today).Length;
            save(root, now.AddSeconds(59), capture(now.AddSeconds(59)));
            Check(new FileInfo(today).Length == length, "restart does not duplicate a minute");
            Check(!File.Exists(old) && File.Exists(kept) && File.Exists(today), "seven local calendar days");
            Check(File.ReadAllText(wrong) == secret && File.ReadAllText(other) == secret, "unrelated files remain");
            string week = read(root, state, 7, now);
            Check(week.Contains("ЦП 93%") && week.Contains("пик 60 °C") && week.Contains("Q:"),
                "current display label and historical peaks");
            Check(week.Contains("1000 ГБ") && week.Contains("3 / 7") && week.Contains("носителя +1") &&
                week.Contains("отключения +2"), "command and write deltas");
            Check(week.Contains("прочитано") && week.Contains("NVMe +4") &&
                week.Contains("порога, мин +5") && week.Contains("нагрев, мин +1"), "read and thermal deltas");
            string ai = window(root, state, 7, now, true);
            Check(ai.Contains("cpuMaxPct=93 ramMaxPct=47") && ai.Contains("N1 samples=2 spanSec=518400") &&
                ai.Contains("maxC=60 maxSensorC=72") && ai.Contains("reset=0"), "historical peaks and span");
            Check(ai.Contains("readGB=0.512 writtenGB=1000") && ai.Contains("mediaDelta=1 unsafeDelta=2") &&
                ai.Contains("logDelta=4 warnMinDelta=5 criticalMinDelta=1"), "historical deltas");
            Check(!ai.Contains("Q:") && !ai.Contains(secret) && !ai.Contains(token) &&
                Regex.IsMatch(ai, @"\A[A-Za-z0-9=. \n-]+\z") && !ai.Contains("readErrorsDelta"),
                "report has no identity or assumed counter zeros");
            state.Disks.Insert(0, new Disk { Model = secret, Letters = secret });
            Check(window(root, state, 7, now, true).Contains("N2 samples=2"), "report follows current ordering");
            state.Disks.RemoveAt(0);
            string day = read(root, state, 1, now);
            Check(day.Contains("пик 48 °C") && !day.Contains("1000 ГБ"), "single snapshot has no deltas");
            string sparse = window(root, state, 1, now, true);
            Check(sparse.Contains("N1 samples=1") && !sparse.Contains("spanSec") && !sparse.Contains("Delta") &&
                !sparse.Contains("writtenGB") && !sparse.Contains("reset="), "one sample has no assumed interval or deltas");
            disk.HistoryToken = "replacement";
            Check(!read(root, state, 7, now).Contains("пик 60"), "replacement of same model");
            disk.HistoryToken = "";
            Check(!read(root, state, 7, now).Contains("1000 ГБ"), "unreliable identity");
            Check(!window(root, state, 7, now, true).Contains("N1"), "exclude unidentifiable devices");
            disk.HistoryToken = secret;
            disk.PowerOnHours = 0;
            now = now.AddMinutes(2);
            save(root, now, capture(now));
            string reset = read(root, state, 7, now);
            Check(reset.Contains("сброса") && !reset.Contains("1000 ГБ"), "counter discontinuity");
            string resetAi = window(root, state, 7, now, true);
            Check(resetAi.Contains("reset=1") && resetAi.Contains("N1 samples=1") && !resetAi.Contains("Delta"),
                "reset removes old baseline and marks restart");
            disk.DataUnitsRead += 500;
            now = now.AddMinutes(1);
            save(root, now, capture(now));
            string resumed = window(root, state, 7, now, true);
            Check(resumed.Contains("reset=1") && resumed.Contains("readGB=0.256 writtenGB=0") &&
                resumed.Contains("spanSec=60") && resumed.Contains("maxC=48"), "post-reset deltas only");
            save(root, now.AddMinutes(1), HistoryLog.Capture(now.AddMinutes(1), sample, state, null, null, null, now));
            Check(window(root, state, 7, now.AddMinutes(1), true).Contains("N1 samples=2 spanSec=60"),
                "cached disk poll does not invent an observation");
            File.AppendAllText(today, new string('8', 32768) + Environment.NewLine);
            File.AppendAllText(today, secret);
            Check(!read(root, state, 7, now).Contains(secret) && window(root, state, 7, now, true) == resumed,
                "ignore oversized and incomplete lines");
        }
        finally
        {
            foreach (string file in new[] { wrong, other, old, kept, today })
                if (File.Exists(file)) File.Delete(file);
            Directory.Delete(root, false);
        }
        return assertions;
    }
}
