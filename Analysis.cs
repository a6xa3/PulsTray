using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;

namespace Puls
{
    internal sealed class Analysis : IDisposable
    {
        private readonly Monitor monitor;
        private readonly AlertGate gate = new AlertGate();
        private DateTime retry;
        private readonly HashSet<string> pending = new HashSet<string>();
        private CancellationTokenSource request;
        private bool disposed;
        internal string Text, Legend, Error, Source;
        internal DateTime RequestedAt;
        internal bool Automatic;
        internal bool Busy { get { return request != null; } }
        internal event Action Changed;

        internal Analysis(Monitor monitor) { this.monitor = monitor; }

        internal void Check()
        {
            if (disposed || !monitor.Pref.AutoAi)
            {
                pending.Clear();
                if (Busy && Automatic) Cancel();
                return;
            }
            if (monitor.StorageData == null || monitor.History.Count < 2 || !monitor.IsCurrent) return;
            DateTime now = DateTime.UtcNow;
            var fresh = gate.NewItems(monitor.Issues, now);
            foreach (var item in fresh) pending.Add(item.Key);
            if (pending.Count == 0) return;
            pending.RemoveWhere(k => !monitor.Issues.Any(i => i.Key == k));
            if (pending.Count == 0 || Busy) return;
            if (now < retry) return;
            if (!Advisor.Ready(monitor.Pref.Ai)) { pending.Clear(); Error = "Проверьте выбранную модель и ключ в настройках ИИ."; Notify(); return; }
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PulsTray", "auto-times.txt");
                if (!Quota.Reserve(now, path)) { retry = now.AddSeconds(60); return; }
            }
            catch (Exception)
            {
                retry = now.AddMinutes(5);
                Error = "Не удалось проверить лимит автозапросов. Данные не отправлены.";
                Notify();
                return;
            }
            pending.Clear();
            Ask(Report.Data(monitor), Report.Legend(monitor.StorageData), true, DateTime.Now);
        }

        private void Notify() { if (!disposed && Changed != null) Changed(); }

        internal async void Ask(string data, string legend, bool automatic, DateTime at)
        {
            if (Busy || disposed) return;
            Automatic = automatic;
            AiProfile profile = monitor.Pref.Ai;
            Source = profile.Provider + "  ·  " + profile.Model;
            RequestedAt = at;
            Legend = legend;
            Error = Text = null;
            request = new CancellationTokenSource();
            Notify();
            try
            {
                string result = await Advisor.AskAsync(profile, data, request.Token);
                if (!request.IsCancellationRequested) Text = result;
            }
            catch (OperationCanceledException) { Error = "Запрос отменён."; }
            catch (InvalidOperationException ex) { Error = ex.Message; }
            catch (Exception) { Error = "Нет ответа от сервиса. Попробуйте позже."; }
            finally
            {
                request.Dispose();
                request = null;
                Notify();
            }
        }

        internal void Cancel() { if (request != null) request.Cancel(); }
        public void Dispose() { disposed = true; Cancel(); }
    }
}
