using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;

namespace Puls
{
    internal sealed class Link
    {
        // Local UI and adapter selection only. Never include these strings in a remote report.
        public string Id = "", Name = "", Kind = "", Address = "", Gateway = "", Dns = "";
        public bool Up, Preferred;
        public long? LinkSpeed, Received, Sent, ReceiveErrors, SendErrors, Discards;
        public long? SessionReceived, SessionSent, NewErrors, NewDiscards;
        public double? Download, Upload;
        internal int Index4, Index6;
    }

    // Called on one sampling worker. No DNS lookups, pings or external connections.
    internal sealed class NetworkSampler
    {
        private sealed class Counters
        {
            public double At;
            public bool Up;
            public long? Received, Sent, ReceiveErrors, SendErrors, Discards, SessionReceived, SessionSent;
        }

        private Dictionary<string, Counters> previous = new Dictionary<string, Counters>(StringComparer.OrdinalIgnoreCase);

        internal List<Link> Read()
        {
            var links = new List<Link>();
            var adapters = Try(NetworkInterface.GetAllNetworkInterfaces, new NetworkInterface[0]);
            foreach (var adapter in adapters)
            {
                var link = Try(() => Snapshot(adapter), null);
                if (link != null) links.Add(link);
            }
            return Update(links, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency,
                BestIndex(AddressFamily.InterNetwork), BestIndex(AddressFamily.InterNetworkV6));
        }

        private static Link Snapshot(NetworkInterface adapter)
        {
            var type = adapter.NetworkInterfaceType;
            if (type == NetworkInterfaceType.Loopback || String.IsNullOrEmpty(adapter.Id)) return null;
            var link = new Link {
                Id = adapter.Id, Name = adapter.Name ?? "", Kind = Describe(type),
                Up = adapter.OperationalStatus == OperationalStatus.Up
            };
            if (link.Name.Length == 0) link.Name = link.Kind;
            long speed = Try(() => adapter.Speed, -1L);
            if (link.Up && speed > 0 && speed != Int64.MaxValue) link.LinkSpeed = speed;
            var properties = Try(adapter.GetIPProperties, null);
            if (properties != null)
            {
                var v4 = Try(properties.GetIPv4Properties, null);
                var v6 = Try(properties.GetIPv6Properties, null);
                if (v4 != null) link.Index4 = v4.Index;
                if (v6 != null) link.Index6 = v6.Index;
                link.Address = Try(() => Addresses(properties.UnicastAddresses
                    .Where(a => a.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Invalid &&
                        a.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Duplicate &&
                        a.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Tentative)
                    .Select(a => a.Address)), "");
                link.Gateway = Try(() => Addresses(properties.GatewayAddresses.Select(g => g.Address)), "");
                link.Dns = Try(() => Addresses(properties.DnsAddresses), "");
            }
            var stats = Try(adapter.GetIPStatistics, null);
            if (stats != null)
            {
                link.Received = Valid(stats.BytesReceived);
                link.Sent = Valid(stats.BytesSent);
                link.ReceiveErrors = Valid(stats.IncomingPacketsWithErrors);
                link.SendErrors = Valid(stats.OutgoingPacketsWithErrors);
                link.Discards = Sum(Valid(stats.IncomingPacketsDiscarded), Valid(stats.OutgoingPacketsDiscarded));
            }
            return link;
        }

        private static string Describe(NetworkInterfaceType type)
        {
            switch (type)
            {
                case NetworkInterfaceType.Wireless80211: return "Wi-Fi";
                case NetworkInterfaceType.Ethernet:
                case NetworkInterfaceType.FastEthernetFx:
                case NetworkInterfaceType.FastEthernetT:
                case NetworkInterfaceType.GigabitEthernet:
                case NetworkInterfaceType.Ethernet3Megabit: return "Ethernet";
                case NetworkInterfaceType.Ppp: return "PPP";
                case NetworkInterfaceType.Tunnel: return "Туннель";
                case NetworkInterfaceType.Wwanpp:
                case NetworkInterfaceType.Wwanpp2: return "Мобильная сеть";
                default: return "Сеть";
            }
        }

        internal static string Addresses(IEnumerable<IPAddress> values)
        {
            if (values == null) return "";
            // Retain IPv6 scope indices. Keep each family's configured order.
            return String.Join(", ", values.Where(a => a != null && !a.Equals(IPAddress.Any) &&
                !a.Equals(IPAddress.IPv6Any)).Distinct()
                .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .Select(a => a.ToString()));
        }

