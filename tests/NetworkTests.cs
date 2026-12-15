using System;
using System.Linq;
using System.Net;
using Puls;

internal static class NetworkTests
{
    private static int assertions;

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("Network: " + description);
        assertions++;
    }

    private static Link Sample(int number, long? received, long? sent, bool up = true)
    {
        return new Link { Id = number.ToString(), Index4 = number, Index6 = number,
            Up = up, Received = received, Sent = sent, ReceiveErrors = 1, SendErrors = 2, Discards = 3 };
    }

    // Synthetic counters and reserved documentation addresses only. No live network access.
    internal static int Run()
    {
        assertions = 0;
        var sampler = new NetworkSampler();
        var first = Sample(1, 20000000000, 10000000000);
        var second = Sample(2, 550, 170);
        var down = Sample(3, 0, 0, false);
        first.Gateway = "example";
        var list = sampler.Update(new[] { down, first, second }, 1, 2, 1);
        Check(list[0] == second && list.Last() == down && list.Count(x => x.Preferred) == 1, "active route first");
        Check(first.Download == null && first.Upload == null && first.SessionReceived == 0 &&
            first.SessionSent == 0 && first.NewErrors == null, "initial sample is a baseline");
        var next = Sample(1, 20000000100, 10000000030);
        next.ReceiveErrors = 4;
        next.SendErrors = 3;
        next.Discards = 5;
        var idle = Sample(2, 550, 170);
        list = sampler.Update(new[] { idle, next }, 3.5, 0, 1);
        Check(list[0] == next && next.Preferred, "IPv6 default route");
        Check(next.Download == 40 && next.Upload == 12 && next.SessionReceived == 100 &&
            next.SessionSent == 30, "64-bit byte counters and measured interval");
        Check(next.NewErrors == 4 && next.NewDiscards == 2, "combined error deltas");
        Check(idle.Download == 0 && idle.Upload == 0 && idle.NewErrors == 0, "valid idle interval");

        var reset = Sample(1, 10, 5);
        sampler.Update(new[] { reset }, 5.5, 0, 0);
        Check(reset.Download == null && reset.Upload == null && reset.NewErrors == null &&
            reset.NewDiscards == null && reset.SessionReceived == 100, "counter reset");
        var after = Sample(1, 30, 25);
        sampler.Update(new[] { after }, 7.5, 0, 0);
        Check(after.Download == 10 && after.SessionReceived == 120 && after.SessionSent == 50,
            "resume after reset");
        var wake = Sample(1, 1000, 500);
        sampler.Update(new[] { wake }, 107.5, 0, 0);
        Check(wake.Download == null && wake.NewErrors == null && wake.SessionReceived == 120,
            "sleep gap");
        var disconnected = Sample(1, 1200, 600, false);
        sampler.Update(new[] { disconnected }, 109.5, 1, 1);
        Check(!disconnected.Preferred && disconnected.Download == null, "inactive interface");
        var up = Sample(1, 1210, 605);
        up.Gateway = "example";
        sampler.Update(new[] { up }, 111.5, 0, 0);
        Check(up.Preferred && up.Download == null && up.SessionReceived == 120, "gateway fallback on reconnect");
        var partial = Sample(1, null, 615);
        sampler.Update(new[] { partial }, 113.5, 0, 0);
        Check(partial.Download == null && partial.Upload == 5 && partial.SessionReceived == 120,
            "partial statistics");
        var overflow = Sample(1, 1230, 620);
        overflow.ReceiveErrors = overflow.SendErrors = Int64.MaxValue;
        sampler.Update(new[] { overflow }, 115.5, 0, 0);
        Check(overflow.Download == null && overflow.NewErrors == null, "missing baseline and overflow");
        Check(sampler.Update(new Link[0], 117.5, 1, 1).Count == 0, "no interfaces");
        var returned = Sample(1, 1300, 670);
        sampler.Update(new[] { returned }, 119.5, 1, 1);
        Check(returned.SessionReceived == 120 && returned.Download == null,
            "preserve confirmed totals but restart rates after disappearing");

        var v4 = IPAddress.Parse("192.0.2.1");
        var v6 = IPAddress.Parse("2001:db8::1");
        Check(NetworkSampler.Addresses(null) == "", "missing address data");
        Check(NetworkSampler.Addresses(new[] { IPAddress.Any, v6, v4, null, IPAddress.IPv6Any, v4 }) ==
            v4 + ", " + v6, "de-duplicate, filter unspecified values, IPv4 first");
        return assertions;
    }
}
