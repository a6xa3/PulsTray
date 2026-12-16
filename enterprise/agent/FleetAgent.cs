using System;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

[assembly: AssemblyTitle("PulsTray Agent")]
[assembly: AssemblyProduct("PulsTray Agent")]
[assembly: AssemblyVersion("1.4.0.0")]
[assembly: AssemblyFileVersion("1.4.0.0")]

namespace Puls
{
    internal sealed class FleetAgent : ServiceBase
    {
        internal const string Version = "1.4.0";
        private const string Source = "PulsTrayAgent";
        private CancellationTokenSource stop;
        private Task worker;

        private FleetAgent()
        {
            ServiceName = Source;
            CanStop = CanShutdown = true;
            AutoLog = false;
        }

        internal static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--check-config")
            {
                try
                {
                    if (AgentConfig.Read().Enabled)
                    {
                        Console.WriteLine("Конфигурация корректна. Мониторинг включён.");
                        return 0;
                    }
                    Console.WriteLine("Мониторинг отключён или отсутствует agent.json.");
                    return 2;
                }
                catch (Exception)
                {
                    Console.WriteLine("Не удалось прочитать или проверить agent.json.");
                    return 3;
                }
            }
            if (args.Length != 0 || Environment.UserInteractive)
            {
                Console.WriteLine("PulsAgent.exe --check-config");
                return 64;
            }
            using (var service = new FleetAgent()) ServiceBase.Run(service);
            return 0;
        }

        protected override void OnStart(string[] args)
        {
            stop = new CancellationTokenSource();
            var token = stop.Token;
            worker = Task.Run(() => new Loop().Run(token));
        }

        protected override void OnShutdown() { OnStop(); }
        protected override void OnStop()
        {
            if (stop == null) return;
            stop.Cancel();
            try { worker.Wait(2000); }
            catch (AggregateException) { }
            if (worker.IsCompleted) stop.Dispose();
            stop = null;
        }

        private enum State { Initial, Disabled, InvalidConfig, Collecting, Certificate, Failed, Ok, Warning, Down, Stopped }
        private static readonly string[] Messages = {
            "", "Мониторинг отключён или отсутствует agent.json.",
            "Конфигурация агента недоступна или содержит ошибку. Отправка отключена.",
            "Начат сбор показателей состояния ПК.",
            "Не удалось выбрать сертификат устройства в хранилище локального компьютера.",
            "Шлюз не подтвердил получение показателей. Проверьте подключение и доступ службы к ключу сертификата.",
            "Шлюз подтвердил получение показателей. Предупреждений нет.",
            "Шлюз подтвердил получение показателей. Есть предупреждения или неполные данные.",
            "Шлюз подтвердил получение показателей. Обнаружен критический показатель или устарели данные.",
            "Служба мониторинга остановлена."
        };

        private sealed class Loop
        {
            private AgentConfig config;
            private State state;
            private Metrics metrics;
            private AgentSnapshot snapshot;
            private Task<Sample> sample;
            private Task<StorageState> storage;
            private Task<WorkplaceState> work;
            private Task<WorkplaceWalk> walk;
            private Task<State> sending;
            private CancellationTokenSource request;
            private DateTime lastTick, samplingAt, scanningAt, sentAt, nextScan, nextSend, nextWork;

            private void Transition(State next)
            {
                if (state == next) return;
                state = next;
                try
                {
                    // Source registration is the installer's responsibility. Never create it here.
                    using (var key = Registry.LocalMachine.OpenSubKey(
                        @"SYSTEM\CurrentControlSet\Services\EventLog\Application\" + Source))
                    {
                        if (key == null) return;
                        var type = next == State.Down ? EventLogEntryType.Error :
                            next == State.InvalidConfig || next == State.Certificate || next == State.Failed ||
                            next == State.Warning ? EventLogEntryType.Warning : EventLogEntryType.Information;
                        EventLog.WriteEntry(Source, Messages[(int)next], type, 1000 + (int)next);
                    }
                }
                catch (Exception) { } // Logging errors never expose payloads or stop monitoring.
            }

            internal async Task Run(CancellationToken token)
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        try { Tick(DateTime.UtcNow, token); }
                        catch (Exception) { Reset(null); Transition(State.InvalidConfig); }
                        await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    Reset(null);
                    if (metrics != null && (sample == null || sample.IsCompleted)) metrics.Dispose();
                    Transition(State.Stopped);
                }
            }

