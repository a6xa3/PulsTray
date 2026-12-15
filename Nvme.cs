using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Puls
{
    internal sealed class NvmeInfo
    {
        public int? Temperature, Wear, CriticalWarning, AvailableSpare, SpareThreshold;
        public int? WarningTemperature, CriticalTemperature;
        public long? PowerOnHours, MediaErrors;
        public long? DataUnitsRead, DataUnitsWritten, PowerCycles, UnsafeShutdowns;
        public long? HostReadCommands, HostWriteCommands, ControllerBusyMinutes, ErrorLogEntries;
        public long? WarningTempMinutes, CriticalTempMinutes;
        public long? ThermalTransitions1, ThermalTransitions2, ThermalSeconds1, ThermalSeconds2;
        public int? HotSensor, SensorCount;
    }

    internal static class Nvme
    {
        // winioctl.h: IOCTL_STORAGE_QUERY_PROPERTY, PropertyStandardQuery.
        private const uint QueryProperty = 0x002D1400;
        private const int AdapterProtocol = 49, DeviceProtocol = 50;
        private const int AdapterTemperature = 51, DeviceTemperature = 52;
        private const int ProtocolSize = 40, HeaderSize = 8 + ProtocolSize;
        private const int Identify = 1, LogPage = 2, Controller = 1, Smart = 2;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll")]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint code,
            byte[] input, int inputSize, [Out] byte[] output, int outputSize,
            out int returned, IntPtr overlapped);

        // All device handles below request metadata only, sharing normal reads and writes.
        private static SafeFileHandle OpenDisk(int number)
        {
            string path = @"\\.\PhysicalDrive" + number.ToString(CultureInfo.InvariantCulture);
            return CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        }

        // Fallback when the Storage Management provider is unavailable. Never assign
        // a multi-extent volume to a single disk or assume that C: means disk zero.
        internal static int VolumeDisk(string letter)
        {
            if (String.IsNullOrEmpty(letter) || letter.Length != 2 || letter[0] < 'A' ||
                letter[0] > 'Z' || letter[1] != ':') return -1;
            using (var volume = CreateFile(@"\\.\" + letter, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                byte[] extents = new byte[32];
                int bytes;
                const uint GetVolumeDiskExtents = 0x00560000;
                if (volume.IsInvalid || !DeviceIoControl(volume, GetVolumeDiskExtents, null, 0,
                    extents, extents.Length, out bytes, IntPtr.Zero)) return -1;
                return SingleExtent(extents, bytes);
            }
        }

        internal static int SingleExtent(byte[] data, int bytes)
        {
            // VOLUME_DISK_EXTENTS contains an 8-byte-aligned DISK_EXTENT on Win32 and Win64.
            if (data == null || bytes < 32 || bytes > data.Length || BitConverter.ToUInt32(data, 0) != 1
                || BitConverter.ToInt64(data, 16) < 0 || BitConverter.ToInt64(data, 24) <= 0) return -1;
            return Math.Max(-1, BitConverter.ToInt32(data, 8));
        }

        internal static int BusType(int number)
        {
            if (number < 0) return 0;
            using (var disk = OpenDisk(number))
            {
                // Some drivers return only an 8-byte size header for shorter buffers.
                // Keep the bus enum only. Never decode product or serial strings.
                byte[] descriptor = new byte[4096];
                try
                {
                    int bytes;
                    if (disk.IsInvalid || !DeviceIoControl(disk, QueryProperty, new byte[12], 12,
                        descriptor, descriptor.Length, out bytes, IntPtr.Zero) || bytes < 32 ||
                        BitConverter.ToUInt32(descriptor, 0) < 32 || BitConverter.ToUInt32(descriptor, 4) < 32) return 0;
                    return BitConverter.ToInt32(descriptor, 28);
                }
                finally { Array.Clear(descriptor, 0, descriptor.Length); }
            }
        }

        // For ATA and SAS use only the generic Windows temperature descriptor.
        // The adapter may serve multiple drives, so never substitute its sensor here.
        internal static NvmeInfo DeviceSensor(int number)
        {
            var info = new NvmeInfo();
            if (number < 0) return info;
            using (var disk = OpenDisk(number))
                if (!disk.IsInvalid) ReadTemperature(disk, DeviceTemperature, info);
            return info;
        }

        internal static NvmeInfo Read(int diskNumber)
        {
            var info = new NvmeInfo();
            if (diskNumber < 0) return info;
            using (var disk = OpenDisk(diskNumber))
            {
                if (disk.IsInvalid) return info;
                byte[] health = Query(disk, AdapterProtocol, LogPage, Smart, 512);
                if (!ValidHealth(health)) health = Query(disk, DeviceProtocol, LogPage, Smart, 512);
                byte[] identify = Query(disk, AdapterProtocol, Identify, Controller, 4096);
                try { ParseHealth(health, identify, info); }
                finally { if (identify != null) Array.Clear(identify, 0, identify.Length); }
                if (!info.Temperature.HasValue || !info.WarningTemperature.HasValue
                    || !info.CriticalTemperature.HasValue)
                {
                    if (!ReadTemperature(disk, DeviceTemperature, info))
                        ReadTemperature(disk, AdapterTemperature, info);
                }
            }
            return info;
        }

        private static byte[] Query(SafeFileHandle disk, int property, int type, int page, int size)
        {
            // STORAGE_PROPERTY_QUERY + STORAGE_PROTOCOL_SPECIFIC_DATA.
            // RetainAsynEvent prevents log polling from clearing pending events.
            int retain = type == LogPage ? 1 : 0;
            int[] request = { property, 0, 3, type, page, 0, ProtocolSize, size, 0, 0, 0, retain };
            byte[] input = new byte[HeaderSize + size];
            Buffer.BlockCopy(request, 0, input, 0, HeaderSize);
            byte[] data = new byte[input.Length];
            int bytes;
            if (!DeviceIoControl(disk, QueryProperty, input, input.Length,
                data, data.Length, out bytes, IntPtr.Zero) || bytes != data.Length
                || BitConverter.ToInt32(data, 0) != HeaderSize
                || BitConverter.ToInt32(data, 4) < HeaderSize
                || BitConverter.ToInt32(data, 8) != 3
                || BitConverter.ToInt32(data, 12) != type
                || BitConverter.ToInt32(data, 16) != page
                // ProtocolDataOffset is relative to ProtocolSpecificData.
                || BitConverter.ToInt32(data, 24) != ProtocolSize
                || BitConverter.ToInt32(data, 28) != size) return null;
            return data;
        }

        private static bool ValidHealth(byte[] data)
        {
            if (data == null || data.Length != HeaderSize + 512) return false;
            // Some bridges return a dummy page of zeroes or FF bytes.
            for (int i = HeaderSize + 1; i < data.Length; i++)
                if (data[i] != data[HeaderSize]) return true;
            return false;
        }

        // Offsets below are relative to the payload, after the Windows descriptor.
        // NVMe Base Specification 2.3, figures 210 (SMART) and 328 (Identify).
        internal static void ParseHealth(byte[] data, byte[] identify, NvmeInfo info)
        {
            const int start = HeaderSize;
            uint version = 0;
            bool thermalManagement = false;
            if (identify != null && identify.Length == HeaderSize + 4096)
            {
                version = BitConverter.ToUInt32(identify, start + 80);
                if (version >= 0x00030000) version = 0;
                if (version >= 0x00010200)
                    SetThresholds(info, BitConverter.ToUInt16(identify, start + 266) - 273,
                        BitConverter.ToUInt16(identify, start + 268) - 273);
                // HCTMA bit 0 marks support for host-controlled thermal management.
                thermalManagement = version >= 0x00010300 && BitConverter.ToUInt16(identify, start + 322) == 1;
            }
            if (!ValidHealth(data)) return;

            // nvme.h: NVME_HEALTH_INFO_LOG. PercentageUsed can exceed 100.
            info.CriticalWarning = data[start];
            info.Temperature = Celsius(BitConverter.ToUInt16(data, start + 1) - 273);
            if (data[start + 3] <= 100) info.AvailableSpare = data[start + 3];
            if (data[start + 4] <= 100) info.SpareThreshold = data[start + 4];
            info.Wear = data[start + 5];
            // Each raw DataUnit represents 1000 blocks of 512 bytes.
            info.DataUnitsRead = Counter(data, start + 32);
            info.DataUnitsWritten = Counter(data, start + 48);
            info.HostReadCommands = Counter(data, start + 64);
            info.HostWriteCommands = Counter(data, start + 80);
            info.ControllerBusyMinutes = Counter(data, start + 96);
            info.PowerCycles = Counter(data, start + 112);
            info.PowerOnHours = Counter(data, start + 128);
            info.UnsafeShutdowns = Counter(data, start + 144);
            info.MediaErrors = Counter(data, start + 160);
            info.ErrorLogEntries = Counter(data, start + 176);

            if (version < 0x00010200) return;
            // These counters are forced to zero if their respective thresholds
            // are absent. A generic Windows temperature limit is not sufficient.
            if (info.CriticalTemperature.HasValue)
            {
                if (info.WarningTemperature.HasValue)
                    info.WarningTempMinutes = TemperatureMinutes(data, start + 192);
                info.CriticalTempMinutes = TemperatureMinutes(data, start + 196);
            }
            int count = 0;
            for (int i = 0; i < 8; i++)
            {
                int? sensor = Celsius(BitConverter.ToUInt16(data, start + 200 + 2 * i) - 273);
                if (!sensor.HasValue) continue;
                count++;
                if (!info.HotSensor.HasValue || sensor > info.HotSensor) info.HotSensor = sensor;
            }
            if (count > 0) info.SensorCount = count;
            if (!thermalManagement) return;
            info.ThermalTransitions1 = ThermalCounter(data, start + 216);
            info.ThermalTransitions2 = ThermalCounter(data, start + 220);
            info.ThermalSeconds1 = ThermalCounter(data, start + 224);
            info.ThermalSeconds2 = ThermalCounter(data, start + 228);
        }

        private static long? TemperatureMinutes(byte[] data, int offset)
        {
            // An all-ones minute field would imply over eight millennia of operation.
            uint value = BitConverter.ToUInt32(data, offset);
            return value == UInt32.MaxValue ? (long?)null : value;
        }

        private static long? ThermalCounter(byte[] data, int offset)
        {
            // Zero means "never" OR "not implemented". A saturated counter
            // stays at FFFFFFFFh; use an unsigned read so it never becomes -1.
            uint value = BitConverter.ToUInt32(data, offset);
            return value == 0 ? (long?)null : value;
        }

        private static long? Counter(byte[] data, int offset)
        {
            // NVMe counters are unsigned 128-bit. Never truncate an overflow to zero.
            long value = BitConverter.ToInt64(data, offset);
            if (value < 0 || BitConverter.ToUInt64(data, offset + 8) != 0) return null;
            return value;
        }

        private static void SetThresholds(NvmeInfo info, int warning, int critical)
        {
            int? w = info.WarningTemperature ?? (warning >= 30 && warning <= 125 ? (int?)warning : null);
            int? c = info.CriticalTemperature ?? (critical >= 30 && critical <= 125 ? (int?)critical : null);
            if (w > c) return;
            info.WarningTemperature = w;
            info.CriticalTemperature = c;
        }

        private static bool ReadTemperature(SafeFileHandle disk, int property, NvmeInfo info)
        {
            byte[] input = new byte[12], output = new byte[512];
            input[0] = (byte)property;
            int bytes;
            if (!DeviceIoControl(disk, QueryProperty, input, input.Length,
                output, output.Length, out bytes, IntPtr.Zero) || bytes < 40
                || BitConverter.ToInt32(output, 0) != 40
                || BitConverter.ToInt32(output, 4) < 40
                || BitConverter.ToUInt16(output, 12) == 0) return false;
            SetThresholds(info, BitConverter.ToInt16(output, 10), BitConverter.ToInt16(output, 8));
            // STORAGE_TEMPERATURE_DATA_DESCRIPTOR: first sensor, normally composite.
            info.Temperature = info.Temperature ?? Celsius(BitConverter.ToInt16(output, 26));
            return info.Temperature.HasValue;
        }

        private static int? Celsius(int value)
        {
            // Reject invalid Kelvin values and STORAGE_TEMPERATURE_VALUE_NOT_REPORTED.
            return value >= -60 && value <= 150 ? (int?)value : null;
        }
    }
}
