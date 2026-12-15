using System;
using System.Text.RegularExpressions;
using Puls;

internal static class StorageEventTests
{
    private static int assertions;
    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("Storage events: " + description);
        assertions++;
    }

    // Synthetic headers only. The test executable never needs access to a Windows log.
    internal static int Run()
    {
        assertions = 0;
        var log = new StorageEvents();
        Check(log.ForAi() == "storageEventsDays=7 available=0 truncated=0", "inaccessible is not zero");
        log.Truncated = true;
        Check(log.Summary().Contains("врем") && !log.ForAi().Contains("total="), "timeout without data");
        log = new StorageEvents { Available = true };
        Check(log.Summary().Contains("не найдено") && log.ForAi().Contains("total=0 "), "empty completed scan");
        log.Add("other", 7, 2);
        log.Add("disk", 129, 2);
        log.Add("iaStorMadeUp", 129, 2);
        log.Add("Ntfs", 153, 2);
        log.Add("Microsoft-Windows-Ntfs", 98, 4);
        log.Add("disk", 11, 0);
        log.Add("disk", 51, null);
        log.Add("disk", 7, 5);
        log.Add(null, 129, 2);
        Check(log.Count == 0, "strict source, ID and level checks");
        log.Add("disk", 7, 2);
        log.Add("Disk", 11, 2);
        log.Add("disk", 51, 3);
        log.Add("disk", 153, 3);
        log.Add("disk", 157, 3);
        log.Add("stornvme", 129, 3);
        log.Add("StorAHCI", 129, 3);
        log.Add("storport", 129, 3);
        log.Add("iaStorAC", 129, 3);
        log.Add("Ntfs", 55, 1);
        log.Add("Microsoft-Windows-Ntfs", 98, 2);
        string report = log.ForAi();
        Check(log.Count == 11 && report.Contains("total=11 critical=1 errors=3 warnings=7"), "severity follows metadata");
        Check(report.Contains("blockErrors=1 controllerErrors=1 ioErrors=1 retries=1 removals=1 resets=4"),
            "I/O categories");
        Check(report.Contains("ntfsErrors=1 ntfsChecks=1"), "NTFS categories");
        Check(Regex.IsMatch(report, @"^[A-Za-z]+=[0-9]+(?: [A-Za-z]+=[0-9]+)*$") &&
            !report.Contains("iaStor") && !report.Contains("stornvme"), "only fixed numeric fields");
        Check(!log.Summary().Contains("stornvme") && !log.Summary().Contains("iaStorAC") &&
            log.Summary().Contains("Сбросы устройств 4"), "summary has no provider names");
        log.Truncated = true;
        Check(log.Summary().Contains("Часть") && log.ForAi().Contains("truncated=1 total=11"), "incomplete counts marked");
        return assertions;
    }
}
