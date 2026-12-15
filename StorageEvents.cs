using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

namespace Puls
{
    // Historical signals for the whole PC. Never attach these counts to a specific disk.
    internal sealed class StorageEvents
    {
        private const int Limit = 512, QueryBudgetMs = 1800;
        private static readonly string[] Disk = { "disk", "Disk", "DISK" };
        private static readonly string[] Ntfs = { "Ntfs", "NTFS", "Microsoft-Windows-Ntfs", "Microsoft-Windows-NTFS" };
        private static readonly string[] Storage = { "storahci", "storport", "stornvme", "StorAHCI", "StorPort", "StorNVMe" };
        private static readonly string[] Intel = { "iaStor", "iaStorA", "iaStorAC", "iaStorAV", "iaStorAVC", "iaStorV", "iaStorVD", "iaStorE" };
        private static readonly string Filter = "<QueryList><Query Id='0' Path='System'>" +
            Select(Disk, 7, 11, 51, 153, 157) + Select(Ntfs, 55, 98) +
            Select(Storage, 129) + Select(Intel, 129) + "</Query></QueryList>";
        private static int active;

        public bool Available, Truncated;
        public int Count;
        private int critical, errors, warnings;
        private int block, controller, io, retry, removal, reset, fs, check;

        // Restrict the query at the Windows Event Log service. Level 4 includes normal
        // informational NTFS 98 records and must not be interpreted as a filesystem problem.
        private static string Select(string[] providers, params int[] ids)
        {
            string names = String.Join(" or ", providers.Select(s => "@Name='" + s + "'"));
            string codes = String.Join(" or ", ids.Select(n => "EventID=" + n.ToString(CultureInfo.InvariantCulture)));
            return "<Select Path='System'>*[System[TimeCreated[timediff(@SystemTime) &lt;= 604800000" +
                " and timediff(@SystemTime) &gt;= 0] and (Level=1 or Level=2 or Level=3)" +
                " and Provider[" + names + "] and (" + codes + ")]]</Select>";
        }

        internal static StorageEvents Read()
        {
            // ReadEvent accepts a timeout, but opening the native log handle can also stall.
            // Never queue a second worker while Windows is still servicing the first.
            if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
                return new StorageEvents { Truncated = true };
            var scan = Task.Run(() =>
            {
                try { return ReadSystem(); }
                finally { Interlocked.Exchange(ref active, 0); }
            });
            try
            {
                return scan.Wait(QueryBudgetMs + 400) ? scan.Result : new StorageEvents { Truncated = true };
            }
            catch (AggregateException) { return new StorageEvents(); }
        }

        private static StorageEvents ReadSystem()
        {
            var result = new StorageEvents();
            var timer = Stopwatch.StartNew();
            try
            {
                var query = new EventLogQuery("System", PathType.LogName, Filter)
                    { ReverseDirection = true, TolerateQueryErrors = false };
                using (var reader = new EventLogReader(query) { BatchSize = 32 })
                {
                    for (int n = 0; n <= Limit; n++)
                    {
                        long remaining = QueryBudgetMs - timer.ElapsedMilliseconds;
                        if (remaining <= 0) break;
                        using (var entry = reader.ReadEvent(TimeSpan.FromMilliseconds(remaining)))
                        {
                            if (entry == null)
                            {
                                if (timer.ElapsedMilliseconds >= QueryBudgetMs) break;
                                result.Available = true;
                                return result;
                            }
                            // Never format messages, enumerate properties, or retain records.
                            if (n == Limit) break;
                            result.Add(entry.ProviderName, entry.Id, entry.Level);
                        }
                    }
                }
                result.Truncated = true;
            }
            catch (TimeoutException) { result.Truncated = true; }
            catch (EventLogException) { result.Truncated = result.Count > 0; }
            catch (UnauthorizedAccessException) { result.Truncated = result.Count > 0; }
            catch (SecurityException) { result.Truncated = result.Count > 0; }
            return result;
        }

        internal void Add(string provider, int id, int? level)
        {
            if (!(level >= 1 && level <= 3)) return;
            var comparer = StringComparer.OrdinalIgnoreCase;
            if (Disk.Contains(provider, comparer))
            {
                switch (id)
                {
                    case 7: block++; break;
                    case 11: controller++; break;
                    case 51: io++; break;
                    case 153: retry++; break;
                    case 157: removal++; break;
                    default: return;
                }
            }
            else if (Ntfs.Contains(provider, comparer))
            {
                if (id == 55) fs++;
                else if (id == 98) check++;
                else return;
            }
            else if (id == 129 && (Storage.Contains(provider, comparer) || Intel.Contains(provider, comparer))) reset++;
            else return;

            if (level == 1) critical++;
            else if (level == 2) errors++;
            else warnings++;
            Count++;
            Available = true;
        }

        internal string Summary()
        {
            if (!Available) return Truncated ? "Проверка журнала Windows не уложилась в отведённое время." :
                "Системный журнал Windows недоступен.";
            if (Count == 0) return "За 7 дней в журнале Windows не найдено выбранных ошибок и предупреждений накопителей.";
            var categories = new List<string>();
            Action<string, int> add = (name, count) => { if (count > 0) categories.Add(name + " " + count); };
            add("Ошибки блоков", block);
            add("Ошибки контроллера", controller);
            add("Ошибки ввода-вывода", io);
            add("Повторы операций", retry);
            add("Сбросы устройств", reset);
            add("Внезапные отключения", removal);
            add("Ошибки NTFS", fs);
            add("Проверки NTFS", check);
            string heading = Truncated ? "Часть событий за 7 дней" : "За 7 дней";
            return heading + " · критических " + critical + ", ошибок " + errors +
                ", предупреждений " + warnings + ".\n" + String.Join(" · ", categories) +
                ".\nПричину и конкретный накопитель нужно уточнить в журнале «Система».";
        }

        internal string ForAi()
        {
            string status = "storageEventsDays=7 available=" + (Available ? "1" : "0") +
                " truncated=" + (Truncated ? "1" : "0");
            if (!Available) return status;
            return status + String.Format(CultureInfo.InvariantCulture,
                " total={0} critical={1} errors={2} warnings={3} blockErrors={4} controllerErrors={5}" +
                " ioErrors={6} retries={7} removals={8} resets={9} ntfsErrors={10} ntfsChecks={11}",
                Count, critical, errors, warnings, block, controller, io, retry, removal, reset, fs, check);
        }
    }
}
