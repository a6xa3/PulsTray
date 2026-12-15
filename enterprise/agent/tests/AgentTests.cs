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
        var keys = "schema,sentAt,level,cpuPct,memoryPct,minFreePct,maxDiskC,maxWearPct,diskCount,smartCount,issues,agentVersion";
        var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(report.Json());
        Check(parsed.Count == 12 && keys.Split(',').All(parsed.ContainsKey), "strict body keys");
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
        Transport();
        return checks;
    }

    public static void Main() { Console.WriteLine("PASS: {0} agent checks", Run()); }
}
