using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Puls
{
    // Only timestamps are kept, so restarting or elevating does not reset the automatic budget.
    internal static class Quota
    {
        internal static bool Reserve(DateTime now, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                if (file.Length > 1024) throw new InvalidDataException();
                var recent = new List<DateTime>();
                using (var reader = new StreamReader(file, System.Text.Encoding.ASCII, false, 1024, true))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        long ticks;
                        if (!long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out ticks) ||
                            ticks > DateTime.MaxValue.Ticks) throw new InvalidDataException();
                        var at = new DateTime(ticks, DateTimeKind.Utc);
                        if ((now - at).TotalHours < 24) recent.Add(at);
                    }
                }
                if (recent.Count >= 8 || recent.Any(at => (now - at).TotalMinutes < 15)) return false;
                recent.Add(now);
                file.Position = 0;
                using (var writer = new StreamWriter(file, System.Text.Encoding.ASCII, 1024, true))
                    foreach (var time in recent) writer.WriteLine(time.Ticks.ToString(CultureInfo.InvariantCulture));
                file.SetLength(file.Position);
                return true;
            }
        }
    }
}
