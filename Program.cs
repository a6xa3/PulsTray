using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

[assembly: AssemblyTitle("Пульс")]
[assembly: AssemblyProduct("Пульс")]
[assembly: AssemblyDescription("Мониторинг компьютера и накопителей")]
#if MANAGED_TRAY
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]
[assembly: AssemblyConfiguration("Intune")]
#else
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
#endif

namespace Puls
{
    internal sealed class Program : Application
    {
        private const string SignalName = @"Local\" + Edition.Profile + ".F9795584-44CD-4131-97CA-FCBFA6F13724";
        private readonly Monitor monitor = new Monitor();
        private readonly AlertGate gate = new AlertGate();
        private Analysis analysis;
        private readonly Drawing.Icon[] marks = new Drawing.Icon[4];
        private Forms.NotifyIcon tray;
        private Forms.ContextMenuStrip menu;
        private Forms.ToolStripMenuItem refresh;
        private RegisteredWaitHandle showRequest;
        private Dashboard window;
        private int lastStatus = -99;
        private bool closing;
        private int balloonTarget;
        private bool trayOnly;
        private EventWaitHandle signal;

        [STAThread]
        public static void Main(string[] args)
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("ru-RU");
            if (Edition.Managed && args.Any(x => x == "--upgrade" || x == "--handoff")) return;
            if (args.Length != 0 && args[0] == "--upgrade")
            {
                if (!UpdateManager.Confirm(args)) return;
                args = new[] { "--tray" };
            }
            int pid;
            if (args.Length == 2 && args[0] == "--handoff" && int.TryParse(args[1], out pid) && pid > 0)
            {
                try { using (Process old = Process.GetProcessById(pid)) old.WaitForExit(6000); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { Thread.Sleep(800); }
            }

            bool created;
            EventWaitHandle request;
            try { request = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName, out created); }
            catch (UnauthorizedAccessException)
            {
                if (!args.Contains("--tray"))
                    MessageBox.Show("Пульс уже работает с другими правами. Откройте его значком в трее.", "Пульс");
                return;
            }
            using (request)
            {
                if (!created)
                {
                    if (!args.Contains("--tray")) request.Set();
                    return;
                }
                var app = new Program { ShutdownMode = ShutdownMode.OnExplicitShutdown,
                    trayOnly = args.Contains("--tray"), signal = request };
                app.Run();
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            analysis = new Analysis(monitor);
            if (!Edition.Managed) monitor.Updates = new UpdateManager(monitor.Pref,
                () => !closing && !analysis.Busy && !monitor.Net.Polling && (window == null || !window.HasDraft),
                () => window == null || !window.IsVisible, () => Shutdown());
            analysis.Changed += () => {
                if (window != null && window.IsVisible) window.AnalysisUpdated();
                if (!closing && analysis.Automatic && !analysis.Busy && analysis.Text != null && monitor.Pref.Notify)
                {
                    balloonTarget = 2;
                    tray.ShowBalloonTip(7000, "Пульс · Анализ готов", "Откройте вкладку «Анализ», чтобы прочитать рекомендации.", Forms.ToolTipIcon.Info);
                }
            };
            Forms.Application.EnableVisualStyles();
            marks[0] = Icons.Tray(Drawing.Color.FromArgb(153, 180, 203));
            marks[1] = Icons.Tray(Icons.Green);
            marks[2] = Icons.Tray(Drawing.Color.FromArgb(255, 190, 86));
            marks[3] = Icons.Tray(Drawing.Color.FromArgb(255, 100, 113));
            menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть Пульс", null, (s, a) => Open(0));
            menu.Items.Add("Показатели SMART", null, (s, a) => Open(1));
            menu.Items.Add(Edition.Managed ? "Сеть" : "Сеть и роутер", null, (s, a) => Open(4));
            refresh = new Forms.ToolStripMenuItem("Обновить диски", null, (s, a) => monitor.Scan());
            menu.Items.Add(refresh);
            menu.Items.Add(Edition.Managed ? "Мониторинг организации" : "Анализ с ИИ", null, (s, a) => Open(2));
            menu.Items.Add("Настройки", null, (s, a) => Open(3));
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(Edition.Managed ? "Закрыть панель (служба продолжит работу)" : "Выход", null, (s, a) => Shutdown());
            tray = new Forms.NotifyIcon { Icon = marks[0], Text = "Пульс · Проверка", ContextMenuStrip = menu };
            tray.MouseClick += (s, a) => {
                if (a.Button != Forms.MouseButtons.Left) return;
                if (window != null && window.IsVisible && window.IsActive) window.Hide();
                else Open(-1);
            };
            tray.BalloonTipClicked += (s, a) => Open(balloonTarget);
            tray.Visible = true;
            monitor.Changed += Update;
            showRequest = ThreadPool.RegisterWaitForSingleObject(signal,
                (o, timeout) => Dispatcher.BeginInvoke(new Action(() => Open(-1))), null, Timeout.Infinite, false);
            monitor.Start();
            if (!trayOnly) Open(0);
        }

        private void Open(int tab)
        {
            if (closing) return;
            if (window == null) window = new Dashboard(monitor, analysis, () => Shutdown());
            window.Open(tab);
        }

        internal static string Tooltip(Monitor m)
        {
            var s = m.Current;
            string detail = "";
            if (m.Issues.Count > 0) detail = m.Issues[0].Text;
            else if (m.StorageData != null)
            {
                detail = string.Join("  ", m.StorageData.Disks.Where(d => d.Temperature.HasValue)
                    .OrderBy(d => d.Letters).Select(d => Format.Name(d) + " " + d.Temperature + "°"));
                if (detail == "" || m.Slow) detail = m.Slow ? "Проверка затянулась" : m.StorageData.Error ?? "";
            }
            string text = "Пульс · ЦП " + Format.Percent(s.Cpu) + " · ОЗУ " + Format.Percent(s.Memory);
            if (detail != "") text += "\n" + detail;
            return text.Length <= 63 ? text : text.Substring(0, 62) + "…";
        }

        private void Update(bool drives)
        {
            if (closing) return;
            refresh.Enabled = !monitor.Scanning;
            int status = monitor.Status;
            if (lastStatus != status)
            {
                tray.Icon = marks[status + 1];
                lastStatus = status;
            }
            string tip = Tooltip(monitor);
            if (tray.Text != tip) tray.Text = tip;
            if (window != null && window.IsVisible) window.Render(drives);
            if (!Edition.Managed) analysis.Check();
            if (!monitor.Pref.Notify) return;
            var fresh = gate.NewItems(monitor.Issues, DateTime.UtcNow);
            if (fresh.Count == 0) return;
            string text = string.Join("\n", fresh.Take(2).Select(i => i.Text));
            if (fresh.Count > 2) text += "\nЕщё предупреждений: " + (fresh.Count - 2);
            if (text.Length > 240) text = text.Substring(0, 239) + "…";
            bool critical = fresh[0].Level == 2;
            balloonTarget = 0;
            tray.ShowBalloonTip(8000, critical ? "Пульс · Критическое состояние" : "Пульс · Обратите внимание",
                text, critical ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Warning);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            closing = true;
            if (showRequest != null) showRequest.Unregister(null);
            monitor.Changed -= Update;
            if (analysis != null) analysis.Dispose();
            if (monitor.Updates != null) monitor.Updates.Dispose();
            monitor.Dispose();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            if (menu != null) menu.Dispose();
            foreach (var mark in marks) if (mark != null) mark.Dispose();
            base.OnExit(e);
        }
    }
}
