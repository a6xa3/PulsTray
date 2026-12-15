using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Puls
{
    // TBW is the manufacturer's host-write rating. It is not NAND wear or a failure date.
    internal sealed class Endurance
    {
        internal readonly int Tbw;
        internal readonly string Source;
        internal readonly double? WrittenTb, Percent;
        internal readonly bool Manual;

        private Endurance(Disk d, int limit, string source, bool manual)
        {
            Tbw = limit;
            Source = source;
            Manual = manual;
            WrittenTb = Tb(d.DataUnitsWritten);
            if (limit > 0) Percent = WrittenTb * 100.0 / limit;
        }

        internal static double? Tb(long? units)
        {
            return units >= 0 ? (double?)(units.Value * 0.000000512m) : null;
        }

        // Capacity in marketing GB. Match the complete normalized family and verify actual
        // physical capacity independently. Refuse ambiguous suffixes and near misses.
        private static readonly Dictionary<string, Dictionary<int, int>> Table = BuildTable();
        private static Dictionary<string, Dictionary<int, int>> BuildTable()
        {
            var result = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
            Action<string, int[]> add = (families, pairs) => {
                var values = new Dictionary<int, int>();
                for (int i = 0; i < pairs.Length; i += 2) values.Add(pairs[i], pairs[i + 1]);
                foreach (string family in families.Split('|')) result.Add(family, values);
            };
            // Sources and regional qualifications in docs/endurance.md.
            add("YMTC PC41Q", new[] { 512,150, 1000,300, 2000,600 });
            add("LEXAR ARES|LEXAR NM790", new[] { 512,500, 1000,1000, 2000,1500, 4000,3000, 8000,6000 });
            add("LEXAR ARES PRO|LEXAR NM990", new[] { 1000,750, 2000,1500, 4000,3000 });
            add("LEXAR NM970", new[] { 512,350, 1000,750, 2000,1500, 4000,3000 });
            add("LEXAR NM800 PRO", new[] { 512,500, 1000,1000, 2000,2000 });
            add("LEXAR NM1090 PRO", new[] { 1000,700, 2000,1400, 4000,2800 });
            add("LEXAR NQ780|LEXAR THOR PRO", new[] { 512,300, 1000,600, 2000,1200, 4000,2400 });
            add("LEXAR NQ790", new[] { 500,300, 1000,600, 2000,1200, 4000,2400 });
            add("LEXAR NM710", new[] { 500,300, 1000,600, 2000,1200 });
            add("LEXAR NQ710", new[] { 500,170, 1000,340, 2000,680 });
            add("LEXAR NM620", new[] { 256,125, 512,250, 1000,500, 2000,1000 });
            add("LEXAR NM610 PRO", new[] { 250,60, 500,120, 1000,240, 2000,480 });
            add("SAMSUNG 970 EVO|SAMSUNG 970 EVO PLUS|SAMSUNG 980 PRO", new[] { 250,150, 500,300, 1000,600, 2000,1200 });
            add("SAMSUNG 970 PRO", new[] { 512,600, 1000,1200 });
            add("SAMSUNG 980", new[] { 250,150, 500,300, 1000,600 });
            add("SAMSUNG 990 EVO", new[] { 1000,600, 2000,1200 });
            add("SAMSUNG 990 EVO PLUS|SAMSUNG 990 PRO", new[] { 1000,600, 2000,1200, 4000,2400 });
            add("SAMSUNG 9100 PRO", new[] { 1000,600, 2000,1200, 4000,2400, 8000,4800 });
            return result;
        }

        private static string Model(Disk disk)
        {
            string model = (disk.Model ?? "").Trim().ToUpperInvariant();
            return Regex.Replace(model, @"\s+", " ");
        }

        internal static string ModelKey(Disk disk)
        {
            if (disk.Media == "HDD" || disk.Size == 0 || String.IsNullOrWhiteSpace(disk.Model) ||
                disk.Model == "Накопитель") return null;
            string value = Model(disk) + "\n" + disk.Size.ToString(CultureInfo.InvariantCulture);
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
        }

        private static int Catalog(Disk disk, out string source)
        {
            source = "";
            if (disk.Size == 0 || disk.Media == "HDD") return 0;
            string model = Model(disk);
            if (model.StartsWith("YMTC ", StringComparison.Ordinal))
                model = Regex.Replace(model, @"\A(YMTC PC41Q)[ -](512GB|1TB|2TB)(?:-[AB])?\z", "$1 $2");
            model = model.Replace(" SSD ", " ").Replace("NM800PRO", "NM800 PRO").Replace("NM610PRO", "NM610 PRO");
            var match = Regex.Match(model, @"\A(.+?) ([0-9]{1,4})\s*(GB|TB)\z");
            string family = match.Success ? match.Groups[1].Value : model;
            Dictionary<int, int> ratings;
            if (!Table.TryGetValue(family, out ratings)) return 0;
            int marked = 0;
            if (match.Success)
            {
                marked = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                if (marked == 0) return 0;
                if (match.Groups[3].Value == "TB") marked *= 1000;
                else if (marked >= 1024 && marked % 1024 == 0) marked = marked / 1024 * 1000;
            }
            double gb = disk.Size / 1e9;
            foreach (var entry in ratings)
            {
                if (marked != 0 && marked != entry.Key) continue;
                // 500 GB and 512 GB must not overlap. TB models may expose e.g. 1.024 TB.
                if (gb < entry.Key * .99 || gb > entry.Key * (entry.Key < 1000 ? 1.01 : 1.035)) continue;
                source = family.StartsWith("LEXAR ", StringComparison.Ordinal) ? "Lexar · Китай" :
                    family.StartsWith("YMTC ", StringComparison.Ordinal) ? "YMTC" : "Samsung";
                return entry.Value;
            }
            return 0;
        }

        internal static Endurance Get(Disk disk, Preferences pref)
        {
            if (pref != null && pref.Extra.TbwOverrides.Count > 0)
            {
                string key = ModelKey(disk);
                int manual;
                if (key != null && pref.Extra.TbwOverrides.TryGetValue(key, out manual))
                    return new Endurance(disk, manual, "Введено вручную", true);
            }
            string source;
            int tbw = Catalog(disk, out source);
            return new Endurance(disk, tbw, source, false);
        }

        internal string Share
        {
            get
            {
                if (!Percent.HasValue) return "—";
                return Percent > 0 && Percent < .01 ? "<0,01%" : Percent.Value.ToString("0.##") + "%";
            }
        }

        internal static string Rate(long? units, long? hours)
        {
            if (!(hours >= 24) || !(units >= 0)) return "—";
            return Format.Amount(units.Value * (512000.0 * 24) / hours.Value);
        }

        internal static string RequestSize(long? units, long? commands)
        {
            if (!(commands > 0) || !(units > 0)) return "—";
            return Format.Amount(units.Value * 512000.0 / commands.Value, true);
        }

        internal static string Busy(Disk disk)
        {
            if (!(disk.PowerOnHours >= 24) || !(disk.ControllerBusyMinutes >= 0)) return "—";
            double value = 100.0 * disk.ControllerBusyMinutes.Value / (disk.PowerOnHours.Value * 60.0);
            if (value > 100) return "—";
            return value > 0 && value < .01 ? "<0,01%" : value.ToString("0.##") + "%";
        }

        internal static string WarningFlags(int? flags)
        {
            if (!flags.HasValue) return "—";
            if (flags == 0) return "Нет";
            string[] labels = { "низкий резерв", "температура вне нормы", "снижение надёжности",
                "только чтение", "сбой защиты энергозависимой памяти", "ошибка постоянной памяти" };
            var selected = Enumerable.Range(0, labels.Length).Where(i => (flags & (1 << i)) != 0).Select(i => labels[i]);
            return "0x" + flags.Value.ToString("X2") + " " + string.Join(", ", selected);
        }
    }
}
