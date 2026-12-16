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
            p.Margin = new Thickness(0, 6, 5, 0);
            q.Margin = new Thickness(5, 6, 0, 0);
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
            content.Children.Add(Card(io, null, 8, 10));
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
                if (disk.DataUnitsRead.HasValue || disk.DataUnitsWritten.HasValue || disk.HostReadCommands.HasValue)
                {
                    var r = Endurance.Get(disk, Pref);
                    string brief = "↓ " + Format.Units(disk.DataUnitsRead) + "   ↑ " + Format.Units(disk.DataUnitsWritten);
                    lines.Children.Add(Gap(Row(Text(brief, 12, Fore), Text(r.Percent.HasValue ? r.Share + " TBW" : "", 12,
                        r.Percent >= 90 ? Amber : Mint)), 4));
                }
                foreach (var v in volumes) if (shown.Add(v)) lines.Children.Add(VolumeBar(v, volumes.Count > 1));
                var b = ActionButton(lines, () => { Choose(disk); Select(1); });
                AutomationProperties.SetName(b, "Открыть SMART · " + model.Text + " · " + temp.Text + " · " + status);
                b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                b.Padding = new Thickness(14, 8, 14, 8);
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
            main.Children.Add(Column(Text("Износ", 12, Dim), Gap(Text(Format.Percent(d.Wear), 18, d.Wear >= Health.WearWarning ? Amber : Fore, true), 1)));
            main.Children.Add(Column(Text("Наработка", 12, Dim), Gap(Text(Format.Count(d.PowerOnHours, " ч"), 17, Fore, true), 2)));
            content.Children.Add(Card(main));
            var rating = Endurance.Get(d, Pref);
            var traffic = Column();
            Stat(traffic, "Прочитано", Format.Units(d.DataUnitsRead), Sky);
            Stat(traffic, "Команд чтения", Format.Count(d.HostReadCommands));
            Stat(traffic, "Записано", Format.Units(d.DataUnitsWritten), Mint);
            Stat(traffic, "Команд записи", Format.Count(d.HostWriteCommands));
            if (rating.Tbw > 0) Stat(traffic, "Ресурс записи · TBW", Format.Count(rating.Tbw, " ТБ") + "  ·  " + rating.Share,
                rating.Percent >= 90 ? Amber : Fore);
            if (d.Bus == "NVMe" || d.DataUnitsWritten.HasValue) content.Children.Add(Card(traffic));
            var note = rating.Tbw > 0 ? rating.Source + "  ·  TBW учитывает только записанные данные. Оценку износа даёт сам диск." :
                "Для этой модели нет точного совпадения в справочнике. Можно задать ресурс записи вручную.";
            if (d.Media != "HDD" && (d.Bus == "NVMe" || d.DataUnitsWritten.HasValue))
            {
                var manual = ActionButton("Задать TBW", () => EditTbw(d));
                manual.Padding = new Thickness(8, 6, 8, 6);
                manual.IsEnabled = Endurance.ModelKey(d) != null;
                content.Children.Add(Gap(Row(Paragraph(note, Dim, 12), manual), 9));
            }
            Section("Что важно проверить");
            content.Children.Add(Card(Paragraph(Verdict(d, rating), DiskLevel(d) > 0 ? Tone(DiskLevel(d)) : Fore)));
            string delta = m.Trends.DiskSummary(d);
            if (delta.Length > 0) content.Children.Add(Card(Paragraph(delta, Sky)));
            var stats = Column();
            Stat(stats, "Состояние Windows", Format.WindowsHealth(d), d.Health == "Healthy" ? Mint : d.Health == "Unknown" ? Dim : Amber);
            if (d.Bus == "NVMe" || d.CriticalWarning.HasValue)
            {
                Stat(stats, "Предупреждения NVMe", Endurance.WarningFlags(d.CriticalWarning), d.CriticalWarning > 0 ? Red : Fore);
                Stat(stats, "Ошибки носителя", Format.Count(d.MediaErrors), d.MediaErrors > 0 ? Red : Fore);
                Stat(stats, "Резерв блоков / порог", Format.Percent(d.AvailableSpare) + " / " + Format.Percent(d.SpareThreshold));
                Stat(stats, "Записей в журнале ошибок", Format.Count(d.ErrorLogEntries));
                Stat(stats, "Включений", Format.Count(d.PowerCycles));
                Stat(stats, "Нештатных отключений", Format.Count(d.UnsafeShutdowns));
            }
            if (d.Bus != "NVMe" || d.ReadErrorsUncorrected != null || d.WriteErrorsUncorrected != null)
                Stat(stats, "Ошибки чтения / записи", Format.Count(d.ReadErrorsUncorrected) + " / " + Format.Count(d.WriteErrorsUncorrected));
            if (d.WarningTemperature.HasValue || d.CriticalTemperature.HasValue)
                Stat(stats, "Нагрев · пороги диска", Format.Temperature(d.WarningTemperature) + " / " + Format.Temperature(d.CriticalTemperature));
            Stat(stats, "Оповещение при нагреве", Format.Temperature(Health.TemperatureLimit(d, Pref.SsdLimit, Pref.HddLimit)));
            content.Children.Add(Card(stats));
            if (d.Bus == "NVMe" || d.HostReadCommands.HasValue)
            {
                Section("Нагрузка за всё время");
                var extra = Column();
                Stat(extra, "Средний запрос чтения", Endurance.RequestSize(d.DataUnitsRead, d.HostReadCommands));
                Stat(extra, "Средний запрос записи", Endurance.RequestSize(d.DataUnitsWritten, d.HostWriteCommands));
                Stat(extra, "Запись за 24 ч работы", Endurance.Rate(d.DataUnitsWritten, d.PowerOnHours));
                Stat(extra, "Контроллер был занят", Format.Count(d.ControllerBusyMinutes, " мин"));
                Stat(extra, "Доля времени с запросами", Endurance.Busy(d));
                Stat(extra, "Самый горячий датчик", Format.Temperature(d.HotSensor));
                Stat(extra, "При высоком нагреве", Format.Count(d.WarningTempMinutes, " мин"));
                Stat(extra, "При критическом нагреве", Format.Count(d.CriticalTempMinutes, " мин"));
                if (d.ThermalTransitions1 != null || d.ThermalSeconds1 != null)
                    Stat(extra, "Терморегуляция T1", Format.Count(d.ThermalTransitions1, " раз") + " / " + Format.Count(d.ThermalSeconds1, " с"));
                if (d.ThermalTransitions2 != null || d.ThermalSeconds2 != null)
                    Stat(extra, "Терморегуляция T2", Format.Count(d.ThermalTransitions2, " раз") + " / " + Format.Count(d.ThermalSeconds2, " с"));
                content.Children.Add(Card(extra));
            }
            content.Children.Add(Gap(Paragraph("Счётчики накопительные. Одна команда может читать или записывать часть файла. «—» означает, что показатель недоступен.", Dim, 12), 10));
        }

        private string Verdict(Disk d, Endurance rating)
        {
            var notes = m.Issues.Where(item => item.Disk == d).Select(i => i.Text).ToList();
            if (notes.Count == 0)
            {
                if (d.CriticalWarning == 0 && d.MediaErrors == 0 && d.Health == "Healthy")
                    notes.Add("Сейчас критических сигналов и ошибок носителя нет.");
                else notes.Add("Часть показателей недоступна. По имеющимся данным активных предупреждений нет.");
            }
            if (d.CriticalTempMinutes > 0)
                notes.Add("За всё время диск насчитал " + Format.Count(d.CriticalTempMinutes) +
                    " мин критического нагрева. Это исторический счётчик. Если он растёт, сверьте показания с утилитой производителя и проверьте охлаждение.");
            else if (d.WarningTempMinutes > 0)
                notes.Add("В прошлом диск нагревался до порога предупреждения. Следите, растёт ли счётчик при обычной работе.");
            if (d.HotSensor - d.Temperature >= 15)
                notes.Add("Один из дополнительных датчиков показывает " + Format.Temperature(d.HotSensor) +
                    ". Обратите внимание на разницу с общей температурой под нагрузкой.");
            if (d.ErrorLogEntries > 0 && d.MediaErrors == 0)
                notes.Add("Записей в журнале контроллера " + Format.Count(d.ErrorLogEntries) + ". Они сами по себе не означают повреждение данных.");
            if (d.UnsafeShutdowns > 0)
                notes.Add("Нештатных отключений за всё время — " + Format.Count(d.UnsafeShutdowns) + ". Обратите внимание, если число растёт.");
            if (rating.Percent.HasValue && d.Wear.HasValue && Math.Abs(rating.Percent.Value - d.Wear.Value) >= 15)
                notes.Add("Доля записи и износ заметно расходятся. Контроллер оценивает износ по своей методике.");
            return string.Join("\n", notes);
        }

        private void EditTbw(Disk d)
        {
            string key = Endurance.ModelKey(d);
            if (key == null) return;
            var input = Entry("Ресурс записи в терабайтах", 8);
            var rating = Endurance.Get(d, Pref);
            if (rating.Tbw > 0) input.Text = rating.Tbw.ToString();
            var feedback = Paragraph("", Amber, 12);
            var dialog = new Window { Title = "Пульс · Ресурс записи", Owner = this, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Surface, Width = Math.Min(380, Width),
                SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize };
            dialog.Resources.Add("Button", root.FindResource("Button"));
            Action<int> set = number => {
                if (number == 0) Pref.Extra.TbwOverrides.Remove(key);
                else Pref.Extra.TbwOverrides[key] = number;
                dialog.Close();
                Save();
                Details();
            };
            var actions = new UniformGrid { Columns = 2 };
            var clear = ActionButton("По справочнику", () => set(0));
            clear.Margin = new Thickness(0,0,4,0);
            actions.Children.Add(clear);
            var done = ActionButton("Применить", () => {
                int n;
                if (!int.TryParse(input.Text, out n) || n < 1 || n > 10000000)
                    feedback.Text = "Введите число от 1 до 10 000 000.";
                else set(n);
            }, true);
            done.IsDefault = true;
            actions.Children.Add(done);
            var body = Column(Paragraph(d.Model + " · " + Format.Amount(d.Size), Fore, 14),
                Gap(Paragraph("Укажите TBW в ТБ из документации производителя. Значение применяется к дискам этой модели и ёмкости."),8),
                Gap(input, 10), feedback, Gap(actions, 8));
            body.Margin = new Thickness(16);
            dialog.Content = body;
            dialog.PreviewKeyDown += (s,e) => { if (e.Key == System.Windows.Input.Key.Escape) dialog.Close(); };
            dialog.ShowDialog();
        }
    }
}
