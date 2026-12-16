using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Puls;

// Pure policy tests and a fake HTTP handler. No service, event log, network, hardware or certificate store.
internal static class AgentTests
{
    private const string Config = "{\"enabled\":true,\"gateway\":\"https://gateway.example.org:8443\"," +
        "\"issuer\":\"CN=Example Devices CA\",\"thumbprint\":\"\"}";
    private static readonly DateTime Start = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static int checks;

    private static void Check(bool success, string label)
    {
        checks++;
        if (!success) throw new InvalidOperationException("Agent: " + label);
    }

    private static void Invalid(string json)
    {
        try { AgentConfig.Parse(json); }
        catch (InvalidDataException) { checks++; return; }
        throw new InvalidOperationException("Agent: invalid config accepted");
    }

    private static void Configuration()
    {
        var config = AgentConfig.Parse(Config);
        Check(config.Enabled && config.Endpoint.AbsoluteUri == "https://gateway.example.org:8443/v1/heartbeat",
            "fixed heartbeat path");
        Check(!AgentConfig.Parse(Config.Replace("true", "false")).Enabled, "disabled");
        Check(config.Same(AgentConfig.Parse("\n" + Config + "\t")) && !config.Same(null), "config reload");
        const string origin = "https://gateway.example.org:8443";
        Check(AgentConfig.Parse(Config.Replace(origin, "https://example.org/")).Endpoint.AbsolutePath == "/v1/heartbeat",
            "optional trailing slash");
        foreach (string value in new[] { "http://example.org", "https://abc@example.org",
            "https://example.org?x=y", "https://example.org#tag", "https://example.org/v1", "https://example.org:0",
            "https://example.org:65536", "file:///x", "", " https://example.org", "https://example.org%2fother" })
        {
            Invalid(Config.Replace(origin, value));
        }
        Invalid("{}");
        Invalid(Config + "{}");
        Invalid(Config.Replace("true", "1"));
        Invalid(Config.Replace("true", "\"true\""));
        Invalid(Config.Replace("enabled", "issuer"));
        Invalid(Config.Replace("issuer", "extra"));
        Invalid(Config.Replace("CN=Example Devices CA", ""));
        Invalid(Config.Replace("CN=Example Devices CA", "part of issuer"));
        Invalid(Config.Replace("CN=Example Devices CA", "CN=CA\\n"));
        Invalid(Config.Replace("\"thumbprint\":\"\"", "\"thumbprint\":\"" + new string('A', 40) + "\""));
        Invalid(Config.Replace("CN=Example Devices CA", "").Replace("\"thumbprint\":\"\"", "\"thumbprint\":\"ABCD\""));
    }

    private static DeviceCertificate Entry(Guid id, int age)
    {
        return new DeviceCertificate { Subject = "CN=" + id.ToString("D"), Issuer = "CN=Example Devices CA",
            Thumbprint = new string('A', 40), HasKey = true, ClientAuth = true, Signing = true,
            From = Start.AddDays(-age), Until = Start.AddDays(10) };
    }

    private static void Certificates()
    {
        var config = AgentConfig.Parse(Config);
        Guid device = Guid.NewGuid();
        var old = Entry(device, 10);
        var current = Entry(device, 1);
        var other = Entry(Guid.NewGuid(), 1);
        Check(DeviceCertificate.Pick(config, new[] { old, current }, Start) == 1, "renewal");
        Check(DeviceCertificate.Pick(config, new[] { current, old }, Start) == 0, "renewal independent of store order");
        Check(DeviceCertificate.Pick(config, new[] { current, other }, Start) == -1, "ambiguous devices");
        Check(DeviceCertificate.Pick(config, new DeviceCertificate[0], Start) == -1, "empty store");
        foreach (Action<DeviceCertificate> mutate in new Action<DeviceCertificate>[] {
            c => c.From = Start.AddMinutes(1), c => c.Until = Start, c => c.HasKey = false,
            c => c.ClientAuth = false, c => c.Signing = false, c => c.Issuer += ", O=Example",
            c => c.Subject += ", CN=duplicate", c => c.Subject = "CN=" + Guid.Empty.ToString("D"),
            c => c.Subject = "CN=workstation", c => c.Subject = "OU=" + device.ToString("D") })
        {
            var invalid = Entry(device, 1);
            mutate(invalid);
            Check(DeviceCertificate.Pick(config, new[] { invalid }, Start) == -1, "reject unsuitable certificate");
        }
        var pin = AgentConfig.Parse(Config.Replace("CN=Example Devices CA", "")
            .Replace("\"thumbprint\":\"\"", "\"thumbprint\":\"" + new string('a', 40) + "\""));
        other.Thumbprint = new string('C', 40);
        Check(DeviceCertificate.Pick(pin, new[] { other, current }, Start) == 1, "pinned thumbprint");
        Check(DeviceCertificate.Pick(pin, new[] { other }, Start) == -1 && !config.Same(pin), "no alternate pin");
    }