            private void Reset(AgentConfig next)
            {
                if (request != null) request.Cancel();
                snapshot = null;
                config = next;
                nextScan = nextSend = nextWork = DateTime.MinValue;
            }

            private static T Read<T>(Func<T> collect) where T : class
            {
                try { return collect(); }
                catch (Exception) { return null; }
            }

            private void Tick(DateTime now, CancellationToken token)
            {
                AgentConfig latest = AgentConfig.Read();
                if (!latest.Same(config) || now < lastTick) Reset(latest);
                lastTick = now;
                if (sending != null && sending.IsCompleted)
                {
                    if (!request.IsCancellationRequested)
                        Transition(sending.Status == TaskStatus.RanToCompletion ? sending.Result : State.Failed);
                    request.Dispose();
                    request = null;
                    sending = null;
                }
                if (!config.Enabled) { Transition(State.Disabled); return; }
                if (snapshot == null)
                {
                    if (metrics == null) metrics = new Metrics();
                    snapshot = new AgentSnapshot(now);
                    nextScan = nextSend = nextWork = DateTime.MinValue;
                    Transition(State.Collecting);
                }
                // A stuck driver or WMI provider cannot stall the heartbeat or create more blocked jobs.
                if (sample != null && sample.IsCompleted)
                {
                    if (samplingAt <= now) snapshot.SystemReading(sample.Result, samplingAt);
                    sample = null;
                }
                if (sample == null)
                {
                    samplingAt = now;
                    sample = Task.Run(() => Read(metrics.Read));
                }
                if (storage != null && storage.IsCompleted)
                {
                    if (scanningAt <= now) snapshot.DiskReading(storage.Result, scanningAt);
                    storage = null;
                }
                if (storage == null && now >= nextScan)
                {
                    scanningAt = now;
                    nextScan = now.AddSeconds(60);
                    storage = Task.Run(() => Read(Storage.Read));
                }
                if (work != null && work.IsCompleted)
                {
                    snapshot.Work.Observe(work.Result, now, state == State.Ok || state == State.Warning || state == State.Down);
                    work = null;
                }
                if (work == null && now >= nextWork)
                {
                    nextWork = now.AddMinutes(5);
                    work = Task.Run(() => Read(WorkplaceReader.Read));
                }
                // Minutes on a slow disk, so apart from the quick readings.
                if (walk != null && walk.IsCompleted)
                {
                    snapshot.Work.Walked(walk.Result, now);
                    walk = null;
                }
                if (walk == null && snapshot.Work.WalkDue) walk = Task.Run(() => Read(WorkplaceReader.Walk));
                if (sending != null)
                {
                    if ((now - sentAt).TotalSeconds > 15) Transition(State.Failed);
                    return;
                }
                if (now < nextSend || !snapshot.Warm(now) || token.IsCancellationRequested) return;
                var report = snapshot.Snapshot(now);
                var destination = config;
                sentAt = now;
                nextSend = now.AddSeconds(30);
                request = CancellationTokenSource.CreateLinkedTokenSource(token);
                var cancel = request.Token;
                sending = Task.Run(() => Deliver(destination, report, cancel));
            }

            private static async Task<State> Deliver(AgentConfig destination, Heartbeat report, CancellationToken token)
            {
                X509Certificate2 certificate;
                try { certificate = DeviceCertificate.Find(destination); }
                catch (Exception) { return State.Certificate; }
                if (certificate == null) return State.Certificate;
                using (certificate)
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        // A certificate lookup may have taken time. Revalidate destination before sending.
                        if (!destination.Same(AgentConfig.Read()) ||
                            Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - report.sentAt) > 15) return State.Failed;
                        using (var handler = AgentTransport.CreateHandler())
                        {
                            handler.ClientCertificates.Add(certificate);
                            if (!await AgentTransport.Send(handler, destination.Endpoint, report.Json(), token)
                                .ConfigureAwait(false)) return State.Failed;
                        }
                        return report.level == 2 ? State.Down : report.level == 1 ? State.Warning : State.Ok;
                    }
                    catch (Exception) { return State.Failed; }
                }
            }
        }
    }
}