        // GetBestInterfaceEx consults only Windows' local route table. Ask for the
        // unspecified destination in each family, falling back to configured gateways.
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetBestInterfaceEx(byte[] destination, out uint index);

        private static int BestIndex(AddressFamily family)
        {
            try
            {
                byte[] destination = new byte[28]; // sockaddr_in6, also large enough for sockaddr_in
                destination[0] = (byte)family;
                uint index;
                if (GetBestInterfaceEx(destination, out index) == 0 && index <= Int32.MaxValue)
                    return (int)index;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (SecurityException) { }
            return 0;
        }

        private static int Rank(Link link, int preferred4, int preferred6)
        {
            if (!link.Up) return 0;
            if (preferred4 > 0 && link.Index4 == preferred4) return 5;
            if (preferred6 > 0 && link.Index6 == preferred6) return 4;
            if (!String.IsNullOrEmpty(link.Gateway)) return 3;
            return !String.IsNullOrEmpty(link.Address) ? 2 : 1;
        }

        internal List<Link> Update(IEnumerable<Link> links, double now, int preferred4, int preferred6)
        {
            var next = new Dictionary<string, Counters>(StringComparer.OrdinalIgnoreCase);
            var result = new List<Link>();
            foreach (var link in links)
            {
                if (String.IsNullOrEmpty(link.Id) || next.ContainsKey(link.Id)) continue;
                Counters old;
                if (!previous.TryGetValue(link.Id, out old)) old = new Counters();
                double seconds = now - old.At;
                bool continuous = old.Up && link.Up && seconds >= 0.05 && seconds <= 8;
                // Counters can decrease on adapter reset or wrap. Do not infer a 32-bit
                // rollover from a 64-bit counter or manufacture traffic across sleep.
                long? incoming = continuous ? Delta(link.Received, old.Received) : null;
                long? outgoing = continuous ? Delta(link.Sent, old.Sent) : null;
                link.Download = incoming.HasValue ? (double?)(incoming.Value / seconds) : null;
                link.Upload = outgoing.HasValue ? (double?)(outgoing.Value / seconds) : null;
                link.NewErrors = continuous ? Sum(Delta(link.ReceiveErrors, old.ReceiveErrors),
                    Delta(link.SendErrors, old.SendErrors)) : null;
                link.NewDiscards = continuous ? Delta(link.Discards, old.Discards) : null;
                link.SessionReceived = Session(old.SessionReceived, link.Received, incoming);
                link.SessionSent = Session(old.SessionSent, link.Sent, outgoing);
                link.Preferred = false;
                next.Add(link.Id, new Counters {
                    At = now, Up = link.Up, Received = link.Received, Sent = link.Sent,
                    ReceiveErrors = link.ReceiveErrors, SendErrors = link.SendErrors, Discards = link.Discards,
                    SessionReceived = link.SessionReceived, SessionSent = link.SessionSent
                });
                result.Add(link);
            }
            // Preserve session totals through a transient enumeration failure or unplug.
            // Bound the number of stale entries when software creates temporary adapters.
            foreach (var old in previous)
            {
                if (next.Count >= 256) break;
                if (next.ContainsKey(old.Key)) continue;
                old.Value.Up = false;
                next.Add(old.Key, old.Value);
            }
            previous = next;
            result = result.OrderByDescending(a => Rank(a, preferred4, preferred6))
                .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList();
            if (result.Count > 0 && Rank(result[0], preferred4, preferred6) >= 3)
                result[0].Preferred = true;
            return result;
        }

        private static long? Valid(long counter)
        {
            return counter >= 0 ? (long?)counter : null;
        }

        private static long? Delta(long? current, long? prior)
        {
            return prior >= 0 && current >= prior ? current - prior : null;
        }

        private static long? Sum(long? a, long? b)
        {
            return a >= 0 && b >= 0 && a <= Int64.MaxValue - b ? a + b : null;
        }

        private static long? Session(long? previousTotal, long? current, long? delta)
        {
            if (!current.HasValue) return previousTotal;
            return Sum(previousTotal ?? 0L, delta ?? 0L);
        }

        private static T Try<T>(Func<T> read, T unavailable)
        {
            try { return read(); }
            catch (Win32Exception) { }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (InvalidOperationException) { }
            catch (NotSupportedException) { }
            return unavailable;
        }
    }
}