    private static void Reporting()
    {
        const string marker = "PRIVATE-MARKER";
        var samples = new AgentSnapshot(Start);
        Check(!samples.Warm(Start) && samples.Warm(Start.AddSeconds(15)), "bounded warmup");
        var report = samples.Snapshot(Start.AddSeconds(15));
        Check(report.level == 2 && report.issues.Contains("stale") && report.issues.Contains("partial") && report.cpuPct == null &&
            report.minFreePct == null && report.maxDiskC == null && report.maxWearPct == null, "startup not healthy");
        var data = new StorageState();
        var disk = new Disk { Model = marker, Letters = marker,
            Number = -1, Media = "SSD", Health = "Healthy", Temperature = 45, Wear = 3 };
        var volume = new Volume { Letter = marker, Total = 100, Free = 50 };
        data.Disks.Add(disk);
        data.Volumes.Add(volume);
        var reading = new Sample { Cpu = 13.41, Memory = 43, Uptime = TimeSpan.FromDays(9876), TotalRam = 123456789 };
        samples.SystemReading(reading, Start);
        samples.DiskReading(data, Start);
        report = samples.Snapshot(Start.AddSeconds(1));
        Check(report.level == 0 && report.issues.Length == 0 && report.sentAt == 1893456001 &&
            report.cpuPct == 13.4 && report.memoryPct == 43 && report.minFreePct == 50 &&
            report.maxDiskC == 45 && report.maxWearPct == 3 && report.smartCount == 1 && report.diskCount == 1,
            "healthy measurements");
        var keys = "schema,sentAt,level,cpuPct,memoryPct,minFreePct,maxDiskC,maxWearPct,diskCount,smartCount,issues,agentVersion," +
            "syncWaiting,avAgeDays,updateAgeDays";
        var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(report.Json());
        Check(parsed.Count == 15 && keys.Split(',').All(parsed.ContainsKey), "strict body keys");
        disk.Wear = 60;
        Check(samples.Snapshot(Start).level == 0, "wear at the corporate limit");
        disk.Wear = 61;
        Check(samples.Snapshot(Start).level == 2 && samples.Snapshot(Start).issues.Single() == "wear", "wear above the corporate limit");
        disk.Wear = 3;
        volume.Free = 10;
        Check(samples.Snapshot(Start).level == 1 && samples.Snapshot(Start).issues.Single() == "space", "space warning");
        volume.Free = 3;
        Check(samples.Snapshot(Start).level == 2, "critical space");
        reading.Cpu = 95;
        reading.Memory = 99;
        for (int i = 0; i <= 60; i += 5) samples.SystemReading(reading, Start.AddSeconds(i));
        disk.Temperature = 98;
        disk.Wear = 101;
        disk.Health = "Unhealthy";
        disk.MediaErrors = 1;
        disk.AvailableSpare = 2;
        disk.SpareThreshold = 4;
        disk.CriticalWarning = 1;
        data.Error = marker;
        data.Disks.Add(new Disk { Temperature = 109, Model = marker });
        report = samples.Snapshot(Start.AddSeconds(60));
        Check(report.level == 2 && report.maxDiskC == 109 && report.diskCount == 2 && report.smartCount == 1 &&
            string.Join(",", report.issues) == "cpu,health,media,memory,nvme,partial,space,spare,temperature,wear",
            "all alerts mapped to allowlisted codes");
        string json = report.Json();
        Check(!json.Contains(marker) && !json.Contains("123456789") && !json.Contains("9876") &&
            Encoding.UTF8.GetByteCount(json) < 4096, "no identifiers, capacity or uptime");
        var missing = new AgentSnapshot(Start);
        missing.SystemReading(new Sample { Cpu = double.NaN, Memory = double.PositiveInfinity }, Start);
        missing.DiskReading(null, Start);
        Check(missing.Snapshot(Start.AddSeconds(180)).issues.Contains("stale"), "collectors denied");
        samples.SystemReading(reading, Start.AddSeconds(180));
        samples.DiskReading(new StorageState(), Start.AddSeconds(179));
        report = samples.Snapshot(Start.AddSeconds(180));
        Check(report.level == 2 && report.issues.Contains("stale") && report.maxDiskC == null, "disk collection stalls");
        samples.DiskReading(data, Start.AddSeconds(360));
        report = samples.Snapshot(Start.AddSeconds(360));
        Check(report.level == 2 && report.issues.Contains("stale") && report.cpuPct == null, "system collector stalls");
        samples.SystemReading(reading, Start.AddSeconds(360));
        Check(!samples.Snapshot(Start.AddSeconds(360)).issues.Contains("stale"), "collector recovery");
    }

