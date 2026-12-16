using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;

namespace Puls
{
    internal sealed class StorageState
    {
        public List<Disk> Disks = new List<Disk>();
        public List<Volume> Volumes = new List<Volume>();
        public string Error;
    }

    internal sealed class Disk
    {
#if !FLEET_AGENT
        internal string HistoryToken = "";
#endif
        public int Number = -1;
        public string Model = "", Bus = "", Media = "", Health = "Unknown", Letters = "";
        public ulong Size;
        public int? Temperature, Wear, CriticalWarning, AvailableSpare, SpareThreshold;
        public int? WarningTemperature, CriticalTemperature;
        public long? PowerOnHours, MediaErrors, ReadErrorsUncorrected, WriteErrorsUncorrected;
        public long? DataUnitsRead, DataUnitsWritten, PowerCycles, UnsafeShutdowns;
        public long? HostReadCommands, HostWriteCommands, ControllerBusyMinutes, ErrorLogEntries;
        public long? WarningTempMinutes, CriticalTempMinutes;
        public long? ThermalTransitions1, ThermalTransitions2, ThermalSeconds1, ThermalSeconds2;
        public int? HotSensor, SensorCount;
    }

    internal sealed class Volume
    {
        public string Letter;
        public ulong Total, Free;
    }

    internal static class Storage
    {
        private const string StorageNamespace = @"root\Microsoft\Windows\Storage";
        private static readonly string[] Buses = { "", "SCSI", "ATAPI", "ATA", "1394", "SSA",
            "FC", "USB", "RAID", "iSCSI", "SAS", "SATA", "SD", "MMC", "Virtual",
            "VHD", "Storage Spaces", "NVMe", "SCM", "UFS" };

        // A storage provider's DeviceId isn't necessarily a Windows PhysicalDrive number.
        // Keep identifiers transient and out of the snapshot shown to the user.
        internal sealed class Device
        {
            public Disk Disk;
            public string Id, CounterId;
        }

        internal static StorageState Read()
        {
            var state = new StorageState();
            ReadVolumes(state);
            var physical = new List<Device>();
            var windows = new List<Device>();
            bool complete = Query("SELECT DeviceId, UniqueId, FriendlyName, Model, Size, " +
                "MediaType, BusType, HealthStatus FROM MSFT_PhysicalDisk", delegate(ManagementBaseObject row)
            {
                Device d = Describe(row);
                d.CounterId = Text(row["DeviceId"]);
                switch (Number(Text(row["MediaType"])))
                {
                    case 3: d.Disk.Media = "HDD"; break;
                    case 4: d.Disk.Media = "SSD"; break;
                    case 5: d.Disk.Media = "SCM"; break;
                }
                physical.Add(d);
            });
            Query("SELECT Number, UniqueId, FriendlyName, Model, Size, BusType, HealthStatus FROM MSFT_Disk",
                delegate(ManagementBaseObject row)
            {
                Device d = Describe(row);
                d.CounterId = Text(row["Number"]);
                d.Disk.Number = Number(d.CounterId);
                windows.Add(d);
            });
            MatchDisks(physical, windows);
            if (physical.Count == 0)
            {
                complete = false;
                physical = windows;
                if (physical.Count == 0) ReadLegacy(physical);
            }
            var letters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (physical.Count > 0)
                Query("SELECT DiskNumber, DriveLetter FROM MSFT_Partition", delegate(ManagementBaseObject row)
                {
                    AddLetter(letters, Letter(row["DriveLetter"]), Number(Text(row["DiskNumber"])));
                });
            bool volumesOnly = physical.Count == 0;
            foreach (var volume in state.Volumes)
            {
                if (letters.ContainsKey(volume.Letter)) continue;
                int n = Nvme.VolumeDisk(volume.Letter);
                if (n < 0) continue;
                AddLetter(letters, volume.Letter, n);
                if (volumesOnly && !physical.Any(p => p.Disk.Number == n))
                    physical.Add(new Device { Disk = new Disk { Number = n, Model = "Накопитель" } });
            }
            foreach (Device source in physical)
            {
                Disk disk = source.Disk;
#if !FLEET_AGENT
                if (!String.IsNullOrEmpty(source.Id))
                    disk.HistoryToken = ExtraPrefs.Hash("history-disk-v1/" + source.Id);
#endif
                if (disk.Number >= 0)
                {
                    if (disk.Bus == "") disk.Bus = BusName(Nvme.BusType(disk.Number));
                    disk.Letters = String.Join(" · ", letters.Where(x => x.Value == disk.Number)
                        .Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal));
                    if (disk.Bus == "NVMe") ReadNvme(disk);
                }
                state.Disks.Add(disk);
            }
            if (physical.Any(p => !String.IsNullOrEmpty(p.CounterId) && (!p.Disk.Temperature.HasValue ||
                !p.Disk.PowerOnHours.HasValue || (p.Disk.Media == "SSD" && !p.Disk.Wear.HasValue))))
                ReadCounters(physical);
            foreach (Disk disk in state.Disks)
                if (disk.Number >= 0 && !disk.Temperature.HasValue &&
                    (disk.Bus == "SATA" || disk.Bus == "ATA" || disk.Bus == "SAS"))
                {
                    NvmeInfo sensor = Nvme.DeviceSensor(disk.Number);
                    disk.Temperature = sensor.Temperature;
                    disk.WarningTemperature = sensor.WarningTemperature;
                    disk.CriticalTemperature = sensor.CriticalTemperature;
                }
            state.Disks.Sort((a, b) => a.Number.CompareTo(b.Number));
            state.Error = StatusNote(state.Disks, complete) ?? state.Error;
            return state;
        }

