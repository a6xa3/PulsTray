using System;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Puls
{
    internal sealed partial class Dashboard
    {
        private string preview, previewLegend;
        private DateTime previewTime;
        private bool showingHistory;
        private int historyRequest;
        private TextBlock versionNote;
        private Button versionButton;

        private void UpdateVersionDisplay()
        {
            if (versionNote == null || m.Updates == null) return;
            versionNote.Text = m.Updates.Message;
            versionButton.Content = m.Updates.ButtonLabel;
            versionButton.IsEnabled = !m.Updates.Busy;
        }

        private void Save()
        {
            try { Pref.Save(); }
            catch (Exception)
            {
                Pref.ReadFailed = true;
                MessageBox.Show(this, "Не удалось сохранить настройки. Изменения действуют до выхода. При следующем запуске вернутся прежние настройки, включая отправку показателей в ИИ.", "Пульс");
            }
            m.Publish(false);
        }

        private FrameworkElement Switch(string caption, bool value, Action<bool> set, string hint = null, bool enabled = true)
        {
            var toggle = new CheckBox { Style = (Style)root.FindResource("Switch"), IsChecked = value,
                VerticalAlignment = VerticalAlignment.Center, IsEnabled = enabled };
            AutomationProperties.SetName(toggle, caption);
            toggle.Click += (s, e) => {
                try { set(toggle.IsChecked == true); }
                catch (Exception)
                {
                    toggle.IsChecked = toggle.IsChecked != true;
                    MessageBox.Show(this, "Windows не разрешила изменить настройку.", "Пульс");
                }
            };
            var text = Column(Text(caption, 13, Fore, true));
            if (hint != null) text.Children.Add(Gap(Paragraph(hint, Dim, 12), 2));
            return Row(text, toggle);
        }

        private FrameworkElement Step(string label, Func<int> get, Action<int> set, int min, int max, string unit, int[] choices = null)
        {
            var value = Text("", 13, Fore, true);
            value.TextAlignment = TextAlignment.Center;
            value.Width = 64;
            Action draw = null;
            Action<int> change = delta => {
                int next = choices == null ? get() + delta :
                    choices[Math.Max(0, Math.Min(choices.Length - 1, Array.IndexOf(choices, get()) + delta))];
                set(Math.Max(min, Math.Min(max, next)));
                draw();
                Save();
            };
            var minus = ActionButton("−", () => change(-1));
            var plus = ActionButton("+", () => change(1));
            foreach (var b in new[] { minus, plus })
            {
                b.Width = 30;
                b.Height = 28;
                b.FontSize = 15;
                b.Padding = new Thickness(0);
                AutomationProperties.SetName(b, label + " " + b.Content);
            }
            draw = () => {
                value.Text = get().ToString() + unit;
                minus.IsEnabled = get() > min;
                plus.IsEnabled = get() < max;
            };
            draw();
            var stepper = new StackPanel { Orientation = Orientation.Horizontal };
            stepper.Children.Add(minus);
            stepper.Children.Add(value);
            stepper.Children.Add(plus);
            return Row(Text(label, 13, Fore), stepper);
        }

        private async void ManagedInfo()
        {
            Section("Мониторинг организации", "Intune " + UpdateManager.Version.ToString(3));
            var status = Paragraph("Проверяю состояние службы…", Mint);
            content.Children.Add(Card(Column(status, Gap(Paragraph(
                "Служба работает независимо от значка. При подключении она передаёт организации сводку нагрузки, места и состояния дисков каждые 30 секунд. Файлы, учётная запись и список программ в неё не входят.", Dim, 12), 7))));
            status.Text = await Task.Run(() => Edition.AgentStatus());
        }

        private void Settings()
        {
            content.Children.Clear();
            Section("Работа в трее");
            bool startup = false, allowed = true;
            if (Edition.Managed) { ManagedInfo(); startup = true; allowed = false; }
            else
            {
                try { startup = Preferences.StartsWithWindows; }
                catch (Exception) { allowed = false; }
            }
            content.Children.Add(Card(Column(
                Switch("Запускать при входе в Windows", startup, on => Preferences.StartsWithWindows = on,
                    Edition.Managed ? "Запуск и обновления задаёт Intune. Пороги панели действуют только локально." : allowed ? null : "Настройка Windows недоступна", allowed),
                Gap(Switch("Показывать уведомления", Pref.Notify, on => { Pref.Notify = on; Save(); }), 10),
                Gap(Switch("Следить за нагрузкой", Pref.LoadAlerts, on => { Pref.LoadAlerts = on; Save(); },
                    "ЦП или память от 95% в течение минуты"), 10)
            ), null, 8, 12));
            Section("История");
            content.Children.Add(Card(Column(
                Switch("Сохранять показатели", Pref.Extra.KeepHistory, on => { Pref.Extra.KeepHistory = on; Save(); },
                    "Раз в минуту в CSV на этом ПК. Сегодня и шесть предыдущих дней."),
                Gap(ActionButton("Посмотреть историю", () => { Select(2); HistoryPage(7); }), 8)
            )));
            Section("Диски");
            content.Children.Add(Card(Column(
                Step("Проверять каждые", () => Pref.Poll, n => Pref.Poll = n, 30, 300, " с", new[] { 30, 60, 120, 300 }),
                Gap(Step("Температура SSD", () => Pref.SsdLimit, n => Pref.SsdLimit = n, 40, 95, " °C"), 6),
                Gap(Step("Температура HDD", () => Pref.HddLimit, n => Pref.HddLimit = n, 35, 75, " °C"), 6),
                Gap(Step("Остаток места", () => Pref.FreeLimit, n => Pref.FreeLimit = n, 3, 30, "%"), 6),
                Gap(Paragraph("Учитывается и более низкий порог самого диска. Критический остаток места — 3%.", Dim, 12), 6)
            ), null, 8, 12));
            if (!Edition.Managed)
            {
                Section("Обновления", "Пульс " + UpdateManager.Version.ToString(3));
                versionNote = Paragraph("", Dim, 12);
                versionButton = ActionButton("Проверить обновления", () => { if (m.Updates != null) m.Updates.Manual(); });
                UpdateVersionDisplay();
                content.Children.Add(Card(Column(Switch("Обновлять автоматически", Pref.Extra.AutoUpdate,
                    on => { Pref.Extra.AutoUpdate = on; Save(); },
                    "Стабильные версии с GitHub. Проверка раз в сутки. Установка в трее с перезапуском и сохранением настроек."),
                    Gap(versionButton, 8), Gap(versionNote, 6))));
                bool admin = Preferences.Elevated;
                Section("Доступ к датчикам", admin ? "Администратор" : "Обычные права");
                if (admin) content.Children.Add(Gap(Paragraph("При следующем обычном запуске права останутся стандартными.", Dim, 12), 6));
                else
                {
                    var button = ActionButton("Запустить от администратора", () => {
                        try { Preferences.RestartElevated(); Exit(); }
                        catch (Win32Exception ex) { if (ex.NativeErrorCode != 1223) MessageBox.Show(this, "Не удалось выполнить перезапуск.", "Пульс"); }
                        catch (Exception) { MessageBox.Show(this, "Не удалось выполнить перезапуск.", "Пульс"); }
                    });
                    button.ToolTip = "Дополнительные права действуют до выхода из программы.";
                    content.Children.Add(Gap(button, 9));
                }
            }
            var exit = ActionButton(Edition.Managed ? "Закрыть панель и оставить службу" : "Выйти из Пульса", Exit);
            exit.Background = Brushes.Transparent;
            exit.Foreground = Red;
            content.Children.Add(Gap(exit, 7));
        }

        internal void AnalysisUpdated()
        {
            if (page == 2) AnalysisPage();
        }

        private async void HistoryPage(int days)
        {
            showingHistory = true;
            int request = ++historyRequest;
            content.Children.Clear();
            scroll.ScrollToHome();
            var buttons = new UniformGrid { Columns = 3 };
            foreach (var n in new[] { 1, 7, 0 })
            {
                var button = ActionButton(n == 1 ? "Сегодня" : n == 7 ? "7 дней" : "Назад", () => {
                    if (n == 0) Select(2); else HistoryPage(n);
                }, days == n);
                button.Margin = new Thickness(2);
                buttons.Children.Add(button);
            }
            content.Children.Add(Gap(buttons, 11));
            Section("История на этом ПК", Pref.Extra.KeepHistory ? "Раз в минуту" : "Запись выключена");
            var info = Paragraph("Читаю историю…", Fore);
            content.Children.Add(Card(info));
            if (!string.IsNullOrEmpty(m.Journal.Error)) content.Children.Add(Card(Paragraph(m.Journal.Error, Amber)));
            var status = Paragraph("CSV можно открыть в Excel. Ключи, имена устройств и адреса в историю не входят.", Dim, 12);
            content.Children.Add(Gap(status, 9));
            content.Children.Add(Gap(ActionButton("Открыть папку с CSV", () => {
                try
                {
                    if (!Directory.Exists(HistoryLog.Folder)) { status.Text = "Дождитесь первого замера с включённой записью."; return; }
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HistoryLog.Folder) { UseShellExecute = true });
                }
                catch (Exception) { status.Text = "Не удалось открыть папку истории."; }
            }), 10));
            var state = m.StorageData;
            string value;
            try { value = await Task.Run(() => HistoryLog.Summary(state, days)); }
            catch (Exception) { value = "Не удалось прочитать сохранённые замеры."; }
            if (showingHistory && request == historyRequest) info.Text = value;
        }

        private void UpdateLocal()
        {
            if (localText == null) return;
            string summary = m.Trends.Summary(m.StorageData);
            if (m.StorageData != null && !string.IsNullOrEmpty(m.StorageData.Error))
                summary = m.StorageData.Error + "\n" + summary;
            if (m.Issues.Count > 0) summary = string.Join("\n", m.Issues.Select(x => x.Text)) + "\n" + summary;
            localText.Text = summary;
            localText.Foreground = m.Status > 0 ? Tone(m.Status) : Fore;
            peaks.Text = "Пик за минуту    ЦП " + Format.Percent(m.History.Max(s => s.Cpu)) +
                "   ·   Память " + Format.Percent(m.History.Max(s => s.Memory));
        }

        private void AnalysisPage()
        {
            if (editing || showingHistory) return;
            content.Children.Clear();
            var profile = Pref.Ai;
            bool ready = Advisor.Ready(profile);
            if (preview != null && !ai.Busy)
            {
                Section("Предпросмотр", previewTime.ToString("HH:mm:ss"));
                content.Children.Add(Gap(Paragraph(Destination(profile) + "\n" + PriceNote(profile), Dim, 12), 6));
                var actions = new UniformGrid { Columns = 2 };
                var cancel = ActionButton("Отмена", () => { preview = null; AnalysisPage(); scroll.ScrollToHome(); });
                var send = ActionButton("Отправить", () => {
                    string data = preview;
                    preview = null;
                    ai.Ask(data, previewLegend, false, previewTime);
                    scroll.ScrollToHome();
                }, true);
                send.IsEnabled = ready;
                cancel.Margin = new Thickness(0, 0, 4, 0);
                send.Margin = new Thickness(4, 0, 0, 0);
                actions.Children.Add(cancel);
                actions.Children.Add(send);
                content.Children.Add(Gap(actions, 10));
                content.Children.Add(Card(Paragraph(preview, Fore, 12)));
                return;
            }
            if (!string.IsNullOrEmpty(ai.Text))
            {
                Section(ai.Automatic ? "Автоматический разбор" : "Ответ модели", ai.RequestedAt.ToString("dd.MM  HH:mm"));
                var result = Column(Paragraph(ai.Source, Dim, 12));
                if (!string.IsNullOrEmpty(ai.Legend)) result.Children.Add(Paragraph(ai.Legend, Mint, 12));
                result.Children.Add(Gap(Paragraph(ai.Text, Fore), 7));
                content.Children.Add(Card(result));
                content.Children.Add(Gap(Paragraph("ИИ может ошибаться. Сверяйте рекомендации с показателями SMART.", Dim, 12), 8));
            }
            Section("Локальная проверка", "История за час");
            localText = Paragraph("");
            peaks = Text("", 12, Sky, true);
            var local = Column(peaks, Gap(localText, 8));
            UpdateLocal();
            if (m.StorageData != null && preview == null && !ai.Busy && ai.Text == null)
            {
                foreach (var d in m.StorageData.Disks.OrderBy(d => d.Letters))
                {
                    if (!d.Temperature.HasValue) continue;
                    int limit = Health.TemperatureLimit(d, Pref.SsdLimit, Pref.HddLimit);
                    int gap = limit - d.Temperature.Value;
                    string value = gap > 0 ? "До порога " + gap + " °C" : "Порог достигнут";
                    local.Children.Add(Gap(Row(Text(Format.Name(d) + "   " + Format.Temperature(d.Temperature), 13, Fore, true),
                        Text(value, 12, gap > 0 ? Dim : Amber)), 8));
                }
            }
            content.Children.Add(Card(local));
            if (!Edition.Managed)
            {
                Section("Анализ с ИИ", ready ? profile.Provider : "Требуется настройка");
                var setup = ActionButton("Провайдер и модель", OpenEditor, !ready);
                setup.IsEnabled = !ai.Busy;
                var controls = Column(Paragraph(Destination(profile), Fore), Gap(setup, 8));
                controls.Children.Add(Gap(Switch("При новых проблемах", Pref.AutoAi, on => {
                    if (on && !profile.Free && !profile.Local && MessageBox.Show(this,
                        "Отправлять показатели при новых проблемах?\n\n" + Destination(profile) +
                        "\nПровайдер может взимать плату за запросы.", "Автоанализ", MessageBoxButton.YesNo,
                        MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    { AnalysisPage(); return; }
                    Pref.AutoAi = on;
                    Save();
                }, "До 8 автозапросов за 24 часа, не чаще раза в 15 минут." +
                   (string.IsNullOrEmpty(profile.SessionKey) || profile.RememberKey ? "" : " Только в этом сеансе."), ready || Pref.AutoAi), 12));
                controls.Children.Add(Gap(Paragraph("В запрос войдут показатели ПК и сети, сводка событий и доступная история за 7 дней. Без адресов, имён и файлов. " +
                    PriceNote(profile), Dim, 12), 9));
                if (!ready) controls.Children.Add(Gap(Paragraph(profile.KeyUnavailable ? "Сохранённый ключ недоступен. Введите его заново в настройках подключения." :
                    "Настройте подключение для анализа с ИИ. Локальная проверка уже работает.", Amber, 12), 9));
                if (ai.Busy)
                {
                    controls.Children.Add(Gap(Text("Жду ответа от модели…", 13, Mint, true), 10));
                    controls.Children.Add(Gap(ActionButton("Отменить запрос", () => ai.Cancel()), 8));
                }
                else if (preview == null && ready)
                {
                    var view = ActionButton("Посмотреть данные перед отправкой", () => {
                        preview = Report.Data(m);
                        previewLegend = Report.Legend(m.StorageData);
                        previewTime = DateTime.Now;
                        AnalysisPage();
                        scroll.ScrollToHome();
                    }, true);
                    view.IsEnabled = m.StorageData != null && m.History.Count > 0;
                    controls.Children.Add(Gap(view, 11));
                }
                content.Children.Add(Card(controls));
                if (!string.IsNullOrEmpty(ai.Error)) content.Children.Add(Card(Paragraph(ai.Error, Amber), shades[2]));
            }
            else ManagedInfo();
            Section("Дополнительная проверка", "7 дней");
            var hidden = Column(Paragraph(m.Events == null ? "Читаю системный журнал…" : m.Events.Summary(),
                m.Events != null && m.Events.Count > 0 ? Amber : Dim));
            if (m.StorageData != null)
                foreach (var disk in m.StorageData.Disks.OrderBy(d => d.Letters))
                {
                    var rating = Endurance.Get(disk, Pref);
                    if (rating.Percent.HasValue)
                        hidden.Children.Add(Gap(Paragraph(Format.Name(disk) + "   " + Format.Units(disk.DataUnitsWritten) +
                            " из " + Format.Count(rating.Tbw, " ТБ") + "   ·   " + rating.Share, Fore), 7));
                    if (disk.CriticalTempMinutes > 0)
                        hidden.Children.Add(Gap(Paragraph(Format.Name(disk) + "   Диск сообщает о сильном нагреве в прошлом. Следите за изменением счётчика на вкладке SMART.", Amber, 12), 6));
                }
            hidden.Children.Add(Gap(ActionButton("Открыть историю показателей", () => HistoryPage(7)), 10));
            content.Children.Add(Card(hidden));
        }
    }
}