    private static string Codes(Workplace w)
    {
        return string.Join(",", w.Codes.Select(c => c.Key + ":" + c.Value));
    }

    // Five-minute readings, the way the service takes them. Returns the time of the last one.
    private static DateTime Run(Workplace w, DateTime at, int minutes, Func<WorkplaceState> reading)
    {
        for (int i = 0; i < minutes; i += 5) w.Observe(reading(), at = at.AddMinutes(5), true);
        return at;
    }

    private static WorkplaceWalk Left(params string[] items)
    {
        return new WorkplaceWalk { Left = items.ToList() };
    }

    private static void WorkplaceRules()
    {
        foreach (var rule in new[] {
            Tuple.Create(60, "onedrive:1", new WorkplaceState { OneDriveOff = true }),
            Tuple.Create(130, "syncstall:2", new WorkplaceState { ClientStall = true }),
            Tuple.Create(10, "antivirus:2", new WorkplaceState { AntivirusOff = true }),
            Tuple.Create(60, "signatures:1", new WorkplaceState { SignatureAge = 4 }),
            Tuple.Create(60, "bitlocker:1", new WorkplaceState { Unencrypted = true }),
            Tuple.Create(60, "intune:1", new WorkplaceState { IntuneStopped = true }),
            Tuple.Create(7 * 24 * 60, "reboot:1", new WorkplaceState { RebootPending = true }) })
        {
            var w = new Workplace();
            w.Observe(rule.Item3, Start, true);
            var at = Run(w, Start, rule.Item1 - 5, () => rule.Item3);
            Check(Codes(w) == "", rule.Item2 + " not before its time");
            at = Run(w, at, 5, () => rule.Item3);
            Check(Codes(w) == rule.Item2, rule.Item2 + " in time");
            at = Run(w, at, 5, () => new WorkplaceState());
            Check(Codes(w) == "", rule.Item2 + " clears when the reading is unknown");
        }
        var fine = new Workplace();
        Run(fine, Start, 24 * 60, () => new WorkplaceState { OneDriveOff = false, ClientStall = false, AntivirusOff = false,
            SignatureAge = 3, Unencrypted = false, RebootPending = false, IntuneStopped = false, Queue = 0 });
        Check(Codes(fine) == "" && fine.SignatureAge == 3 && fine.Waiting == 0, "healthy workplace");

        // Sleep does not count: the PC wakes up after a weekend and OneDrive has had no time yet.
        var slept = new Workplace();
        var now = Run(slept, Start, 30, () => new WorkplaceState { OneDriveOff = true });
        slept.Observe(new WorkplaceState { OneDriveOff = true }, now = now.AddDays(3), true);
        Check(Codes(slept) == "", "sleep is not working time");
        slept.Observe(new WorkplaceState { OneDriveOff = true }, now.AddDays(-9), true);
        Check(Codes(slept) == "", "clock moved back");
        // One bad reading right after waking up is not ten minutes without protection.
        var woke = new Workplace();
        now = Run(woke, Start, 30, () => new WorkplaceState { AntivirusOff = false });
        woke.Observe(new WorkplaceState { AntivirusOff = true }, now = now.AddHours(14), true);
        now = Run(woke, now, 5, () => new WorkplaceState { AntivirusOff = true });
        Check(Codes(woke) == "", "antivirus starts after the wake-up");
        Run(woke, now, 5, () => new WorkplaceState { AntivirusOff = true });
        Check(Codes(woke) == "antivirus:2", "antivirus did not start");
        var pending = new Workplace();
        pending.Observe(new WorkplaceState { RebootPending = true }, Start, true);
        pending.Observe(new WorkplaceState { RebootPending = true }, Start.AddDays(7), true);
        Check(Codes(pending) == "reboot:1", "a pending restart waits in calendar days");

        // The queue may be long, it must not stand still for four hours.
        var queue = new Workplace();
        int left = 900;
        now = Run(queue, Start, 600, () => new WorkplaceState { Queue = left-- });
        Check(Codes(queue) == "" && queue.Waiting == left + 1, "a moving queue");
        now = Run(queue, now, 240, () => new WorkplaceState { Queue = left + 1 });
        Check(Codes(queue) == "", "the first reading starts the clock");
        now = Run(queue, now, 5, () => new WorkplaceState { Queue = left + 1 });
        Check(Codes(queue) == "syncqueue:1", "a standing queue");
        now = Run(queue, now, 5, () => new WorkplaceState { Queue = 0 });
        Check(Codes(queue) == "", "an empty queue");
        now = Run(queue, now, 235, () => new WorkplaceState { Queue = 7 });
        Check(Codes(queue) == "", "a new queue starts its own four hours");

        var busy = new Workplace();
        int turn = 0;
        Run(busy, Start, 600, () => new WorkplaceState { Queue = new[] { 1, 3, 2, 4, 2, 3 }[turn++ / 12 % 6] });
        Check(Codes(busy) == "", "a queue that falls from time to time");
        Check(new[] { 100005, 70000 }.All(n => { var w = new Workplace(); w.Observe(new WorkplaceState { Queue = n }, Start, true); return w.Waiting == Math.Min(n, 100000); }),
            "the gateway takes up to 100000");

        // Items without the cloud mark count only when the next walk, two working hours later, finds them again.
        var sync = new Workplace();
        Check(sync.WalkDue, "walk right after the start");
        sync.Observe(new WorkplaceState { Queue = 0 }, now = Start, true);
        sync.Walked(Left("a", "b", "c", "d", "e"), now);
        Check(Codes(sync) == "" && sync.Waiting == 5 && !sync.WalkDue, "first sight is not a verdict");
        now = Run(sync, now.AddDays(2), 120, () => new WorkplaceState { Queue = 0 });
        Check(!sync.WalkDue, "two working hours, not two days");
        now = Run(sync, now, 10, () => new WorkplaceState { Queue = 0 });
        Check(sync.WalkDue, "second walk");
        sync.Walked(Left("a", "b", "c", "d", "new"), now);
        Check(Codes(sync) == "syncqueue:1" && sync.Waiting == 5, "a few stuck items");
        now = Run(sync, now, 30, () => new WorkplaceState { Queue = 0 });
        Check(sync.WalkDue, "walks more often while something is stuck");
        sync.Walked(Left(), now);
        Check(Codes(sync) == "" && sync.Waiting == 0, "recovered");
        sync.Walked(Left("a", "b", "c", "d", "e"), now);
        now = Run(sync, now, 120, () => new WorkplaceState { Queue = 0 });
        sync.Walked(Left("a", "b", "c", "d", "e"), now);
        Check(Codes(sync) == "syncstall:2", "stalled client with an empty queue");
        sync.Walked(null, now);
        Check(Codes(sync) == "" && sync.Waiting == 0, "a failed walk is unknown");
        sync.Walked(new WorkplaceWalk(), now);
        Check(sync.Waiting == 0 && Codes(sync) == "", "no cloud marks at all is unknown");

        // Old files dragged into OneDrive keep their dates. While some of them leave, the client works.
        var moving = new Workplace();
        var files = Enumerable.Range(0, 2000).Select(i => "f" + i).ToArray();
        moving.Observe(new WorkplaceState(), now = Start, true);
        for (int gone = 0; gone < 1600; gone += 400)
        {
            moving.Walked(Left(files.Skip(gone).ToArray()), now);
            Check(Codes(moving) == (gone == 0 ? "" : "syncqueue:1"), "a large upload in progress " + gone);
            now = Run(moving, now, 120, () => new WorkplaceState());
        }
        moving.Walked(Left(files.Skip(1200).ToArray()), now);
        Check(Codes(moving) == "syncstall:2", "the upload stopped");
        // A walk that hangs must not keep its last verdict for ever.
        now = Run(moving, now, 240, () => new WorkplaceState());
        Check(Codes(moving) == "syncstall:2", "walk result still valid");
        now = Run(moving, now, 5, () => new WorkplaceState());
        Check(Codes(moving) == "" && moving.Waiting == null, "walk result expired");

        // Without a network nothing can be uploaded, so offline hours do not count.
        var offline = new Workplace();
        offline.Walked(Left("a", "b", "c", "d", "e"), now = Start);
        for (int i = 0; i < 600; i++) offline.Observe(new WorkplaceState(), now = now.AddMinutes(5), false);
        offline.Walked(Left("a", "b", "c", "d", "e"), now);
        Check(Codes(offline) == "", "two days without a network");

        var updates = new Workplace();
        Check(updates.Waiting == null && updates.UpdateAge == null, "nothing read yet");
        updates.Walked(new WorkplaceWalk { LastUpdate = Start.AddDays(-45) }, Start);
        Check(Codes(updates) == "" && updates.UpdateAge == 45, "45 days");
        updates.Walked(new WorkplaceWalk { LastUpdate = Start.AddDays(-46) }, Start);
        Check(Codes(updates) == "updates:1", "46 days");
        updates.Walked(new WorkplaceWalk { LastUpdate = Start.AddDays(2) }, Start);
        Check(Codes(updates) == "" && updates.UpdateAge == 0, "update date in the future");

        // In the heartbeat: codes are merged, a silent collector turns into unknown, names stay on the PC.
        var snapshot = new AgentSnapshot(Start);
        var storage = new StorageState();
        storage.Disks.Add(new Disk { Health = "Healthy", Temperature = 40, Wear = 1, Media = "SSD" });
        storage.Volumes.Add(new Volume { Letter = "C:", Total = 100, Free = 50 });
        snapshot.Work.Walked(Left("C:\\PRIVATE-MARKER.docx"), Start);
        snapshot.Work.Walked(new WorkplaceWalk { Left = new List<string> { "C:\\PRIVATE-MARKER.docx" }, LastUpdate = Start.AddDays(-60) }, Start);
        snapshot.Work.Observe(new WorkplaceState { SignatureAge = 1 }, Start, true);
        snapshot.SystemReading(new Sample { Cpu = 1, Memory = 1 }, Start);
        snapshot.DiskReading(storage, Start);
        var report = snapshot.Snapshot(Start);
        Check(report.level == 1 && report.issues.Single() == "updates" && report.syncWaiting == 1 && report.avAgeDays == 1 &&
            report.updateAgeDays == 60 && !report.Json().Contains("PRIVATE"), "workplace in the heartbeat");
        var later = Start.AddMinutes(31);
        snapshot.SystemReading(new Sample { Cpu = 1, Memory = 1 }, later);
        snapshot.DiskReading(storage, later);
        report = snapshot.Snapshot(later);
        Check(report.level == 0 && report.issues.Length == 0 && report.syncWaiting == null && report.avAgeDays == null &&
            report.updateAgeDays == null, "a collector that stopped is unknown, not healthy and not failed");
    }

