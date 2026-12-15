using System;
using System.Linq;
using Puls;

internal static class RouterTests
{
    internal static int Run()
    {
        int checks = 0;
        Action<bool, string> check = (ok, message) => {
            checks++;
            if (!ok) throw new InvalidOperationException("Router: " + message);
        };
        // Reserved documentation addresses, no SSH sessions or local environment access.
        foreach (var host in new[] { "demo", "test_device", "name@example.invalid", "192.0.2.1",
            "example-user@2001:db8::1", "demo-user@branch-a.example.invalid" })
            check(Router.Valid(host), "Valid SSH destination");
        foreach (var bad in new[] {
            null, "", " ", " name", "name ", "name @host", "name@host@host", "@host", "name@",
            "name\targ", "name\narg", "name\r", "-oOption", "name@-v", "host -D 123",
            "user@name:22", "https://example.invalid", "host/dir", "name\"arg", "a;arg", "a|arg",
            "a\u0060arg", "name$var", "a%b", "name&arg", "name..invalid", "[2001:db8::1]",
            new string('a', 65), new string('a', 321)
        }) check(!Router.Valid(bad), "Reject option, unsafe syntax or unsupported destination");

        const string header = "PULS1 12345 81920 1024000 256000\n";
        const string first = "W wan 1 8000 9007199254740993 7654321 10 5 1 3\n";
        const string down = "W wan2 0 - - - - - - -\n";
        const string shared = "W wan6 1 7999 - - - - - -\n";
        const string backup = "W backup_WAN 1 57 42 21 0 0 0 0\n";
        var state = Router.Parse(header + first + down + shared + backup + "END\n");
        check(state.Ok && state.Error == null && state.Ports.Count == 4, "Multiple uplinks");
        check(state.Uptime == TimeSpan.FromSeconds(12345) && state.Load == 1.25 && state.Memory == 75,
            "OpenWrt load scaling and available memory");
        var one = state.Ports[0];
        check(one.Up && one.Name == "wan" && one.Uptime == TimeSpan.FromSeconds(8000), "WAN state");
        check(one.Received == 9007199254740993L && one.Sent == 7654321 && one.Errors == 15 &&
            one.Discards == 4, "Preserve 64-bit counters and add both directions");
        check(!state.Ports[1].Up && !state.Ports[1].Uptime.HasValue && !state.Ports[1].Errors.HasValue,
            "Down interface has no invented uptime or counters");
        check(state.Ports[2].Up && !state.Ports[2].Sent.HasValue, "No double counting shared device");
        check(state.Ports[3].Name == "backup_WAN" && state.Ports[3].Errors == 0 &&
            state.Ports[3].Discards == 0, "Legitimate zeros");
        state = Router.Parse("PULS1 0 0 100 100\r\nEND\r\n");
        check(state.Ok && state.Uptime == TimeSpan.Zero && state.Load == 0 && state.Memory == 0 &&
            !state.Ports.Any(), "No named WAN; valid zero load");
        state = Router.Parse("PULS1 7 - 32 33\nW wan 1 9223372036854775807 9223372036854775808 - " +
            "9223372036854775807 1 - 0\nEND");
        check(state.Ok && !state.Memory.HasValue && !state.Load.HasValue, "Optional system fields");
        var overflow = state.Ports.Single();
        check(!overflow.Uptime.HasValue && !overflow.Received.HasValue && !overflow.Errors.HasValue &&
            !overflow.Discards.HasValue, "Reject overflow and partial sums");
        foreach (string value in new[] {
            null, "", header, header + first, header + first + first + "END",
            header + first.Replace("wan", "lan") + "END", header + first.Replace("wan", "wan/other") + "END",
            header + "W wan ? 0 1 1 1 1 1 1\nEND", header + "W wan 1\nEND",
            "PULS1 - 0 32 16\nEND", "PULS1 4294967296 0 32 16\nEND", new string('x', 8193),
            "unexpected private text\n" + header + "END"
        })
        {
            var failure = Router.Parse(value);
            check(!failure.Ok && !failure.Ports.Any() && !string.IsNullOrEmpty(failure.Error)
                && !failure.Error.Contains("private text"), "Malformed snapshot fails without disclosing text");
        }
        return checks;
    }
}
