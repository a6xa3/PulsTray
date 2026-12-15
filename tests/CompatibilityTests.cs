using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Puls;

// Synthetic provider rows and descriptor bytes. No live hardware, WMI or admin access.
internal static class CompatibilityTests
{
    private static int assertions;

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("Compatibility: " + description);
        assertions++;
    }

    private static Storage.Device Device(string id, int number, string bus = "SATA")
    {
        return new Storage.Device {
            Id = id, CounterId = "4", Disk = new Disk { Number = number, Model = "Example",
                Size = 1000000000, Bus = bus, Health = "Healthy" }
        };
    }

    private static void Match(Storage.Device p, params Storage.Device[] os)
    {
        Storage.MatchDisks(new List<Storage.Device> { p }, new List<Storage.Device>(os));
    }

    internal static int Run()
    {
        assertions = 0;
        var saved = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Check(Storage.Letter('i') == "I:" && Storage.Letter((ushort)73) == "I:", "invariant CIM char16");
            Check(Storage.Letter(null) == null && Storage.Letter(0) == null &&
                Storage.Letter("net") == null && Storage.Letter(65535) == null, "missing or invalid letters");

            var p = Device("alpha", -1);
            var local = Device("ALPHA", 7);
            local.Disk.Health = "Warning";
            Match(p, local);
            Check(p.Disk.Number == 7 && p.Disk.Health == "Warning", "stable identity and stricter health");
            p = Device("alpha", -1);
            Match(p, Device("different", 4));
            Check(p.Disk.Number == -1, "conflicting IDs");
            Match(p, Device("alpha", 4, "USB"));
            Check(p.Disk.Number == -1, "conflicting buses");
            Match(p, Device("alpha", 4), Device("alpha", 7));
            Check(p.Disk.Number == -1, "repeated identifier in Windows");
            var twin = Device("alpha", -1);
            Storage.MatchDisks(new List<Storage.Device> { p, twin }, new List<Storage.Device> { local });
            Check(p.Disk.Number == -1 && twin.Disk.Number == -1, "repeated physical identifier");
            p = Device("", -1);
            Match(p, Device("", 4), Device("", 7));
            Check(p.Disk.Number == -1, "ambiguous identical models");
            Match(p, Device("", 4));
            Check(p.Disk.Number == 4, "unique matching geometry and device number");
        }
        finally { Thread.CurrentThread.CurrentCulture = saved; }

        var letters = new Dictionary<string, int>();
        Storage.AddLetter(letters, "X:", 5);
        Storage.AddLetter(letters, "Y:", 5);
        Storage.AddLetter(letters, null, 2);
        Check(letters.Count == 2 && letters["X:"] == letters["Y:"], "two volumes, one physical disk");
        Storage.AddLetter(letters, "Y:", 2);
        Storage.AddLetter(letters, "Y:", 5);
        Check(letters["Y:"] == -1, "ambiguous association remains unassigned");
        Check(Storage.BusName(17) == "NVMe" && Storage.BusName(7) == "USB" &&
            Storage.BusName(15) == "VHD" && Storage.BusName(99) == "", "bus enumeration");

        var bytes = new byte[32];
        bytes[0] = 1;
        bytes[8] = 3;
        bytes[25] = 2;
        Check(Nvme.SingleExtent(bytes, 32) == 3, "aligned single-extent layout");
        Check(Nvme.SingleExtent(bytes, 31) == -1 && Nvme.SingleExtent(null, 32) == -1, "short extent");
        bytes[0] = 2;
        Check(Nvme.SingleExtent(bytes, 32) == -1, "multi-extent volume");
        Check(Nvme.VolumeDisk("invalid") == -1 && Nvme.BusType(-1) == 0 &&
            Nvme.DeviceSensor(-1).Temperature == null, "invalid handles rejected before native calls");

        var devices = new List<Disk>();
        Check(Storage.StatusNote(devices, true) != null, "no storage provider");
        var disk = Device("", 2, "NVMe").Disk;
        devices.Add(disk);
        Check(Storage.StatusNote(devices, true) != null, "missing SMART despite Windows Healthy");
        disk.Temperature = 45;
        disk.Wear = 0;
        disk.MediaErrors = 0;
        disk.CriticalWarning = 0;
        Check(Storage.StatusNote(devices, true) == null, "reported zero is a valid counter");
        Check(Storage.StatusNote(devices, false) != null, "incomplete enumeration");
        disk.Health = "Unknown";
        Check(Storage.StatusNote(devices, true) != null, "missing Windows health");
        devices.Clear();
        devices.Add(Device("", 1, "USB").Disk);
        Check(Storage.StatusNote(devices, true) != null, "USB bridge without sensors");
        return assertions;
    }
}