    private static void WorkplaceParsing()
    {
        var log = WorkplaceReader.ClientLog("SyncProgressState: 16777216\r\r\n  FilesToUpload = 12\r\r\nChangesToSend = 3\r\r\n" +
            "syncStallDetected = 0\r\nscanStateStallDetected = 1\r\nFilesToUpload = 999\r\nUserName = 7\r\n");
        Check(log["FilesToUpload"] == 12 && log["ChangesToSend"] == 3 && log["scanStateStallDetected"] == 1 && log.Count == 4,
            "client log: known numbers, first occurrence");
        Check(WorkplaceReader.ClientLog("").Count == 0 && WorkplaceReader.ClientLog("FilesToUpload = -1\nFilesToUpload = x").Count == 0,
            "client log without numbers");
        var ignore = WorkplaceReader.Ignored(new[] { "*.db", "*.db-wal", "node_modules", "", null });
        foreach (string name in new[] { "node_modules", ".DS_Store", "EhThumbs.db", ".lock", "base.laccdb", "x.tpm", "cache.db-wal" })
            Check(WorkplaceReader.Ignored(new string[0])(name), "excluded by the client itself: " + name);
        foreach (string name in new[] { "Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.10191.1.2", "Package_for_RollupFix~31bf3856ad364e35~amd64~~19041.10191.1.1",
            "Microsoft-Windows-Foundation-Package~31bf3856ad364e35~amd64~~10.0.26100.10191" })
            Check(WorkplaceReader.Brings(name, 10191), "package of the current build: " + name);
        foreach (string name in new[] { "Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.10075.1.25", "Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.101910.1.2",
            "Package_for_DotNetRollup_481~31bf3856ad364e35~amd64~~10.0.9300.1", "Package_for_KB10191~31bf3856ad364e35~amd64~~26100.1.1.10191" })
            Check(!WorkplaceReader.Brings(name, 10191), "another package: " + name);
        var uploaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".docx", "" };
        Check(WorkplaceReader.Uploadable(@"C:\x\a.DOCX", uploaded) && WorkplaceReader.Uploadable(@"C:\x.y\LICENSE", uploaded) &&
            WorkplaceReader.Uploadable(@"C:\x\new.folder\", uploaded) && !WorkplaceReader.Uploadable(@"C:\x\a.pst", uploaded),
            "a type that never reached the cloud is excluded somewhere, folders always count");
        foreach (string name in new[] { "desktop.ini", "Thumbs.db", "~$report.docx", "~WRL0001.tmp", "x.TMP", "link.lnk", "a.DB", "a.db-wal", "Node_Modules" })
            Check(ignore(name), "never uploaded: " + name);
        foreach (string name in new[] { "report.docx", "a.dbx", "my node_modules", "tmp", "план.xlsx" })
            Check(!ignore(name), "must be uploaded: " + name);
        Check(WorkplaceReader.Roots(new[] { @"C:\Users\a\OneDrive - X", @"c:\users\a\onedrive - x\", @"C:\Users\a\OneDrive - X\Docs", @"C:\Users\a\X",
            @"\\server\share", "", null, "C:" }).SequenceEqual(new[] { @"C:\Users\a\X", @"C:\Users\a\OneDrive - X" }), "local folders, each once");
    }