        internal static string StatusNote(List<Disk> disks, bool complete)
        {
            if (disks.Count == 0) return "Windows не вернула данные о физических дисках.";
            if (!complete || disks.Any(d => d.Health == "Unknown" || d.Number < 0))
                return "Данные о состоянии дисков доступны частично.";
            if (disks.Any(d => !d.Temperature.HasValue || (d.Media == "SSD" && !d.Wear.HasValue)
                || (d.Bus == "NVMe" && (!d.CriticalWarning.HasValue ||
                     !d.Wear.HasValue || !d.MediaErrors.HasValue))))
                return "Часть датчиков недоступна. Проверьте показатели на вкладке SMART.";
            return null;
        }

        internal static void MatchDisks(List<Device> physical, List<Device> windows)
        {
            foreach (Device source in physical)
            {
                Disk d = source.Disk;
                bool hasId = !String.IsNullOrEmpty(source.Id);
                Func<Device, bool> sameId = w => hasId && String.Equals(w.Id, source.Id, StringComparison.OrdinalIgnoreCase);
                if (hasId && physical.Count(sameId) != 1) continue;
                var match = windows.Where(sameId).Take(2).ToList();
                if (match.Count == 0)
                {
                    // Number is only a hint. Require an unambiguous model, geometry and bus,
                    // and never use this fallback to override conflicting identifiers.
                    if (d.Size == 0 || d.Bus == "" || d.Model == "" || d.Model == "Накопитель") continue;
                    Func<Device, bool> similar = w => w.Disk.Size == d.Size && w.Disk.Bus == d.Bus &&
                        String.Equals(w.Disk.Model, d.Model, StringComparison.OrdinalIgnoreCase);
                    if (physical.Count(similar) != 1) continue;
                    match = windows.Where(similar).Take(2).ToList();
                    if (match.Count != 1 || (hasId && !String.IsNullOrEmpty(match[0].Id)) ||
                        match[0].Disk.Number != Number(source.CounterId)) continue;
                }
                if (match.Count != 1) continue;
                Disk local = match[0].Disk;
                if (local.Number < 0 || windows.Count(w => w.Disk.Number == local.Number) != 1 ||
                    (d.Size > 0 && local.Size > 0 && d.Size != local.Size) ||
                    (d.Bus != "" && local.Bus != "" && d.Bus != local.Bus)) continue;
                d.Number = local.Number;
                if (d.Bus == "") d.Bus = local.Bus;
                if (local.Health == "Unhealthy" || (local.Health == "Warning" && d.Health != "Unhealthy"))
                    d.Health = local.Health;
            }
            foreach (var duplicate in physical.Where(p => p.Disk.Number >= 0)
                .GroupBy(p => p.Disk.Number).Where(g => g.Count() > 1))
                foreach (var member in duplicate) member.Disk.Number = -1;
        }

