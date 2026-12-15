using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Puls
{
    internal static class EnterprisePanelProbe
    {
        private static IEnumerable<T> Inspect<T>(DependencyObject root) where T : DependencyObject
        {
            if (root is T) yield return (T)root;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Inspect<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
        }

        [STAThread]
        public static int Main()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Startup += async (s, e) => {
                try
                {
                    // The harness redirects preferences to its own empty directory. Never start the samplers.
                    using (var monitor = new Monitor())
                    using (var ai = new Analysis(monitor))
                    {
                        if (!Edition.Managed || monitor.Updates != null || monitor.Pref.AutoAi ||
                            monitor.Pref.Extra.PollRouter || Edition.Profile != "PulsTrayManaged")
                            throw new InvalidOperationException("Managed defaults");
                        monitor.Pref.Extra.KeepHistory = false;
                        monitor.Pref.Ai = AiProfile.Default("Ollama"); // No environment key lookup.
                        var win = new Dashboard(monitor, ai, () => { }) {
                            Opacity = 0, ShowActivated = false, Left = -10000, Top = -10000 };
                        win.Show();
                        var select = typeof(Dashboard).GetMethod("Select", BindingFlags.NonPublic | BindingFlags.Instance);
                        foreach (var tab in new[] { 3, 2, 4, 0, 1 })
                        {
                            select.Invoke(win, new object[] { tab });
                            await Task.Delay(250);
                            win.UpdateLayout();
                            string text = string.Join(" ", Inspect<TextBlock>(win).Select(t => t.Text)) + " " +
                                string.Join(" ", Inspect<Button>(win).Select(t => "" + t.Content));
                            if (text.Contains("Проверить обновления") || text.Contains("Провайдер и модель") ||
                                text.Contains("Запустить от администратора") || text.Contains("Подключить роутер"))
                                throw new InvalidOperationException("Unexpected managed action");
                            if ((tab == 3 || tab == 2) && (!text.Contains("Мониторинг организации") ||
                                !text.Contains("Служба работает независимо")))
                                throw new InvalidOperationException("Missing organization notice");
                            Console.WriteLine("Managed screen {0} passed", tab);
                        }
                        win.Hide();
                    }
                    app.Shutdown(0);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Managed panel check failed: " + ex.GetType().Name + " " + ex.Message);
                    app.Shutdown(1);
                }
            };
            return app.Run();
        }
    }
}
