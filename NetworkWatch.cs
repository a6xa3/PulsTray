using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

namespace Puls
{
    internal sealed class NetworkWatch
    {
        private readonly NetworkSampler sampler = new NetworkSampler();
        private readonly ExtraPrefs prefs;
        private DateTime lastPing, lastRouter, lastRead;
        private bool sampling, pinging, stopped;
        private int generation;
        private string activeKey = "", gateway = "";
        internal List<Link> Links = new List<Link>();
        internal readonly List<Link> Recent = new List<Link>();
        internal readonly List<long?> Replies = new List<long?>();
        internal Router Device;
        internal DateTime DeviceTime;
        internal bool Polling;
        internal string PingError;
        internal Link Active;
        internal event Action Changed;

        internal NetworkWatch(ExtraPrefs config) { prefs = config; }
        private void Update() { if (!stopped && Changed != null) Changed(); }
        internal void Stop() { stopped = true; }

        internal async void Tick()
        {
            if (stopped) return;
            DateTime now = DateTime.UtcNow;
            if (prefs.PollRouter && ((now - lastRouter).TotalSeconds >= 60 || now < lastRouter)) ReadRouter();
            if (sampling) return;
            sampling = true;
            try { Links = await Task.Run(() => sampler.Read()); }
            catch (Exception) { Links = new List<Link>(); }
            finally { sampling = false; }
            if (stopped) return;
            Select();
            if (prefs.Ping && Active != null && Active.Up && !pinging &&
                (now < lastPing || (now - lastPing).TotalSeconds >= 5)) CheckGateway();
            Update();
        }

        internal void Select()
        {
            Active = prefs.Adapter == "" ? Links.FirstOrDefault(x => x.Preferred && x.Up) ??
                Links.FirstOrDefault(x => x.Up) : Links.FirstOrDefault(x => ExtraPrefs.Hash(x.Id) == prefs.Adapter);
            string id = Active == null ? "" : Active.Id;
            string target = Active == null || !Active.Up ? "" : Active.Gateway.Split(',')[0].Trim();
            var now = DateTime.UtcNow;
            if (id != activeKey || gateway != target || (now - lastRead).TotalSeconds > 12 || now < lastRead)
            {
                Recent.Clear();
                ResetPing();
            }
            lastRead = now;
            activeKey = id;
            gateway = target;
            if (Active == null) return;
            if (Recent.Count == 0 || !ReferenceEquals(Recent.Last(), Active)) Recent.Add(Active);
            if (Recent.Count > 31) Recent.RemoveAt(0);
        }

        internal void ResetPing()
        {
            generation++;
            Replies.Clear();
            PingError = null;
            lastPing = DateTime.MinValue;
        }

        private async void CheckGateway()
        {
            lastPing = DateTime.UtcNow;
            IPAddress ip;
            if (!IPAddress.TryParse(gateway, out ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                ip.IsIPv6Multicast || IPAddress.IsLoopback(ip))
            { PingError = "Для адаптера нет подходящего шлюза."; return; }
            int serial = generation;
            pinging = true;
            try
            {
                using (var probe = new Ping())
                {
                    var r = await probe.SendPingAsync(ip, 1400);
                    if (serial != generation || stopped || !prefs.Ping) return;
                    PingError = null;
                    Replies.Add(r.Status == IPStatus.Success ? (long?)r.RoundtripTime : null);
                    if (Replies.Count > 20) Replies.RemoveAt(0);
                }
            }
            catch (Exception) { if (serial == generation) PingError = "Проверка ICMP недоступна на этом ПК."; }
            finally { pinging = false; Update(); }
        }

        internal async void ReadRouter()
        {
            string target = prefs.RouterHost;
            if (stopped || Polling || !Router.Valid(target)) return;
            Polling = true;
            lastRouter = DateTime.UtcNow;
            Update();
            Router response;
            try { response = await Task.Run(() => Router.Read(target)); }
            catch (Exception) { response = new Router { Error = "Не удалось получить данные с роутера." }; }
            Polling = false;
            if (stopped || target != prefs.RouterHost) return;
            Device = response;
            DeviceTime = DateTime.Now;
            Update();
        }

        internal string Quality()
        {
            if (PingError != null) return PingError;
            if (Replies.Count == 0) return "Ожидаю ответ шлюза…";
            var valid = Replies.Where(t => t.HasValue).Select(t => t.Value).ToList();
            int lost = Replies.Count - valid.Count;
            if (valid.Count == 0) return "Шлюз не ответил на " + lost + " проб. Он может блокировать ICMP.";
            string line = "В среднем " + valid.Average().ToString("0.#") + " мс  ·  пик " + valid.Max() + " мс";
            return line + "\nБез ответа " + lost + " из " + Replies.Count +
                (lost >= 2 ? ". Проверьте локальное соединение." : ".");
        }

        internal long Errors { get { return (long)Math.Min(long.MaxValue, Recent.Sum(x => (decimal)(x.NewErrors ?? 0L))); } }
        internal long Discards { get { return (long)Math.Min(long.MaxValue, Recent.Sum(x => (decimal)(x.NewDiscards ?? 0L))); } }

        internal IEnumerable<Issue> Signals()
        {
            if (Active == null || !Active.Up) yield break;
            if (Recent.Count(x => x.NewErrors > 0) >= 3 && Errors >= 10)
                yield return new Issue { Key = "net/errors", Level = 1,
                    Text = "Сетевой адаптер сообщает об ошибках в нескольких замерах. Проверьте соединение и счётчики на вкладке «Сеть»." };
            if (prefs.Ping && PingError == null && Replies.Count >= 6 &&
                Replies.Count(x => x.HasValue) >= 2 && Replies.Skip(Replies.Count - 4).All(x => !x.HasValue))
                yield return new Issue { Key = "net/gateway", Level = 1,
                    Text = "Шлюз перестал отвечать на проверки. Проверьте связь с роутером. Ответы ICMP могут блокироваться." };
        }

        // Only aggregate numbers. No addresses, interface names, hostnames or router configuration.
        internal string ForAi()
        {
            var c = CultureInfo.InvariantCulture;
            if (Active == null) return "Активный адаптер не выбран.";
            string text = string.Format(c, "Один адаптер, связь {0}. Приём {1}, передача {2}. Ошибки за последние замеры {3}, отброшено пакетов {4}.",
                Active.Up ? "есть" : "отключена", Format.Speed(Active.Download), Format.Speed(Active.Upload),
                Recent.Any(x => x.NewErrors.HasValue) ? Errors.ToString(c) : "н/д",
                Recent.Any(x => x.NewDiscards.HasValue) ? Discards.ToString(c) : "н/д");
            if (prefs.Ping && Replies.Count > 0) text += " ICMP до шлюза. " + Quality();
            if (Device != null && Device.Ok && (DateTime.Now - DeviceTime).TotalSeconds < 130)
                text += string.Format(c, " Роутер. Память {0}, за 1 мин нагрузка {1}, активных WAN {2} из {3}.",
                    Format.Percent(Device.Memory), Device.Load.HasValue ? Device.Load.Value.ToString("0.##", c) : "н/д",
                    Device.Ports.Count(w => w.Up), Device.Ports.Count);
            return text;
        }
    }
}