    private sealed class Reply : HttpMessageHandler
    {
        internal int Calls;
        internal HttpStatusCode Code = HttpStatusCode.OK;
        internal string Text = "{\"ok\":true}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Calls++;
            Check(req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v1/heartbeat" &&
                req.Headers.Authorization == null && req.Content.Headers.ContentType.MediaType == "application/json" &&
                await req.Content.ReadAsStringAsync() == "{}", "single JSON request, no authorization header");
            return new HttpResponseMessage(Code) { Content = new StringContent(Text) };
        }
    }

    private static void Transport()
    {
        using (var h = AgentTransport.CreateHandler())
            Check(!h.UseCookies && !h.UseProxy && !h.UseDefaultCredentials && !h.AllowAutoRedirect &&
                h.ClientCertificateOptions == ClientCertificateOption.Manual, "no ambient transport");
        var uri = AgentConfig.Parse(Config).Endpoint;
        Func<Reply, bool> send = r => AgentTransport.Send(r, uri, "{}", CancellationToken.None).GetAwaiter().GetResult();
        var ok = new Reply();
        Check(send(ok) && ok.Calls == 1, "exact acknowledgement");
        Check(send(new Reply { Text = "{ \"ok\" : true }\n" }), "JSON whitespace");
        foreach (var code in new[] { 202, 204, 301, 307, 400, 401, 403, 429, 500 })
        {
            var failed = new Reply { Code = (HttpStatusCode)code };
            Check(!send(failed) && failed.Calls == 1, "reject other status without retry");
        }
        foreach (string text in new[] { "", "true", "{\"ok\":false}", "{\"ok\":1}",
            "{\"ok\":true,\"extra\":1}", "{\"ok\":true,\"ok\":true}", "{\"ok\":true}{}" })
            Check(!send(new Reply { Text = text }), "invalid acknowledgement");
    }

    internal static int Run()
    {
        checks = 0;
        Configuration();
        Certificates();
        Reporting();
        WorkplaceRules();
        WorkplaceParsing();
        Transport();
        return checks;
    }

    public static void Main() { Console.WriteLine("PASS: {0} agent checks", Run()); }
}
