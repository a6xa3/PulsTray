using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Puls;

internal static partial class Tests
{
    private static int assertions;

    private static void Check(bool ok, string description)
    {
        assertions++;
        if (!ok) throw new InvalidOperationException(description);
    }

    private static void AlertTests()
    {
        var gate = new AlertGate();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var first = new Issue { Key = "disk/0", Level = 1 };
        var urgent = new Issue { Key = first.Key, Level = 2 };
        var other = new Issue { Key = "disk/1", Level = 1 };
        Func<int, Issue[], List<Issue>> tick = (seconds, items) =>
            gate.NewItems(items.ToList(), now.AddSeconds(seconds));

        Check(tick(0, new[] { first, first }).Single() == first, "Deduplicate within a scan");
        Check(tick(1, new[] { first, other }).Single() == other, "Independent notifications");
        Check(tick(2, new[] { urgent, other }).Single() == urgent, "Escalation bypasses cooldown");
        Check(tick(3, new[] { first, other }).Count == 0, "No notification on downgrade");
        Check(tick(4, new[] { urgent }).Count == 0, "Bouncing between levels");
        tick(5, new Issue[0]);
        Check(tick(1801, new[] { urgent }).Count == 0, "Cooldown for a recurring alert");
        tick(1801, new Issue[0]);
        Check(tick(1802, new[] { urgent }).Single() == urgent, "Cooldown expires at 30 minutes");
        Check(tick(7200, new[] { urgent }).Count == 0, "No repeat for a persistent alert");
        tick(7201, new Issue[0]);
        Check(tick(-1, new[] { urgent }).Single() == urgent, "Clock moved backwards");
    }

