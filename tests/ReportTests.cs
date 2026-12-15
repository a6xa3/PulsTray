using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Puls;

internal static partial class Tests
{
    private static void ReportTests()
    {
        var pref = new Preferences();
        var trends = new Trends();
        var issues = new List<Issue>();
        var history = new List<Sample>();
        var now = new Sample { Cpu = 96, Memory = 47.5, DiskBusy = 13, ReadSpeed = 1230000, WriteSpeed = 0,
            TotalRam = 88776655, AvailableRam = 77665544, Uptime = TimeSpan.FromDays(65432) };
        var state = new StorageState { Error = "SECRET diagnostic" };
        Func<string> report = () => Report.Data(now, history, state, issues, pref, trends);
        Check(Report.Legend(null) == "" &&
            Report.Data(new Sample(), history, null, issues, pref, trends).Contains("ЦП н/д"), "No initial snapshot");

        var a = new Disk { Number = 97531, Media = "SSD", Health = "Healthy", Letters = "Q: · R:",
            Temperature = 64, WarningTemperature = 72, CriticalTemperature = 88, Wear = 112,
            Model = "SECRET example", Bus = "SECRET bus", Size = 6543210, PowerOnHours = 910293,
            PowerCycles = 823746, DataUnitsRead = 1000000, UnsafeShutdowns = 9, MediaErrors = 2 };
        var b = new Disk { Number = 99, Media = "HDD", Health = "Warning", Letters = "W:" };
        var c = new Disk { Model = "SECRET", Health = "Healthy\nSECRET", Media = "SSD\nSECRET", Letters = "SECRET" };
        var v = new Volume { Letter = "W:", Total = 200, Free = 21 };
        state.Disks.AddRange(new[] { a, b, c });
        state.Volumes.AddRange(new[] { v, new Volume { Letter = "R:", Total = 0 },
            new Volume { Letter = "SECRET", Total = 1, Free = 2 } });
        issues.Add(new Issue { Key = "cpu", Level = 1, Text = "SECRET cpu" });
        issues.Add(new Issue { Key = "trend/SECRET/0", Level = 1, Disk = a, Text = "SECRET name" });
        issues.Add(new Issue { Key = "SECRET2", Level = 2, Disk = a, Text = "SECRET alert" });
        issues.Add(new Issue { Key = "free/W:", Level = 1, Volume = v, Text = @"SECRET C:\private.dir\file.txt" });
        history.Add(new Sample { Cpu = 54, Memory = double.NaN });
        history.Add(new Sample { Memory = 32.5 });
        history.Add(now);
        var start = new DateTime(2045, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        trends.Observe(state, start);
        a.Temperature = 68;
        trends.Observe(state, start.AddMinutes(2));
        string text = report();
        string legend = Report.Legend(state);
        string[] banned = { "SECRET", "Q:", "W:", "R:", "C:", "private.dir", "file.txt", "trend/",
            "2045", "88776655", "77665544", "65432", "97531", "910293", "823746", "NaN" };
        Check(!banned.Any(text.Contains), "No device strings, letters, issue text, keys, IDs, dates, capacities or uptime");
        Check(legend.Contains("N1 = Q:, R: · N2 = W:") && legend.Contains("V1 = W: · V2 = R:") &&
            !legend.Contains("SECRET"), "Local lookup includes only valid letters and safe fallback");
        Check(text.Contains("ЦП 96%, ОЗУ 47.5%") && text.Contains("Чтение 1.23 МБ/с"), "Current telemetry");
        Check(text.Contains("ЦП 75% (2 зам.), ОЗУ 40% (2 зам.)"), "Average only available samples");
        Check(text.Contains("ЦП 1, ОЗУ 0."), "Load signal");
        Check(text.Contains("N1 · SSD · Windows «В норме» · сигнал 2"), "Highest severity by object");
        Check(text.Contains("Температура 68 °C, порог 72 °C, критическая 88 °C"), "Effective limits");
        Check(text.Contains("Износ 112%") && text.Contains("прочитано 512 ГБ"), "Wear and data units");
        Check(text.Contains("N2 · HDD · Windows «Внимание»") && text.Contains("порог 55 °C"), "HDD defaults");
        Check(text.Contains("N3 · другой · Windows «Нет данных»"), "Unknown media and health");
        Check(text.Contains("V1 · диск N2 · свободно 10.5% · сигнал 1"), "Map volume to disk");
        Check(text.Contains("V2 · диск N1 · свободно н/д") && text.Contains("V3 · диск н/д · свободно н/д"),
            "Multiple partitions and unknown volume");
        Check(text.Contains("N1 minutes=2 minC=64 maxC=68 deltaC=4"), "Trend output");

        pref.LoadAlerts = false;
        issues.Clear();
        b.Letters = "W: · R:";
        history.Clear();
        history.Add(new Sample { Cpu = 95 });
        history.AddRange(Enumerable.Repeat(new Sample { Cpu = 12 }, 31));
        text = report();
        Check(text.Contains("V2 · диск н/д"), "Ambiguous parent hidden");
        Check(text.Contains("ЦП 12% (31 зам.)") && text.Contains("Контроль длительной нагрузки отключён"),
            "Rolling average and disabled alerts");

        state = new StorageState();
        for (int i = 0; i < 15; ++i)
        {
            string letter = ((char)('A' + i)) + ":";
            state.Disks.Add(new Disk { Letters = letter, Number = i, Wear = 255, MediaErrors = long.MaxValue,
                ReadErrorsUncorrected = long.MaxValue, WriteErrorsUncorrected = long.MaxValue, Temperature = 145,
                DataUnitsRead = long.MaxValue, DataUnitsWritten = long.MaxValue, UnsafeShutdowns = long.MaxValue });
            state.Volumes.Add(new Volume { Letter = letter, Total = ulong.MaxValue, Free = 1 });
        }
        trends.Observe(state, start);
        trends.Observe(state, start.AddMinutes(5));
        text = report();
        legend = Report.Legend(state);
        Check(Encoding.UTF8.GetByteCount(text) < 12 * 1024, "Report byte limit");
        Check(text.Contains("N8 ·") && text.Contains("V12 ·") && !text.Contains("N9 ") && !text.Contains("V13 "),
            "Limit number of rows including trends");
        Check(!legend.Contains("N9 ") && !legend.Contains("V13 ") && text.Contains("V9 · диск н/д"),
            "Limit legend and parent labels");
    }
}
