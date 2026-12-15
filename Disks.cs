using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Puls
{
    internal sealed partial class Dashboard
    {
        private int chosenSlot = -1;

        private void Choose(Disk disk)
        {
            selected = disk.Number;
            chosenModel = disk.Model;
            chosenSlot = m.StorageData.Disks.IndexOf(disk);
        }

        private static TextBlock DiskTip(string name)
        {
            return new TextBlock { Text = name, MaxWidth = 280, TextWrapping = TextWrapping.Wrap };
        }

        private void Home()
        {
            content.Children.Clear();
            Section("Система", "Последняя минута");
            var graphs = new UniformGrid { Columns = 2 };
            cpuLine = new Spark(m.History, s => s.Cpu, Mint);
            ramLine = new Spark(m.History, s => s.Memory, Sky);
            cpu = Text("—", 26, Mint, true);
            ram = Text("—", 26, Sky, true);
            ramBytes = Text("", 11.5, Dim);
            var p = Card(Column(Text("Процессор", 13, Fore, true), cpu, Gap(cpuLine, 4), Gap(Text("Загрузка всех ядер", 11.5, Dim), 5)));
            var q = Card(Column(Text("Память", 13, Fore, true), ram, Gap(ramLine, 4), Gap(ramBytes, 5)));
            p.Margin = new Thickness(0, 9, 5, 0);
            q.Margin = new Thickness(5, 9, 0, 0);
            graphs.Children.Add(p);
            graphs.Children.Add(q);
            content.Children.Add(graphs);
            var io = new UniformGrid { Columns = 3 };
            read = Text("—", 15, Fore, true);
            write = Text("—", 15, Fore, true);
            busy = Text("—", 15, Fore, true);
            io.Children.Add(Column(Text("↓  Чтение", 12, Mint), Gap(read, 3)));
            io.Children.Add(Column(Text("↑  Запись", 12, Sky), Gap(write, 3)));
            io.Children.Add(Column(Text("Активность", 12, Dim), Gap(busy, 3)));
            content.Children.Add(Card(io));
            Section("Накопители", "Нажмите для SMART");
            if (!HasStorage()) return;
            var state = m.StorageData;
            var shown = new HashSet<Volume>();
            foreach (var disk in state.Disks.OrderBy(d => d.Letters == "" ? "~" : d.Letters))
            {
                var volumes = state.Volumes.Where(v => disk.Letters.Split(' ').Contains(v.Letter)).ToList();
                var level = DiskLevel(disk);
                var temp = Text(Format.Temperature(disk.Temperature), 16, TempTone(disk), true);
                var model = Text(Format.Name(disk) + (disk.Letters == "" && disk.Number < 0 ? "" : "   " + disk.Model), 14, Fore, true);
                model.ToolTip = DiskTip(disk.Model);
                var lines = Column(Row(model, temp));
                var tags = new[] { disk.Bus, disk.Media, disk.Wear.HasValue ? "Износ " + disk.Wear + "%" : "" };
                var info = Text(string.Join("  ·  ", tags.Where(t => t != "")), 12, Dim);
                string status = level > 0 ? (level == 2 ? "Критично" : "Внимание") : Format.WindowsHealth(disk);
                lines.Children.Add(Gap(Row(info, Text(status + "  ›", 12, Tone(level), true)), 2));
                foreach (var v in volumes) if (shown.Add(v)) lines.Children.Add(VolumeBar(v, volumes.Count > 1));
                var b = ActionButton(lines, () => { Choose(disk); Select(1); });
                AutomationProperties.SetName(b, "Открыть SMART · " + model.Text + " · " + temp.Text + " · " + status);
                b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                b.Padding = new Thickness(14, 11, 14, 12);
                b.Background = Surface;
                b.FontWeight = FontWeights.Normal;
                content.Children.Add(Gap(b, 9));
            }
            foreach (var v in state.Volumes.Where(v => !shown.Contains(v)))
                content.Children.Add(Card(VolumeBar(v, true)));
        }

        private FrameworkElement VolumeBar(Volume v, bool showLetter)
        {
            double used = v.Total == 0 ? 0 : Math.Max(0, Math.Min(1, 1d - (double)v.Free / v.Total));
            var issue = m.Issues.FirstOrDefault(i => i.Volume == v);
            Brush fill = issue == null ? Sky : Tone(issue.Level);
            var grid = new Grid { Height = 5, Background = Brushes.Transparent };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(used, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - used, GridUnitType.Star) });
            var bg = new Border { CornerRadius = new CornerRadius(3), Background = Track };
            Grid.SetColumnSpan(bg, 2);
            grid.Children.Add(bg);
            grid.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = fill });
            string line = (showLetter ? v.Letter + "   " : "") + "Свободно " + Format.Amount(v.Free) + " из " + Format.Amount(v.Total);
            return Gap(Column(grid, Gap(Row(Text(line, 12, Dim), Text(Format.Percent(used * 100) + " занято", 12, issue == null ? Dim : fill)), 5)), 10);
        }

        private int DiskLevel(Disk d)
        {
            Issue i = m.Issues.FirstOrDefault(a => a.Disk == d);
            return i == null ? (d.Health == "Unknown" ? -1 : 0) : i.Level;
        }

        private Brush TempTone(Disk d)
        {
            if (!d.Temperature.HasValue) return Dim;
            if (d.CriticalTemperature >= 30 && d.CriticalTemperature <= 125 && d.Temperature >= d.CriticalTemperature) return Red;
            return d.Temperature >= Health.TemperatureLimit(d, Pref.SsdLimit, Pref.HddLimit) ? Amber : Fore;
        }

        private bool HasStorage()
        {
            if (m.StorageData != null) return true;
            content.Children.Add(Card(Paragraph("Считываю состояние накопителей…")));
            return false;
        }

        private static void Stat(StackPanel panel, string caption, string value, Brush tone = null)
        {
            // Constrain both sides, including unusually long error counters and volume totals.
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var label = Text(caption, 13, Dim);
            label.Margin = new Thickness(0, 0, 5, 0);
            var amount = Text(value, 13, tone ?? Fore, true);
            amount.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(amount, 1);
            row.Children.Add(label);
            row.Children.Add(amount);
            if (panel.Children.Count > 0) {
                panel.Children.Add(Gap(new Border { Height = 1, Background = Track, Opacity = .65 }, 6));
                Gap(row, 6);
            }
            panel.Children.Add(row);
        }

        private void Details()
        {
            content.Children.Clear();
            if (!HasStorage()) return;
            if (m.StorageData.Disks.Count == 0)
            {
                if (string.IsNullOrEmpty(m.StorageData.Error))
                    content.Children.Add(Card(Paragraph("Сведения о физических дисках недоступны.")));
                return;
            }
            var disks = m.StorageData.Disks.OrderBy(x => x.Letters == "" ? "~" : x.Letters).ToList();
            var candidates = disks.Where(x => x.Number == selected && x.Model == chosenModel).ToList();
            var d = candidates.FirstOrDefault(x => m.StorageData.Disks.IndexOf(x) == chosenSlot)
                ?? candidates.FirstOrDefault() ?? disks[0];
            Choose(d);
            var nav = new UniformGrid { Columns = Math.Min(3, disks.Count) };
            foreach (var item in disks)
            {
                var letters = item.Letters.Split(new[] { '·' }, StringSplitOptions.RemoveEmptyEntries);
                string shortName = letters.Length > 1 ? letters[0].Trim() + " +" + (letters.Length - 1) :
                    letters.Length == 0 && item.Number < 0 ? "№" + (nav.Children.Count + 1) : Format.Name(item);
                var caption = shortName + "   " + Format.Temperature(item.Temperature);
                var t = Text(caption, 13, item == d ? Mint : Dim, true);
                t.TextAlignment = TextAlignment.Center;
                var b = ActionButton(t, () => { Choose(item); Details(); scroll.ScrollToHome(); });
                string description = item.Model + " · " + (item.Letters == "" ? caption : item.Letters + " · " + Format.Temperature(item.Temperature));
                b.ToolTip = DiskTip(description);
                AutomationProperties.SetName(b, description + (item == d ? " · выбран" : ""));
                b.Margin = new Thickness(2, 3, 2, 0);
                b.Background = item == d ? shades[1] : Surface;
                nav.Children.Add(b);
            }
            content.Children.Add(Gap(nav, 10));
            string kind = string.Join("  ·  ", new[] { d.Bus, d.Media, d.Size > 0 ? Format.Amount(d.Size) : "", d.Number >= 0 ? "Диск " + d.Number : "" }.Where(x => x != ""));
            var title = Text(d.Model, 17, Fore, true);
            title.ToolTip = DiskTip(d.Model);
            content.Children.Add(Gap(title, 12));
            content.Children.Add(Gap(Text(kind, 12, Dim), 2));
            var main = new UniformGrid { Columns = 3 };
            main.Children.Add(Column(Text("Температура", 12, Dim), Gap(Text(Format.Temperature(d.Temperature), 18, TempTone(d), true), 1)));
            main.Children.Add(Column(Text("Износ", 12, Dim), Gap(Text(Format.Percent(d.Wear), 18, d.Wear >= 90 ? Amber : Fore, true), 1)));
            main.Children.Add(Column(Text("Наработка", 12, Dim), Gap(Text(Format.Count(d.PowerOnHours, " ч"), 17, Fore, true), 2)));
            content.Children.Add(Card(main));
            var stats = Column();
            Stat(stats, "Состояние Windows", Format.WindowsHealth(d), d.Health == "Healthy" ? Mint : d.Health == "Unknown" ? Dim : Amber);
            if (d.Bus == "NVMe" || d.CriticalWarning.HasValue)
            {
                Stat(stats, "Критические флаги NVMe", d.CriticalWarning == 0 ? "Нет" : d.CriticalWarning.HasValue ?
                    "0x" + d.CriticalWarning.Value.ToString("X2") : "—", d.CriticalWarning > 0 ? Red : Fore);
                Stat(stats, "Ошибки носителя", Format.Count(d.MediaErrors), d.MediaErrors > 0 ? Red : Fore);
                Stat(stats, "Резерв блоков / порог", Format.Percent(d.AvailableSpare) + " / " + Format.Percent(d.SpareThreshold));
                Stat(stats, "Прочитано / записано", Format.Units(d.DataUnitsRead) + " / " + Format.Units(d.DataUnitsWritten));
                Stat(stats, "Включений", Format.Count(d.PowerCycles));
                Stat(stats, "Нештатных отключений", Format.Count(d.UnsafeShutdowns));
            }
            if (d.Bus != "NVMe" || d.ReadErrorsUncorrected != null || d.WriteErrorsUncorrected != null)
                Stat(stats, "Ошибки чтения / записи", Format.Count(d.ReadErrorsUncorrected) + " / " + Format.Count(d.WriteErrorsUncorrected));
            if (d.WarningTemperature.HasValue || d.CriticalTemperature.HasValue)
                Stat(stats, "Нагрев · пороги диска", Format.Temperature(d.WarningTemperature) + " / " + Format.Temperature(d.CriticalTemperature));
            Stat(stats, "Оповещение при нагреве", Format.Temperature(Health.TemperatureLimit(d, Pref.SsdLimit, Pref.HddLimit)));
            content.Children.Add(Card(stats));
            string note = d.CriticalWarning.HasValue ?
                "Износ — оценка производителя. Счётчики накопительные за всё время работы диска." :
                "Прочерк означает, что датчик недоступен. Дополнительные данные могут потребовать прав администратора.";
            content.Children.Add(Gap(Paragraph(note, Dim, 12), 9));
        }
    }
}
