using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Puls
{
    internal sealed class UpdateManager : IDisposable
    {
        private const string Expected = "PULSTRAY_SETTINGS_CHECK";
        private const string EventPrefix = @"Local\PulsTray.Upgrade.";
        private readonly Preferences pref;
        private readonly Func<bool> safe, hidden;
        private readonly Action quit;
        private readonly DispatcherTimer timer = new DispatcherTimer();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private DateTime next;
        private ReleaseInfo offered;
        private bool disposed, autoTried;
        internal bool Busy { get; private set; }
        internal event Action Changed;
        internal string Message = "Проверка стабильных выпусков на GitHub.";
        internal static Version Version { get { return Assembly.GetExecutingAssembly().GetName().Version; } }
        private static string CheckFile
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PulsTray", "next-check.txt"); }
        }

        internal UpdateManager(Preferences p, Func<bool> canApply, Func<bool> isHidden, Action exit)
        {
            pref = p;
            safe = canApply;
            hidden = isHidden;
            quit = exit;
            try
            {
                long ticks;
                if (File.Exists(CheckFile) && long.TryParse(File.ReadAllText(CheckFile), out ticks) &&
                    ticks > 0 && ticks <= DateTime.UtcNow.AddDays(1).Ticks)
                    next = new DateTime(ticks, DateTimeKind.Utc);
            }
            catch (Exception) { }
            timer.Interval = TimeSpan.FromMinutes(1);
            timer.Tick += (s,e) => Tick();
            timer.Start();
        }

        internal string ButtonLabel
        {
            get { return offered == null ? "Проверить обновления" : "Установить " + offered.Tag; }
        }
        private void Notify() { if (!disposed && Changed != null) Changed(); }

        private void Tick()
        {
            if (disposed || Busy || !pref.Extra.AutoUpdate) return;
            if (offered != null && !autoTried && hidden() && safe()) Run(true);
            else if (DateTime.UtcNow >= next) { offered = null; autoTried = false; Run(true); }
        }

        private void Schedule(int hours)
        {
            next = DateTime.UtcNow.AddHours(hours);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CheckFile));
                File.WriteAllText(CheckFile, next.Ticks.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception) { }
        }

        internal void Manual() { Run(false); }

        private async void Run(bool automatic)
        {
            if (disposed || Busy) return;
            Busy = true;
            try
            {
                if (offered == null)
                {
                    Message = "Проверяю новый выпуск…";
                    Notify();
                    offered = await UpdateFeed.CheckAsync(Version, stop.Token);
                    if (disposed) return;
                    Schedule(24);
                    if (offered == null)
                    {
                        Message = "Установлена актуальная версия. Проверено " + DateTime.Now.ToString("dd.MM HH:mm") + ".";
                        return;
                    }
                    Message = "Доступно обновление " + offered.Tag + ". Настройки сохранятся.";
                    if (!automatic) return;
                }
                if (automatic && (!pref.Extra.AutoUpdate || !hidden())) return;
                string blocked = Problem(pref);
                if (blocked != null) { Message = blocked; return; }
                if (!safe()) { Message = "Завершите анализ или изменение настроек перед установкой."; return; }
                if (!UpdateInstaller.Allowed())
                {
                    Message = "Для установки нужна доступная для записи локальная папка и обычный запуск без повышения прав.";
                    autoTried = true;
                    return;
                }
                Message = "Загружаю и проверяю " + offered.Tag + "…";
                Notify();
                byte[] image = await UpdateFeed.DownloadAsync(offered, stop.Token);
                if (disposed || (automatic && (!pref.Extra.AutoUpdate || !hidden()))) return;
                if (!safe() || Problem(pref) != null)
                {
                    Message = "Обновление отложено до завершения работы с настройками или ИИ.";
                    return;
                }
                autoTried = true;
                string[] proof = Proof(pref);
                if (!Matches(Preferences.Load(), proof))
                { Message = "Настройки в памяти отличаются от сохранённых. Установка отложена."; return; }
                using (var installer = UpdateInstaller.Stage(offered, image))
                {
                    installer.Apply();
                    bool ready;
                    try { ready = LaunchVerified(proof); }
                    catch (Exception) { ready = false; }
                    if (!ready)
                    {
                        installer.Rollback();
                        Message = "Новая версия не подтвердила настройки. Предыдущий файл восстановлен.";
                        return;
                    }
                }
                quit();
            }
            catch (OperationCanceledException) { Message = "Проверка отменена."; }
            catch (Exception)
            {
                if (offered == null) Schedule(2);
                else autoTried = true;
                Message = offered == null ? "Не удалось проверить подписанный выпуск GitHub. Повторите позже." :
                    "Установка не завершена. Проверьте доступ к папке и подключение к GitHub.";
            }
            finally { Busy = false; Notify(); }
        }

        internal static string Problem(Preferences p)
        {
            if (p.ReadFailed || p.Ai.KeyUnavailable)
                return "Проверьте сохранённые настройки и доступ к ключу. Обновление отложено.";
            if (!p.Ai.RememberKey && !string.IsNullOrEmpty(p.Ai.SessionKey))
                return "Обновление отложено. Чтобы не потерять ключ сеанса, включите «Запомнить ключ на этом ПК».";
            return null;
        }

        // Hash normalized preferences and the non-secret credential reference, never the API key.
        // The new executable may have extra defaults but must load every setting from this version.
        internal static string[] Proof(Preferences p)
        {
            return p.Lines().Select(ExtraPrefs.Hash).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        internal static bool Matches(Preferences p, string[] proof)
        {
            if (Problem(p) != null || proof == null || proof.Length == 0) return false;
            var actual = new HashSet<string>(Proof(p), StringComparer.Ordinal);
            return proof.All(actual.Contains);
        }

        private static bool LaunchVerified(string[] proof)
        {
            string id = Guid.NewGuid().ToString("N");
            var start = new ProcessStartInfo(Preferences.Executable,
                "--upgrade " + Process.GetCurrentProcess().Id + " " + id)
                { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Preferences.Executable) };
            start.EnvironmentVariables[Expected] = string.Join(",", proof);
            using (var ready = new EventWaitHandle(false, EventResetMode.AutoReset, EventPrefix + id))
            using (var commit = new EventWaitHandle(false, EventResetMode.AutoReset, EventPrefix + id + ".commit"))
            using (var child = Process.Start(start))
            {
                if (child == null) return false;
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 10000 && !child.HasExited)
                    if (ready.WaitOne(100)) return !child.HasExited && commit.Set();
                return false;
            }
        }

        internal static bool Confirm(string[] args)
        {
            Guid nonce;
            int pid;
            if (args.Length != 3 || !Guid.TryParseExact(args[2], "N", out nonce) ||
                !int.TryParse(args[1], out pid) || pid <= 0) return false;
            try
            {
                string raw = Environment.GetEnvironmentVariable(Expected);
                Environment.SetEnvironmentVariable(Expected, null);
                if (string.IsNullOrEmpty(raw) || !Matches(Preferences.Load(), raw.Split(','))) return false;
                string name = EventPrefix + nonce.ToString("N");
                using (var parent = Process.GetProcessById(pid))
                using (var ready = EventWaitHandle.OpenExisting(name))
                using (var commit = EventWaitHandle.OpenExisting(name + ".commit"))
                {
                    ready.Set();
                    return commit.WaitOne(12000) && parent.WaitForExit(20000);
                }
            }
            catch (Exception) { return false; }
        }

        public void Dispose()
        {
            disposed = true;
            timer.Stop();
            stop.Cancel();
            stop.Dispose();
        }
    }
}