        internal static string Letter(object value)
        {
            if (value == null) return null;
            string text = Text(value);
            int code = text.Length == 1 ? (int)text[0] : Number(text);
            if (code < 0 || code > 127) return null;
            char c = Char.ToUpperInvariant((char)code);
            return c >= 'A' && c <= 'Z' ? c + ":" : null;
        }

        internal static void AddLetter(Dictionary<string, int> map, string letter, int number)
        {
            if (letter == null || number < 0) return;
            int old;
            map[letter] = map.TryGetValue(letter, out old) && old != number ? -1 : number;
        }

        internal static string BusName(int bus)
        {
            return bus >= 0 && bus < Buses.Length ? Buses[bus] : "";
        }

        private static Device Describe(ManagementBaseObject row)
        {
            var disk = new Disk();
            disk.Model = Text(Optional(row, "Model"));
            if (disk.Model.Length == 0) disk.Model = Text(row["FriendlyName"]);
            if (disk.Model.Length == 0) disk.Model = "Накопитель";
            disk.Size = Size(row["Size"]);
            disk.Bus = BusName(Number(Text(row["BusType"])));
            switch (Text(row["HealthStatus"]))
            {
                case "0": disk.Health = "Healthy"; break;
                case "1": disk.Health = "Warning"; break;
                case "2": disk.Health = "Unhealthy"; break;
            }
            return new Device { Disk = disk, Id = Text(row["UniqueId"]) };
        }

        private static void ReadLegacy(List<Device> devices)
        {
            Query("SELECT Index, Model, Size, Status FROM Win32_DiskDrive", delegate(ManagementBaseObject row)
            {
                var disk = new Disk { Model = Text(row["Model"]), Size = Size(row["Size"]),
                    Number = Number(Text(row["Index"])) };
                // Win32_DiskDrive.Status=OK is not a storage health report.
                switch (Text(row["Status"]))
                {
                    case "Error": case "Pred Fail": disk.Health = "Unhealthy"; break;
                    case "Degraded": disk.Health = "Warning"; break;
                }
                devices.Add(new Device { Disk = disk, CounterId = Text(row["Index"]) });
            }, @"root\cimv2");
        }

        private static void ReadNvme(Disk disk)
        {
            ApplyNvme(disk, Nvme.Read(disk.Number));
        }

        internal static void ApplyNvme(Disk disk, NvmeInfo info)
        {
            disk.Temperature = info.Temperature;
            disk.Wear = info.Wear;
            disk.CriticalWarning = info.CriticalWarning;
            disk.AvailableSpare = info.AvailableSpare;
            disk.SpareThreshold = info.SpareThreshold;
            disk.PowerOnHours = info.PowerOnHours;
            disk.MediaErrors = info.MediaErrors;
            disk.WarningTemperature = info.WarningTemperature;
            disk.CriticalTemperature = info.CriticalTemperature;
            disk.DataUnitsRead = info.DataUnitsRead;
            disk.DataUnitsWritten = info.DataUnitsWritten;
            disk.PowerCycles = info.PowerCycles;
            disk.UnsafeShutdowns = info.UnsafeShutdowns;
            disk.HostReadCommands = info.HostReadCommands;
            disk.HostWriteCommands = info.HostWriteCommands;
            disk.ControllerBusyMinutes = info.ControllerBusyMinutes;
            disk.ErrorLogEntries = info.ErrorLogEntries;
            disk.WarningTempMinutes = info.WarningTempMinutes;
            disk.CriticalTempMinutes = info.CriticalTempMinutes;
            disk.HotSensor = info.HotSensor;
            disk.SensorCount = info.SensorCount;
            disk.ThermalTransitions1 = info.ThermalTransitions1;
            disk.ThermalTransitions2 = info.ThermalTransitions2;
            disk.ThermalSeconds1 = info.ThermalSeconds1;
            disk.ThermalSeconds2 = info.ThermalSeconds2;
        }

