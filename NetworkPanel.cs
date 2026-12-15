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
        private bool editingRouter;
        private string netLayout;
        private TextBlock download, upload, received, sent, errors, loss;
        private StackPanel totals;
        private LinkChart chart;

        private static string Bytes(long? count) { return count >= 0 ? Format.Amount(count.Value) : "—"; }
        private static string BitRate(long? speed)
        {
            if (!(speed > 0)) return "—";
            return speed >= 1000000000 ? (speed.Value / 1e9).ToString("0.##") + " Гбит/с" :
                (speed.Value / 1e6).ToString("0.##") + " Мбит/с";
        }

        private void NetworkPage(bool rebuild)
        {
            var net = m.Net;
            var config = Pref.Extra;
            var link = net.Active;
            string signature = string.Join("|", net.Links.Select(l => l.Id + l.Up + l.Preferred + l.Name)) +
                config.Adapter + config.Ping + net.Polling + net.DeviceTime.Ticks +
                (link == null ? "" : link.Address + link.Gateway + link.Dns + link.LinkSpeed);
            if (!rebuild && netLayout == signature)
            {
                UpdateSpeeds(link);
                return;
            }
            netLayout = signature;
            content.Children.Clear();
            Section("Сетевой адаптер", "Активны " + net.Links.Count(l => l.Up) + " из " + net.Links.Count);
            var menu = new ContextMenu();
            Action<string,string> pick = (label, id) => {
                var item = new MenuItem { Header = label, IsChecked = config.Adapter == id };
                item.Click += (s,e) => {
                    config.Adapter = id;
                    net.Select();
                    Save();
                    NetworkPage(true);
                };
                menu.Items.Add(item);
            };
            pick("Автоматически", "");
            foreach (var a in net.Links)
                pick(a.Name + " · " + (a.Up ? a.Kind : "нет связи"), ExtraPrefs.Hash(a.Id));
            var selectedText = link == null ? (config.Adapter == "" ? "Нет подключения" : "Адаптер недоступен") :
                link.Name + "   ·   " + (link.Up ? (link.Kind + "   " + BitRate(link.LinkSpeed)) : "нет связи");
            var selector = ActionButton(Row(Text(selectedText, 13, Fore, true), Text("⌄", 14, Mint)), () => menu.IsOpen = true);
            selector.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(selector, "Выбрать адаптер · " + selectedText);
            menu.PlacementTarget = selector;
            menu.Placement = PlacementMode.Bottom;
            content.Children.Add(Gap(selector, 8));

            if (link != null)
            {
                var two = new UniformGrid { Columns = 2 };
                download = Text("", 18, Mint, true);
                upload = Text("", 18, Sky, true);
                received = Text("", 12, Dim);
                sent = Text("", 12, Dim);
                two.Children.Add(Column(Text("↓  Приём", 13, Fore, true), Gap(download, 2), Gap(received, 2)));
                two.Children.Add(Column(Text("↑  Передача", 13, Fore, true), Gap(upload, 2), Gap(sent, 2)));
                chart = new LinkChart(net.Recent, Mint, Sky);
                errors = Paragraph("", Dim, 12);
                content.Children.Add(Card(Column(two, Gap(chart, 10), Gap(errors, 6))));
                loss = Paragraph("", Dim, 12);
                var gateway = Column(Switch("Проверять связь со шлюзом", config.Ping, on => {
                    config.Ping = on;
                    net.ResetPing();
                    Save();
                    NetworkPage(true);
                }, "Одна проверка примерно каждые 6 секунд"));
                if (config.Ping) gateway.Children.Add(Gap(loss, 7));
                content.Children.Add(Card(gateway));
                UpdateSpeeds(link);
            }
            else content.Children.Add(Card(Paragraph("Выберите доступный адаптер. Автоматический выбор предпочитает действующий маршрут Windows.")));

            if (!Edition.Managed)
            {
                Section("Роутер", "OpenWrt · SSH");
                var router = Column();
                var device = net.Device;
                if (config.RouterHost != "")
                {
                    router.Children.Add(Paragraph(config.RouterHost + (net.Polling ? " · опрос…" :
                        device == null ? "" : " · " + net.DeviceTime.ToString("HH:mm:ss")), Fore));
                    if (device != null && device.Ok)
                    {
                        var metrics = Column();
                        Stat(metrics, "Время работы", device.Uptime.HasValue ? Format.Uptime(device.Uptime.Value) : "—");
                        Stat(metrics, "Занято памяти", Format.Percent(device.Memory));
                        Stat(metrics, "Нагрузка за минуту", device.Load.HasValue ? device.Load.Value.ToString("0.00") : "—");
                        router.Children.Add(Gap(metrics, 8));
                        foreach (var port in device.Ports)
                        {
                            var status = port.Up ? "Поднят" : "Отключён";
                            if (port.Uptime.HasValue) status += " · " + Format.Uptime(port.Uptime.Value);
                            router.Children.Add(Gap(Row(Text(port.Name, 13, Fore, true), Text(status, 12, port.Up ? Mint : Amber)), 11));
                            if (port.Received.HasValue || port.Sent.HasValue)
                            {
                                router.Children.Add(Gap(Text("↓ " + Bytes(port.Received) + "    ↑ " + Bytes(port.Sent), 13, Sky), 2));
                                router.Children.Add(Paragraph("Ошибок " + Format.Count(port.Errors) + " · отброшено " + Format.Count(port.Discards), Dim, 12));
                            }
                        }
                        router.Children.Add(Gap(Paragraph(device.Ports.Count == 0 ? "Интерфейсы с WAN в имени не найдены." :
                            "Счётчики относятся к устройствам на роутере. Статус канала не подтверждает доступ к интернету.", Dim, 12), 7));
                    }
                    else if (device != null) router.Children.Add(Gap(Paragraph(device.Error, Amber, 12), 7));
                    var buttons = new UniformGrid { Columns=2 };
                    var refresh = ActionButton("Обновить", net.ReadRouter);
                    refresh.IsEnabled = !net.Polling;
                    refresh.Margin = new Thickness(0,0,4,0);
                    buttons.Children.Add(refresh);
                    buttons.Children.Add(ActionButton("Настроить", RouterEditor));
                    buttons.IsEnabled = !net.Polling;
                    router.Children.Add(Gap(buttons, 9));
                }
                else
                {
                    router.Children.Add(Paragraph("При наличии доступа по ключу можно проверить память, нагрузку и несколько WAN-каналов.", Dim, 12));
                    router.Children.Add(Gap(ActionButton("Подключить роутер", RouterEditor), 8));
                }
                content.Children.Add(Card(router));
            }
            if (link != null)
            {
                Section("Данные Windows", "Только на этом ПК");
                var addresses = Column();
                Stat(addresses, "Адрес адаптера", String.IsNullOrEmpty(link.Address) ? "—" : link.Address);
                Stat(addresses, "Шлюз", String.IsNullOrEmpty(link.Gateway) ? "—" : link.Gateway);
                Stat(addresses, "DNS", String.IsNullOrEmpty(link.Dns) ? "—" : link.Dns);
                totals = Column();
                addresses.Children.Add(Gap(totals, 9));
                content.Children.Add(Card(addresses));
                UpdateTotals(link);
            }
        }

        private void UpdateTotals(Link link)
        {
            if (totals == null) return;
            totals.Children.Clear();
            Stat(totals, "Принято / отправлено", Bytes(link.Received) + " / " + Bytes(link.Sent));
            Stat(totals, "Ошибки приёма / передачи", Format.Count(link.ReceiveErrors) + " / " + Format.Count(link.SendErrors));
            Stat(totals, "Отброшено пакетов", Format.Count(link.Discards));
        }

        private void UpdateSpeeds(Link link)
        {
            if (link == null || download == null) return;
            var net = m.Net;
            UpdateTotals(link);
            download.Text = Format.Speed(link.Download);
            upload.Text = Format.Speed(link.Upload);
            received.Text = "За сеанс " + Bytes(link.SessionReceived);
            sent.Text = "За сеанс " + Bytes(link.SessionSent);
            chart.InvalidateVisual();
            bool valid = net.Recent.Any(x => x.NewErrors.HasValue || x.NewDiscards.HasValue);
            errors.Text = valid ? "За минуту   ·   ошибок " + (net.Recent.Any(x => x.NewErrors.HasValue) ? Format.Count(net.Errors) : "—") +
                "   ·   отброшено " + (net.Recent.Any(x => x.NewDiscards.HasValue) ? Format.Count(net.Discards) : "—") : "Собираю данные о пакетах…";
            errors.Foreground = net.Errors > 0 || net.Discards > 0 ? Amber : Dim;
            loss.Text = net.Quality();
            loss.Foreground = net.Replies.Count(x => !x.HasValue) > 0 ? Amber : Dim;
        }

        private void RouterEditor()
        {
            editingRouter = true;
            content.Children.Clear();
            scroll.ScrollToHome();
            var conf = Pref.Extra;
            Section("Доступ к OpenWrt", "Только чтение");
            var field = Entry("Адрес или псевдоним SSH", 320);
            field.Text = conf.RouterHost;
            bool automatic = conf.PollRouter;
            var note = Paragraph("", Amber, 12);
            Action close = () => { editingRouter = false; NetworkPage(true); scroll.ScrollToHome(); };
            var box = Column(Paragraph("Укажите псевдоним из конфигурации Windows OpenSSH или пользователь@хост. Нужен заранее настроенный вход по ключу с проверенным ключом хоста.", Fore),
                Gap(Text("Адрес или псевдоним SSH", 13, Dim), 12), Gap(field, 5),
                Gap(Paragraph("Используйте только свой доверенный роутер. Пароль здесь не нужен. При подключении «Пульс» читает системные показатели и статистику интерфейсов.", Dim, 12), 8),
                Gap(Switch("Обновлять каждую минуту", automatic, on => automatic = on, "Включая работу в трее"), 14), note);
            var buttons = new UniformGrid { Columns = 2 };
            var back = ActionButton("Отмена", close);
            back.Margin = new Thickness(0,0,4,0);
            buttons.Children.Add(back);
            buttons.Children.Add(ActionButton("Подключить", () => {
                string host = field.Text.Trim();
                if (!Router.Valid(host)) { note.Text = "Проверьте адрес. Команды, пароли и параметры SSH здесь не принимаются."; return; }
                conf.RouterHost = host;
                conf.PollRouter = automatic;
                m.Net.Device = null;
                Save();
                close();
                m.Net.ReadRouter();
            }, true));
            box.Children.Add(Gap(buttons, 12));
            if (conf.RouterHost != "") box.Children.Add(Gap(ActionButton("Отключить и забыть адрес", () => {
                conf.RouterHost = "";
                conf.PollRouter = false;
                m.Net.Device = null;
                Save();
                close();
            }), 10));
            content.Children.Add(Card(box));
        }
    }

    internal sealed class LinkChart : FrameworkElement
    {
        private readonly List<Link> data;
        private readonly Pen inbound, outbound;
        internal LinkChart(List<Link> history, Brush down, Brush up)
        {
            data = history;
            Height = 50;
            inbound = new Pen(down, 1.7);
            outbound = new Pen(up, 1.7);
            ToolTip = "Скорость за последнюю минуту. Обе линии в одном масштабе.";
        }
        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth - 4, h = ActualHeight - 4;
            if (w <= 1 || h <= 1 || data.Count == 0) return;
            double top = Math.Max(1024, data.Max(d => Math.Max(d.Download ?? 0, d.Upload ?? 0)));
            var rule = new Pen(new SolidColorBrush(Color.FromArgb(30, 230, 238, 255)), 1);
            for (int i = 0; i < 3; i++)
                dc.DrawLine(rule, new Point(1,2+h*i/2), new Point(w+3,2+h*i/2));
            Action<Pen,Func<Link,double?>> draw = (pen, get) => {
                Point? prev = null;
                for (int i = 0; i < data.Count; i++)
                {
                    double? n = get(data[i]);
                    if (!n.HasValue) { prev = null; continue; }
                    var point = new Point(2 + w * (31-data.Count+i)/30, 2 + h * (1 - n.Value/top));
                    if (prev.HasValue) dc.DrawLine(pen, prev.Value, point);
                    if (i == data.Count - 1) dc.DrawEllipse(pen.Brush,null,point,2,2);
                    prev = point;
                }
            };
            draw(outbound, l => l.Upload);
            draw(inbound, l => l.Download);
        }
    }
}