    private static void QuotaTests()
    {
        string file = Path.Combine(Path.GetTempPath(), "Puls-quota-" + Guid.NewGuid().ToString("N") + ".txt");
        var now = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        try
        {
            Check(Quota.Reserve(now, file), "Initial automation");
            Check(!Quota.Reserve(now.AddMinutes(14), file), "No requests inside cooldown");
            for (int i = 1; i < 8; ++i) Check(Quota.Reserve(now.AddMinutes(i * 15), file), "Allowed within 24h");
            Check(!Quota.Reserve(now.AddHours(23), file), "Rolling limit");
            Check(Quota.Reserve(now.AddHours(24), file), "Oldest timestamp expired");
            Check(!Quota.Reserve(now.AddHours(24).AddSeconds(30), file), "Immediate restart");
            Check(File.ReadAllLines(file).Length == 8, "Discard expired history");
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    private static void FormatTests()
    {
        Thread.CurrentThread.CurrentCulture = new CultureInfo("ru-RU", false);
        Check(Format.Percent(null) == "—" && Format.Temperature(null) == "—" &&
            Format.Speed(null) == "—" && Format.Units(null) == "—" && Format.Count(null, " ч") == "—",
            "Missing metrics");
        Check(Format.Percent(94.6) == "95%" && Format.Percent(0) == "0%", "Percentage");
        Check(Format.Temperature(44) == "44 °C" && Format.Count(12, " ч") == "12 ч", "Units");
        Check(Format.Amount(999) == "999 Б" && Format.Amount(1000) == "1 КБ", "SI units");
        Check(Format.Amount(1023, true) == "1023 Б" && Format.Amount(1024, true) == "1 КиБ", "IEC units");
        Check(Format.Amount(3.5 * 1024 * 1024 * 1024, true) == "3,5 ГиБ", "RAM units");
        Check(Format.Amount(2000000000000) == "2 ТБ", "Storage units");
        Check(Format.Units(1) == "512 КБ" && Format.Units(1000) == "512 МБ", "NVMe data units");
        Check(Format.Speed(0) == "0 Б/с" && Format.Speed(1500000) == "1,5 МБ/с", "Byte rate");
        Check(Format.Uptime(TimeSpan.Zero) == "0 ч 0 мин" &&
            Format.Uptime(new TimeSpan(3, 5, 11, 42)) == "3 д 5 ч 11 мин", "Uptime");
        var disk = new Disk { Model = "Model" };
        Check(Format.Name(disk) == "Model" && Format.WindowsHealth(disk) == "Нет данных", "Unknown disk");
        disk.Number = 2;
        Check(Format.Name(disk) == "Диск 2", "Disk number");
        disk.Letters = "E: · F:";
        Check(Format.Name(disk) == disk.Letters, "Volume letters");
        disk.Health = "Healthy";
        Check(Format.WindowsHealth(disk) == "В норме", "Healthy disk");
        disk.Health = "Warning";
        Check(Format.WindowsHealth(disk) == "Внимание", "Warning disk");
        disk.Health = "Unhealthy";
        Check(Format.WindowsHealth(disk) == "Неисправен", "Unhealthy disk");
    }

    private static void NvmeTests()
    {
        // A negative index returns before CreateFile. Use only in-memory inputs.
        var missing = Nvme.Read(-1);
        Check(typeof(NvmeInfo).GetFields().All(field => field.GetValue(missing) == null), "No disk data");

        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var counter = (Func<byte[], int, long?>)Delegate.CreateDelegate(
            typeof(Func<byte[], int, long?>), typeof(Nvme).GetMethod("Counter", flags));
        var temperature = (Func<int, int?>)Delegate.CreateDelegate(
            typeof(Func<int, int?>), typeof(Nvme).GetMethod("Celsius", flags));
        var thresholds = (Action<NvmeInfo, int, int>)Delegate.CreateDelegate(
            typeof(Action<NvmeInfo, int, int>), typeof(Nvme).GetMethod("SetThresholds", flags));

        var buffer = new byte[48];
        const int offset = 32;
        buffer[0] = 123;
        Check(counter(buffer, offset) == 0, "Read at the specified offset");
        buffer[offset] = 45;
        buffer[offset + 1] = 1;
        Check(counter(buffer, offset) == 301, "Little-endian counter");
        buffer[offset + 8] = 1;
        Check(counter(buffer, offset) == null, "Reject high 64 bits");
        buffer[offset + 8] = 0;
        buffer[offset + 7] = 128;
        Check(counter(buffer, offset) == null, "Reject signed overflow");
        BitConverter.GetBytes(long.MaxValue).CopyTo(buffer, offset);
        Check(counter(buffer, offset) == long.MaxValue, "Largest supported counter");
        Check(temperature(-32768) == null && temperature(151) == null, "Invalid sensor data");
        Check(temperature(0) == 0 && temperature(48) == 48, "Valid sensor data");
        var info = new NvmeInfo();
        thresholds(info, 0, -32768);
        Check(info.WarningTemperature == null && info.CriticalTemperature == null, "Thresholds unavailable");
        thresholds(info, 95, 90);
        Check(info.WarningTemperature == null && info.CriticalTemperature == null, "Reversed thresholds");
        thresholds(info, 0, 95);
        Check(info.WarningTemperature == null && info.CriticalTemperature == 95, "Partial thresholds");
        thresholds(info, 90, 99);
        Check(info.WarningTemperature == 90 && info.CriticalTemperature == 95, "Preserve first valid limit");
    }

    internal static int Main()
    {
        try
        {
            LoadTests();
            StorageTests();
            AlertTests();
            QuotaTests();
            FormatTests();
            NvmeTests();
            assertions += TrendTests.Run();
            ReportTests();
            assertions += AdvisorTests.Run();
            assertions += CompatibilityTests.Run();
            assertions += ProfileTests.Run();
            assertions += NetworkTests.Run();
            assertions += RouterTests.Run();
            assertions += NvmeLogTests.Run();
            assertions += HistoryLogTests.Run();
            assertions += StorageEventTests.Run();
            assertions += InsightTests.Run();
            assertions += UpdateFeedTests.Run();
            assertions += UpdateSettingsTests.Run();
            assertions += InstallerTests.Run();
            Console.WriteLine("PASS: {0} checks", assertions);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
