using System;
using System.Linq;
using Puls;

internal static class NvmeLogTests
{
    // Synthetic Windows protocol descriptors. No calls to a device or WMI.
    private const int Header = 48;

    private static byte[] Identify(uint version, ushort warning, ushort critical, ushort hctma)
    {
        var data = new byte[Header + 4096];
        BitConverter.GetBytes(version).CopyTo(data, Header + 80);
        BitConverter.GetBytes(warning).CopyTo(data, Header + 266);
        BitConverter.GetBytes(critical).CopyTo(data, Header + 268);
        BitConverter.GetBytes(hctma).CopyTo(data, Header + 322);
        return data;
    }

    private static byte[] Sample()
    {
        var data = new byte[Header + 512];
        BitConverter.GetBytes((ushort)313).CopyTo(data, Header + 1);
        data[Header + 3] = 100;
        data[Header + 4] = 5;
        data[Header + 5] = 8;
        return data;
    }

    private static NvmeInfo Parse(byte[] data, byte[] identify)
    {
        var info = new NvmeInfo();
        Nvme.ParseHealth(data, identify, info);
        return info;
    }

    private static bool NoManagement(NvmeInfo info)
    {
        return !info.ThermalTransitions1.HasValue && !info.ThermalTransitions2.HasValue
            && !info.ThermalSeconds1.HasValue && !info.ThermalSeconds2.HasValue;
    }

    internal static int Run()
    {
        int checks = 0;
        Action<bool, string> check = (ok, message) => {
            checks++;
            if (!ok) throw new InvalidOperationException("NVMe log: " + message);
        };
        var controller = Identify(0x00010400, 346, 355, 1);
        foreach (var invalid in new byte[][] {
            null, new byte[Header + 511], new byte[Header + 512], Enumerable.Repeat((byte)255, Header + 512).ToArray()
        })
        {
            var unavailable = Parse(invalid, controller);
            check(unavailable.Temperature == null && unavailable.HostReadCommands == null &&
                unavailable.HostWriteCommands == null && unavailable.ControllerBusyMinutes == null &&
                unavailable.ErrorLogEntries == null && unavailable.SensorCount == null &&
                unavailable.CriticalTempMinutes == null && NoManagement(unavailable), "Missing log");
        }

        var page = Sample();
        var info = Parse(page, controller);
        check(info.HostReadCommands == 0 && info.HostWriteCommands == 0 && info.ControllerBusyMinutes == 0 &&
            info.ErrorLogEntries == 0, "Valid zero counters");
        check(info.WarningTempMinutes == 0 && info.CriticalTempMinutes == 0, "Thresholds support zero minutes");
        check(info.SensorCount == null && info.HotSensor == null, "Zero Kelvin is not a sensor");
        check(NoManagement(info), "Zero thermal-management fields are ambiguous");

        BitConverter.GetBytes(1234567890123L).CopyTo(page, Header + 64);
        BitConverter.GetBytes(3456789012345L).CopyTo(page, Header + 80);
        BitConverter.GetBytes(98765L).CopyTo(page, Header + 96);
        BitConverter.GetBytes(1234L).CopyTo(page, Header + 112);
        BitConverter.GetBytes(2L).CopyTo(page, Header + 160);
        BitConverter.GetBytes(67890L).CopyTo(page, Header + 176);
        BitConverter.GetBytes(23456u).CopyTo(page, Header + 192);
        BitConverter.GetBytes(456u).CopyTo(page, Header + 196);
        ushort[] sensors = { 313, 0, UInt16.MaxValue, 268, 273, 1, 500, 324 };
        Buffer.BlockCopy(sensors, 0, page, Header + 200, 16);
        BitConverter.GetBytes(17u).CopyTo(page, Header + 216);
        BitConverter.GetBytes(6u).CopyTo(page, Header + 220);
        BitConverter.GetBytes(12345u).CopyTo(page, Header + 224);
        BitConverter.GetBytes(777u).CopyTo(page, Header + 228);
        info = Parse(page, controller);
        check(info.HostReadCommands == 1234567890123L && info.HostWriteCommands == 3456789012345L,
            "64-bit host command counts");
        check(info.ControllerBusyMinutes == 98765 && info.PowerCycles == 1234, "Busy time in minutes");
        check(info.MediaErrors == 2 && info.ErrorLogEntries == 67890, "Keep distinct error counters");
        check(info.WarningTemperature == 73 && info.CriticalTemperature == 82 &&
            info.WarningTempMinutes == 23456 && info.CriticalTempMinutes == 456, "Composite temperature history");
        check(info.Temperature == 40 && info.HotSensor == 51 && info.SensorCount == 4,
            "Sparse sensors, Celsius conversion and distinct composite value");
        check(info.ThermalTransitions1 == 17 && info.ThermalTransitions2 == 6 &&
            info.ThermalSeconds1 == 12345 && info.ThermalSeconds2 == 777, "Two independent thermal levels");

        var disk = new Disk();
        Storage.ApplyNvme(disk, info);
        foreach (var field in typeof(NvmeInfo).GetFields())
            check(Object.Equals(field.GetValue(info), typeof(Disk).GetField(field.Name).GetValue(disk)),
                "Disk mapping for " + field.Name);

        foreach (var unsupported in new byte[][] {
            null, new byte[Header + 320], Identify(0, 346, 355, 1), Identify(0x00010100, 346, 355, 1),
            Identify(UInt32.MaxValue, 346, 355, 1)
        })
        {
            info = Parse(page, unsupported);
            check(info.ControllerBusyMinutes == 98765 && info.ErrorLogEntries == 67890 &&
                info.WarningTempMinutes == null && info.CriticalTempMinutes == null &&
                info.SensorCount == null && info.HotSensor == null && NoManagement(info),
                "Do not interpret reserved bytes on unsupported controllers");
        }
        info = Parse(page, Identify(0x00010200, 346, 355, 1));
        check(info.HotSensor == 51 && info.WarningTempMinutes == 23456 && NoManagement(info), "NVMe 1.2");
        info = Parse(page, Identify(0x00010300, 0, 355, 0));
        check(info.WarningTempMinutes == null && info.CriticalTempMinutes == 456 && NoManagement(info),
            "No warning threshold or management support");
        info = Parse(page, Identify(0x00020000, 346, 0, 1));
        check(info.WarningTempMinutes == null && info.CriticalTempMinutes == null && info.ThermalTransitions1 == 17,
            "Without CCTEMP neither minute counter is valid");

        page[Header + 64 + 8] = 1;
        page[Header + 80 + 7] = 128;
        page[Header + 96 + 15] = 128;
        page[Header + 176 + 8] = 255;
        BitConverter.GetBytes(UInt32.MaxValue).CopyTo(page, Header + 192);
        BitConverter.GetBytes(UInt32.MaxValue).CopyTo(page, Header + 216);
        BitConverter.GetBytes(0x80000001u).CopyTo(page, Header + 220);
        info = Parse(page, controller);
        check(info.HostReadCommands == null && info.HostWriteCommands == null && info.ControllerBusyMinutes == null &&
            info.ErrorLogEntries == null && info.MediaErrors == 2, "Reject overflow per counter");
        check(info.WarningTempMinutes == null && info.CriticalTempMinutes == 456, "Invalid all-ones minutes");
        check(info.ThermalTransitions1 == UInt32.MaxValue && info.ThermalTransitions2 == 2147483649L,
            "Saturated and unsigned transition counters");
        return checks;
    }
}
