using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Puls
{
    internal sealed partial class Dashboard
    {
        private bool editing;
        private CancellationTokenSource listing;
        private PasswordBox keyEntry;
        private string[] available = new string[0];

        private static string Destination(AiProfile p)
        {
            return p.Provider + "  ·  " + p.Model + (p.KeyName == "" ? "\n" + p.BaseUrl : "");
        }

        private static string PriceNote(AiProfile p)
        {
            if (p.Free) return "Установлен нулевой лимит цены.";
            if (p.Local) return "Запрос получит локальный сервер.";
            return "Провайдер может взимать плату.";
        }

        private void StopListing()
        {
            var current = listing;
            listing = null;
            if (current != null) current.Cancel();
        }

        private void CloseEditor()
        {
            editing = false;
            StopListing();
            available = new string[0];
            if (keyEntry != null)
            {
                keyEntry.Clear();
                keyEntry = null;
            }
        }

        private static TextBox Entry(string name, int maximum)
        {
            var input = new TextBox { Background = Surface, Foreground = Fore, CaretBrush = Mint,
                BorderBrush = Track, Padding = new Thickness(8, 6, 8, 6), FontSize = 13,
                MaxLength = maximum, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(input, name);
            return input;
        }

        private void OpenEditor()
        {
            if (editing || ai.Busy) return;
            editing = true;
            preview = null;
            scroll.ScrollToHome();
            content.Children.Clear();
            Section("Подключение ИИ", "Chat Completions");
            var providers = new UniformGrid { Columns = 3 };
            var url = Entry("Базовый адрес API", 1024);
            var model = Entry("Идентификатор модели", 256);
            var info = Paragraph("", Dim, 12);
            var feedback = Paragraph("", Amber, 12);
            var key = keyEntry = new PasswordBox { Background = Surface, Foreground = Fore,
                CaretBrush = Mint, BorderBrush = Track, Padding = new Thickness(8, 6, 8, 6), MaxLength = 4096 };
            AutomationProperties.SetName(key, "Ключ API");
            const string rememberText = "Запомнить ключ на этом ПК";
            var remember = new CheckBox { Content = Text(rememberText), Cursor = System.Windows.Input.Cursors.Hand,
                VerticalContentAlignment = VerticalAlignment.Center, IsChecked = false };
            AutomationProperties.SetName(remember, rememberText);
            remember.ToolTip = "Только для текущего пользователя Windows, выбранного сервиса и адреса API.";
            var keyLabel = Text("Ключ API", 13, Fore, true);
            var choices = new ListBox { Background = Surface, Foreground = Fore, BorderBrush = Track,
                MaxHeight = 122, Visibility = Visibility.Collapsed, FontSize = 12 };
            ScrollViewer.SetHorizontalScrollBarVisibility(choices, ScrollBarVisibility.Disabled);
            AutomationProperties.SetName(choices, "Модели сервера");
            string provider = Pref.Ai.Provider;
            bool changing = false, filtering = false, entered = false, forget = false;
            Func<bool> same = () => Pref.Ai.Provider == provider && Pref.Ai.BaseUrl == url.Text.Trim();
            Func<bool> reuse = () => same() && !entered && !forget &&
                (Pref.Ai.RememberKey || !string.IsNullOrEmpty(Pref.Ai.SessionKey));
            Button clear = null;
            Action showKey = () => {
                string variable = AiProfile.Default(provider).KeyName;
                bool saved = same() && Pref.Ai.RememberKey;
                bool persist = remember.IsChecked == true;
                clear.Content = forget && saved ? "Отменить удаление" :
                    saved && !entered ? "Удалить ключ" : "Сбросить";
                info.Foreground = Dim;
                if (forget && saved)
                    info.Text = "Ключ будет удалён после сохранения. Автоанализ отключится.";
                else if (reuse() && Pref.Ai.KeyUnavailable)
                {
                    info.Foreground = Amber;
                    info.Text = "Windows не вернула ключ. Введите новый или удалите сохранённый. Запросы заблокированы.";
                }
                else if (saved && !persist)
                    info.Text = "После сохранения ключ останется только до выхода. Запись в Windows будет удалена.";
                else if (reuse() && saved)
                    info.Text = "Ключ хранится в диспетчере учётных данных Windows. Для замены введите новый.";
                else if (persist)
                    info.Text = "Ключ сохранится для вашей учётной записи в диспетчере учётных данных Windows.";
                else if (reuse())
                    info.Text = "Действует ключ сеанса. Чтобы заменить его, введите новый.";
                else info.Text = entered || variable == "" ? "Ключ действует до выхода из программы." :
                    "Если поле пустое, используется " + variable + ".";
            };
            remember.Click += (s, e) => {
                if (remember.IsChecked == true) forget = false;
                showKey();
            };
            clear = ActionButton("Сбросить", () => {
                if (entered) key.Clear();
                else forget = !forget;
                remember.IsChecked = reuse() && Pref.Ai.RememberKey;
                showKey();
            });
            clear.Padding = new Thickness(8, 3, 8, 3);
            key.PasswordChanged += (s, e) => {
                if (changing || !editing) return;
                bool hadEntry = entered;
                using (var secret = key.SecurePassword) entered = secret.Length != 0;
                forget = false;
                if (same() && Pref.Ai.RememberKey && hadEntry != entered)
                    remember.IsChecked = !entered;
                showKey();
            };

            Func<AiProfile> draft = () => {
                var p = reuse() ? Pref.Ai.Snapshot() : new AiProfile { SessionKey = key.Password };
                p.Provider = provider;
                p.BaseUrl = url.Text.Trim();
                p.Model = model.Text.Trim();
                return p;
            };

            Action<bool> filter = all => {
                filtering = true;
                string term = model.Text.Trim();
                var matches = all || term == "" ? available :
                    available.Where(v => v.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                choices.ItemsSource = matches;
                choices.Visibility = matches.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                filtering = false;
            };
            choices.SelectionChanged += (s, e) => {
                if (filtering || choices.SelectedItem == null) return;
                changing = true;
                model.Text = (string)choices.SelectedItem;
                model.CaretIndex = model.Text.Length;
                changing = false;
                choices.Visibility = Visibility.Collapsed;
                feedback.Text = "";
            };
            model.TextChanged += (s, e) => {
                if (changing) return;
                feedback.Text = "";
                filter(false);
            };

            Button load = null;
            load = ActionButton("Загрузить модели", async () => {
                if (listing != null) { StopListing(); load.Content = "Загрузить модели"; feedback.Text = ""; return; }
                if (same() && Pref.Ai.KeyUnavailable && !entered)
                { feedback.Text = "Введите новый ключ или сохраните удаление прежнего."; return; }
                var connection = draft();
                string invalid = connection.Validate(false);
                if (invalid != null) { feedback.Text = invalid; return; }
                var source = new CancellationTokenSource();
                listing = source;
                load.Content = "Отменить";
                feedback.Text = "Получаю список моделей…";
                try
                {
                    var items = await Advisor.ModelsAsync(connection, source.Token);
                    if (listing != source || !editing) return;
                    available = items;
                    filter(true);
                    feedback.Text = items.Length == 0 ? "Список пуст. Введите ID модели вручную." : "";
                    if (items.Length > 0) choices.BringIntoView();
                }
                catch (OperationCanceledException) { if (listing == source) feedback.Text = "Запрос отменён."; }
                catch (InvalidOperationException ex) { if (listing == source) feedback.Text = ex.Message; }
                catch (Exception) { if (listing == source) feedback.Text = "Список недоступен. Введите ID модели вручную."; }
                finally
                {
                    if (listing == source) { listing = null; load.Content = "Загрузить модели"; }
                    source.Dispose();
                }
            });
            load.Padding = new Thickness(9, 5, 9, 5);
            load.ToolTip = "Запрос GET /models. Показатели компьютера не отправляются.";
            Action resetList = () => {
                StopListing();
                load.Content = "Загрузить модели";
                available = new string[0];
                filter(true);
                feedback.Text = "";
            };
            clear.Click += (s, e) => resetList();
            key.PasswordChanged += (s, e) => { if (!changing && editing) resetList(); };
            Action resetKey = () => {
                // Never carry an entered key, a pending request or consent to another endpoint.
                entered = forget = false;
                key.Clear();
                remember.IsChecked = same() && Pref.Ai.RememberKey;
                showKey();
                resetList();
            };
            url.TextChanged += (s, e) => {
                if (changing) return;
                changing = true;
                resetKey();
                changing = false;
            };
            Action<AiProfile> choose = p => {
                changing = true;
                provider = p.Provider;
                foreach (Button button in providers.Children)
                {
                    bool selectedProvider = (string)button.Content == provider;
                    button.Background = selectedProvider ? shades[1] : Surface;
                    button.Foreground = selectedProvider ? Mint : Fore;
                    button.BorderBrush = selectedProvider ? Mint : Brushes.Transparent;
                }
                url.Text = p.BaseUrl;
                url.IsReadOnly = p.KeyName != "";
                url.Foreground = url.IsReadOnly ? Dim : Fore;
                model.Text = p.Model;
                resetKey();
                changing = false;
            };
            foreach (string id in AiProfile.Providers)
            {
                var button = ActionButton(id, () => {
                    if (id == provider) return;
                    choose(id == Pref.Ai.Provider ? Pref.Ai : AiProfile.Default(id));
                });
                button.Margin = new Thickness(2);
                button.Padding = new Thickness(3, 7, 3, 7);
                providers.Children.Add(button);
            }
            choose(Pref.Ai);
            content.Children.Add(Gap(providers, 7));
            content.Children.Add(Gap(Text("Базовый адрес API", 13, Fore, true), 10));
            content.Children.Add(Gap(url, 5));
            content.Children.Add(Gap(Row(keyLabel, clear), 10));
            content.Children.Add(Gap(key, 5));
            content.Children.Add(Gap(remember, 8));
            content.Children.Add(Gap(info, 4));
            content.Children.Add(Gap(Row(Text("Модель", 13, Fore, true), load), 9));
            content.Children.Add(Gap(model, 5));
            content.Children.Add(Gap(choices, 4));
            content.Children.Add(Gap(Paragraph("Введите ID чат-модели или выберите из списка. Смена подключения отключит автоанализ.", Dim, 12), 4));
            content.Children.Add(feedback);
            var actions = new UniformGrid { Columns = 2 };
            Action finish = () => { CloseEditor(); AnalysisPage(); scroll.ScrollToHome(); };
            var back = ActionButton("Отмена", finish);
            var save = ActionButton("Сохранить", () => {
                var p = draft();
                string invalid = p.Validate(true);
                if (invalid != null) { feedback.Text = invalid; return; }
                var old = Pref.Ai;
                bool persist = remember.IsChecked == true;
                if (old.RememberKey && (!persist || !same() || old.SessionKey != p.SessionKey))
                {
                    string change = persist ? "Заменить сохранённый ключ?" : "Удалить сохранённый ключ?";
                    if (MessageBox.Show(this, change + "\n\nБудет удалена прежняя запись для " + old.Provider +
                        " в диспетчере учётных данных Windows. Автоанализ отключится.",
                        "Ключ API", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                        != MessageBoxResult.Yes) return;
                }
                if (listing != null) resetList();
                string problem = Pref.SaveConnection(p, persist, CredentialStore.Windows, Pref.Save);
                if (problem != null) { feedback.Text = problem; feedback.BringIntoView(); return; }
                ai.Error = null;
                m.Publish(false);
                finish();
            }, true);
            back.Margin = new Thickness(0, 0, 4, 0);
            save.Margin = new Thickness(4, 0, 0, 0);
            actions.Children.Add(back);
            actions.Children.Add(save);
            content.Children.Add(Gap(actions, 8));
        }
    }
}
