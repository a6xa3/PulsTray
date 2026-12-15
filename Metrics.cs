using System;
using System.Runtime.InteropServices;
using System.Security;

namespace Puls
{
    internal sealed class Sample
    {
        public double? Cpu, Memory, ReadSpeed, WriteSpeed, DiskBusy;
        public ulong TotalRam, AvailableRam;
        public TimeSpan Uptime;
    }

    // Keep one sampler alive between ticks: CPU times and PDH rates need two readings.
    internal sealed class Metrics : IDisposable
    {
        private readonly object gate = new object();
        private bool disposed, haveCpu;
        private ulong lastTick, lastIdle, lastTotal, retryAt;
        private readonly bool multipleGroups = GetActiveProcessorGroupCount() > 1;
        private IntPtr query, read, write, idle, allProcessors;
        private int invalidSamples;

        internal Sample Read()
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("Metrics");
                ulong now = GetTickCount64();
                var sample = new Sample { Uptime = TimeSpan.FromMilliseconds(now) };
                // Discard the interval spanning a suspend or a long sampling pause.
                bool continuous = now > lastTick && now - lastTick <= 30000;
                lastTick = now;

                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                if (GlobalMemoryStatusEx(ref memory) && memory.Total > 0 && memory.Available <= memory.Total)
                {
                    sample.TotalRam = memory.Total;
                    sample.AvailableRam = memory.Available;
                    sample.Memory = 100.0 * (memory.Total - memory.Available) / memory.Total;
                }

                ulong idleTime, kernelTime, userTime;
                // GetSystemTimes reports only the calling thread's processor group.
                if (!multipleGroups && GetSystemTimes(out idleTime, out kernelTime, out userTime))
                {
                    // Windows counts idle ticks as part of kernel time.
                    ulong total = kernelTime + userTime;
                    if (continuous && haveCpu && total > lastTotal && idleTime >= lastIdle)
                    {
                        ulong elapsed = total - lastTotal;
                        ulong resting = idleTime - lastIdle;
                        sample.Cpu = 100.0 * (elapsed - Math.Min(resting, elapsed)) / elapsed;
                    }
                    lastIdle = idleTime;
                    lastTotal = total;
                    haveCpu = true;
                }
                else haveCpu = false;

                // Missing PDH or denied performance counters must not discard RAM and uptime.
                try { ReadCounters(sample, now, continuous); }
                catch (DllNotFoundException) { DisablePdh(); }
                catch (EntryPointNotFoundException) { DisablePdh(); }
                catch (BadImageFormatException) { DisablePdh(); }
                catch (SecurityException) { DisablePdh(); }
                return sample;
            }
        }

        private void ReadCounters(Sample sample, ulong now, bool continuous)
        {
            if (query == IntPtr.Zero)
            {
                if (now < retryAt) return;
                retryAt = now + 60000;
                IntPtr handle;
                if (PdhOpenQueryW(null, IntPtr.Zero, out handle) != 0) return;
                query = handle;
                const string disk = @"\PhysicalDisk(_Total)\";
                read = AddCounter(disk + "Disk Read Bytes/sec");
                write = AddCounter(disk + "Disk Write Bytes/sec");
                idle = AddCounter(disk + "% Idle Time");
                if (multipleGroups) allProcessors = AddCounter(@"\Processor Information(_Total)\% Processor Time");
                continuous = false;
            }
            if (PdhCollectQueryData(query) != 0)
            {
                CloseQuery();
                retryAt = now + 60000;
                return;
            }
            if (!continuous) return;

            if (multipleGroups)
            {
                double? cpu = CounterValue(allProcessors);
                if (cpu.HasValue) sample.Cpu = Math.Min(100.0, cpu.Value);
            }
            sample.ReadSpeed = CounterValue(read);
            sample.WriteSpeed = CounterValue(write);
            // % Disk Time can exceed 100 with concurrent I/O. Use the idle fraction.
            double? free = CounterValue(idle);
            if (free.HasValue) sample.DiskBusy = Math.Max(0.0, 100.0 - free.Value);
            if (sample.ReadSpeed.HasValue || sample.WriteSpeed.HasValue || free.HasValue ||
                (multipleGroups && sample.Cpu.HasValue))
                invalidSamples = 0;
            else if (++invalidSamples >= 3)
            {
                CloseQuery();
                retryAt = now + 60000;
            }
        }

        private IntPtr AddCounter(string name)
        {
            IntPtr counter;
            return PdhAddEnglishCounterW(query, name, IntPtr.Zero, out counter) == 0
                ? counter : IntPtr.Zero;
        }

        private static double? CounterValue(IntPtr counter)
        {
            const uint AsDouble = 0x200, NoCap100 = 0x8000;
            CounterSample sample;
            if (counter == IntPtr.Zero ||
                PdhGetFormattedCounterValue(counter, AsDouble | NoCap100, IntPtr.Zero, out sample) != 0 ||
                sample.Status > 1 || sample.Value < 0 || double.IsNaN(sample.Value) || double.IsInfinity(sample.Value))
                return null;
            return sample.Value;
        }

        private void DisablePdh()
        {
            retryAt = ulong.MaxValue;
            CloseQuery();
        }

        private void CloseQuery()
        {
            if (query != IntPtr.Zero)
            {
                try { PdhCloseQuery(query); }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
                catch (BadImageFormatException) { }
                catch (SecurityException) { }
            }
            query = read = write = idle = allProcessors = IntPtr.Zero;
            invalidSamples = 0;
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                CloseQuery();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, Load;
            public ulong Total, Available, PageFile, AvailablePageFile, Virtual, AvailableVirtual, Extended;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct CounterSample
        {
            [FieldOffset(0)] public uint Status;
            [FieldOffset(8)] public double Value;
        }

        [DllImport("kernel32.dll")]
        private static extern ushort GetActiveProcessorGroupCount();
        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();
        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);
        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr queryHandle);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint PdhAddEnglishCounterW(IntPtr queryHandle, string path, IntPtr user, out IntPtr counter);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr queryHandle);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterSample value);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr queryHandle);
    }
}