        private static void ReadCounters(List<Device> devices)
        {
            Query("SELECT DeviceId, Temperature, Wear, PowerOnHours, ReadErrorsUncorrected, " +
                "WriteErrorsUncorrected FROM MSFT_StorageReliabilityCounter", delegate(ManagementBaseObject row)
            {
                string id = Text(row["DeviceId"]);
                if (id.Length == 0) return;
                var matches = devices.Where(d => d.CounterId == id).Take(2).ToList();
                if (matches.Count != 1) return;
                Disk disk = matches[0].Disk;
                // Counter rows can refer to a physical DeviceId or a Windows Number.
                // A collision between those namespaces is not evidence of identity.
                int number = Number(id);
                if (number >= 0 && devices.Any(d => d.Disk != disk && d.Disk.Number == number)) return;
                if (disk.Bus == "Virtual" || disk.Bus == "VHD" || disk.Bus == "Storage Spaces") return;
                int temp = Number(Text(row["Temperature"]));
                if (temp > 0 && temp < 150 && !disk.Temperature.HasValue) disk.Temperature = temp;
                int wear = Number(Text(row["Wear"]));
                if ((disk.Media == "SSD" || disk.Bus == "NVMe") && !disk.Wear.HasValue &&
                    wear >= 0 && wear <= 255) disk.Wear = wear;
                disk.PowerOnHours = disk.PowerOnHours ?? Counter(row["PowerOnHours"]);
                disk.ReadErrorsUncorrected = Counter(row["ReadErrorsUncorrected"]);
                disk.WriteErrorsUncorrected = Counter(row["WriteErrorsUncorrected"]);
            });
        }

        private static long? Counter(object value)
        {
            long number;
            return Int64.TryParse(Text(value), NumberStyles.None, CultureInfo.InvariantCulture,
                out number) ? number : (long?)null;
        }

        private static ulong Size(object value)
        {
            ulong size;
            return UInt64.TryParse(Text(value), NumberStyles.None, CultureInfo.InvariantCulture,
                out size) ? size : 0;
        }

        private static object Optional(ManagementBaseObject row, string property)
        {
            try { return row[property]; }
            catch (ManagementException) { return null; }
        }

        private static string Text(object value)
        {
            return Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
        }

        private static int Number(string value)
        {
            int number;
            return Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) ? number : -1;
        }

        internal static bool Query(string wql, Action<ManagementBaseObject> read, string scope = StorageNamespace)
        {
            try
            {
                using (var search = new ManagementObjectSearcher(scope, wql))
                {
                    search.Options.Timeout = TimeSpan.FromSeconds(8);
                    search.Options.Rewindable = false;
                    using (var results = search.Get())
                        foreach (ManagementBaseObject row in results)
                            using (row) read(row);
                }
                return true;
            }
            catch (ManagementException e)
            {
                // Some providers omit Model even though FriendlyName is present.
                if (e.ErrorCode == ManagementStatus.InvalidQuery && wql.Contains("FriendlyName, Model,"))
                    return Query(wql.Replace("FriendlyName, Model,", "FriendlyName,"), read, scope);
            }
            catch (COMException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
            catch (InvalidOperationException) { }
            catch (TimeoutException) { }
            catch (InvalidCastException) { }
            catch (FormatException) { }
            catch (OverflowException) { }
            return false;
        }

        private static void ReadVolumes(StorageState state)
        {
            // Some cloud filesystems report DriveType.Fixed and mirror the size
            // of their cache drive. Prefer actual Windows volumes when available.
            var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool known = Query("SELECT DriveLetter FROM MSFT_Volume WHERE DriveType = 3",
                delegate(ManagementBaseObject row)
            {
                string letter = Letter(row["DriveLetter"]);
                if (letter != null) local.Add(letter);
            });
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); }
            catch (IOException) { drives = new DriveInfo[0]; }
            catch (UnauthorizedAccessException) { drives = new DriveInfo[0]; }
            catch (SecurityException) { drives = new DriveInfo[0]; }
            foreach (DriveInfo drive in drives)
            {
                try
                {
                    string letter = drive.Name.Substring(0, 2);
                    if (known && local.Count != 0 && !local.Contains(letter)) continue;
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    long total = drive.TotalSize, free = drive.AvailableFreeSpace;
                    if (total <= 0 || free < 0) continue;
                    state.Volumes.Add(new Volume { Letter = letter,
                        Total = (ulong)total, Free = (ulong)Math.Min(total, free) });
                }
                catch (IOException) { state.Error = "Часть томов недоступна."; }
                catch (UnauthorizedAccessException) { state.Error = "Часть томов недоступна."; }
                catch (SecurityException) { state.Error = "Часть томов недоступна."; }
            }
            if (state.Volumes.Count == 0) state.Error = "Нет сведений о свободном месте.";
        }
    }
}
