using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Puls;

internal static class AdvisorTests
{
    private const string Sample = "Вымышленный ПК. ЦП 15 %, ОЗУ 40 %, SSD 36 °C, порог 80 °C.";
    private const string Good = "{\"choices\":[{\"message\":{\"content\":\"  Тест  \"},\"finish_reason\":\"stop\"}]}";
    private static readonly string Marker = Guid.NewGuid().ToString("N");
    private static int checks;

    private static void Check(bool success, string description)
    {
        checks++;
        if (!success) throw new InvalidOperationException("Advisor: " + description);
    }

    // Only this in-memory transport is used. Even the credential lookup is a local stub.
    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls, Reads;
        internal int Status = 200;
        internal string Reply = Good, Url, Auth, Method, Variable, Body;
        internal string Dummy = Marker;
        internal bool Fault;
        internal CancellationTokenSource Cancel;
        internal Dictionary<string, object> Payload;

        internal string Read(string variable)
        {
            Reads++;
            Variable = variable;
            return Dummy;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Calls++;
            Method = req.Method.Method;
            Url = req.RequestUri.AbsoluteUri;
            Auth = req.Headers.Authorization == null ? null : req.Headers.Authorization.ToString();
            if (req.Content != null)
            {
                Body = await req.Content.ReadAsStringAsync();
                Payload = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Body);
            }
            if (Fault) throw new HttpRequestException(Marker);
            if (Cancel != null)
            {
                Cancel.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return new HttpResponseMessage((HttpStatusCode)Status)
                { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }

    private static Advisor.Result Call(Handler h, AiProfile p, bool list = false,
        string data = Sample, CancellationToken token = default(CancellationToken))
    {
        return Advisor.SendAsync(h, h.Read, p, list, data, token).GetAwaiter().GetResult();
    }

    private static void Reject(Handler h, AiProfile p, int expectedCalls, bool list = false, string data = Sample)
    {
        try { Call(h, p, list, data); }
        catch (InvalidOperationException ex)
        {
            Check(h.Calls == expectedCalls, "Unexpected number of requests");
            Check(ex.InnerException == null && !ex.ToString().Contains(Marker), "Sensitive error text");
            return;
        }
        throw new InvalidOperationException("Advisor: expected request or response rejection");
    }

    private static void Routing()
    {
        var config = typeof(Advisor).GetMethod("Handler", BindingFlags.Static | BindingFlags.NonPublic);
        using (var h = (HttpClientHandler)config.Invoke(null, null))
            Check(!h.UseCookies && !h.UseProxy && !h.AllowAutoRedirect && !h.UseDefaultCredentials,
                "No ambient credentials, proxies, cookies or redirects");
        string[] names = { "OpenRouter", "OpenAI", "DeepSeek", "Ollama", "LM Studio", "Другой" };
        string[] urls = { "https://openrouter.ai/api/v1", "https://api.openai.com/v1",
            "https://api.deepseek.com/v1", "http://127.0.0.1:11434/v1", "http://127.0.0.1:1234/v1",
            "https://example.invalid/custom/v1" };
        string[] variables = { "OPENROUTER_API_KEY", "OPENAI_API_KEY", "DEEPSEEK_API_KEY", "", "", "" };
        Check(AiProfile.Providers.SequenceEqual(names), "Exact provider list");
        for (int i = 0; i < names.Length; i++)
        {
            var p = AiProfile.Default(names[i]);
            if (i == 5) p.BaseUrl = urls[i] + "/";
            if (i >= 3) p.Model = "org/model-2.0:custom";
            Check(p.KeyName == variables[i] && p.Validate(true) == null, "Defaults: " + names[i]);
            var h = new Handler();
            Check(Call(h, p).Answer == "Тест", "Extract text");
            Check(h.Calls == 1 && h.Method == "POST" && h.Url == urls[i] + "/chat/completions",
                "Chat endpoint: " + names[i]);
            Check(h.Reads == (i < 3 ? 1 : 0) && (h.Variable ?? "") == variables[i], "Credential isolation");
            Check(h.Auth == (i < 3 ? "Bearer " + Marker : null), "Authorization header");
            Check((string)h.Payload["model"] == p.Model && h.Body.Contains(Sample) && !h.Body.Contains(Marker)
                && !h.Payload.ContainsKey("models"), "One selected model, no secrets or fallback");
            Check(h.Payload.ContainsKey("max_completion_tokens") == (i == 1)
                && h.Payload.ContainsKey("max_tokens") == (i != 1)
                && h.Payload.ContainsKey("reasoning") == (i == 0)
                && h.Payload.ContainsKey("thinking") == (i == 2)
                && h.Payload.ContainsKey("provider") == (i == 0), "Protocol-specific fields");
            if (i == 0) ZeroCaps(h);
            var catalog = new Handler { Reply = "{\"data\":[{\"id\":\"model-B\"},{\"id\":\"model-A\"}]}" };
            p.Model = "";
            Check(Call(catalog, p, true).Models.SequenceEqual(new[] { "model-A", "model-B" }), "Sorted model list");
            Check(catalog.Method == "GET" && catalog.Url == urls[i] + "/models" && catalog.Body == null
                && catalog.Auth == h.Auth && catalog.Reads == h.Reads, "Model lookup endpoint and credentials");
            p.Model = "another-model";
            p.SessionKey = Marker;
            var session = new Handler { Dummy = null };
            Call(session, p);
            Check(session.Auth == "Bearer " + Marker && session.Reads == 0, "Session overrides lookup");
            Check(!new JavaScriptSerializer().Serialize(p).Contains(Marker), "Session key is not serialized");
            if (i < 3)
            {
                p.BaseUrl = "https://example.invalid/v1";
                p.SessionKey = "";
                var bad = new Handler();
                Reject(bad, p, 0, true);
                Check(bad.Reads == 0, "Validate cloud destination before key lookup");
            }
        }
        var router = new AiProfile { Model = "org/abc:free" };
        var free = new Handler();
        Call(free, router);
        ZeroCaps(free);
        router.Model = "org/abc";
        var paid = new Handler();
        Call(paid, router);
        Check(!paid.Payload.ContainsKey("provider"), "Explicit paid model has no free routing override");
    }

    private static void ZeroCaps(Handler h)
    {
        var provider = (Dictionary<string, object>)h.Payload["provider"];
        var limit = (Dictionary<string, object>)provider["max_price"];
        Check((int)limit["prompt"] == 0 && (int)limit["completion"] == 0 && (int)limit["request"] == 0,
            "Free route cannot raise the price cap");
    }

    private static void Addresses()
    {
        var p = AiProfile.Default("Другой");
        p.Model = "local-model:latest";
        foreach (string host in new[] { "127.0.0.1", "localhost", "LOCALHOST", "[::1]" })
        {
            p.BaseUrl = "http://" + host + ":1234/v1";
            Check(p.Local && p.Validate(true) == null, "Allow literal loopback");
        }
        foreach (string address in new[] {
            null, "", "http://127.1/v1", "http://0177.0.0.1", "http://2130706433", "http://127.0.0.2",
            "http://localhost.example.invalid", "http://localhost.", "http://[::ffff:127.0.0.1]",
            "https://foo@example.invalid/v1", "http://localhost:80@other.invalid/v1", "file:///x",
            "https://example.invalid/v1?token=x", "https://example.invalid/#f", "http://localhost:65536/v1",
            "http://localhost\\@example.invalid/v1", "http://localhost\r\n.example.invalid", "https://@example.invalid"
        })
        {
            p.BaseUrl = address;
            Check(!p.Local && p.Validate(true) != null, "Reject ambiguous, insecure or credential-bearing URL");
        }
        p.BaseUrl = "https://example.invalid/v1";
        p.SessionKey = "invalid\r\nheader";
        Reject(new Handler(), p, 0);
        p.SessionKey = Marker;
        p.Model = Marker;
        Reject(new Handler(), p, 0);
        p.Model = "model";
        p.BaseUrl += "/" + Marker;
        Reject(new Handler(), p, 0);
    }

    private static void Responses()
    {
        var p = new AiProfile();
        foreach (int status in new[] { 301, 302, 307, 400, 401, 403, 404, 429, 500, 502, 503 })
            Reject(new Handler { Status = status, Reply = Marker }, p, 1);
        foreach (string value in new[] {
            "", "bad", "null", "{\"choices\":[]}", "{\"error\":{\"message\":\"" + Marker + "\"}}",
            Good.Replace("Тест", Marker), Good.Replace("stop", "length"), Good.Replace("Тест", "sk-" + Marker),
            Good.Replace("Тест", new string('x', 6100)), Good + new string(' ', 140000)
        }) Reject(new Handler { Reply = value }, p, 1);
        Reject(new Handler { Fault = true }, p, 1);
        Reject(new Handler { Dummy = null }, p, 0);
        foreach (string data in new[] { null, " ", Marker, new string('x', 65536), new string('я', 18000) })
            Reject(new Handler(), p, 0, false, data);

        var catalog = new Handler { Reply = "{\"data\":[null,{\"id\":42},{\"id\":\"bad\\nname\"}," +
            "{\"id\":\"" + Marker + "\"},{\"id\":\"ok\"},{\"id\":\"ok\"},{\"id\":\"sk-" +
            Guid.NewGuid().ToString("N") + "\"}]}" + new string(' ', 140000) };
        Check(Call(catalog, p, true).Models.SequenceEqual(new[] { "ok" }), "Filter unsafe and duplicate IDs");
        Check(Call(new Handler { Reply = "{\"data\":[]}" }, p, true).Models.Length == 0, "Empty catalog");
        Reject(new Handler { Reply = "{}" }, p, 1, true);
        Reject(new Handler { Status = 401, Reply = Marker }, p, 1, true);

        foreach (bool list in new[] { false, true })
        using (var cts = new CancellationTokenSource())
        {
            foreach (string stage in new[] { "during request", "before request" })
            {
                bool started = !cts.IsCancellationRequested;
                var handler = new Handler { Cancel = cts };
                try { Call(handler, p, list, Sample, cts.Token); }
                catch (OperationCanceledException ex)
                {
                    Check(ex.CancellationToken == cts.Token && handler.Calls == (started ? 1 : 0),
                        "Cancellation " + stage);
                    continue;
                }
                throw new InvalidOperationException("Advisor: missed cancellation " + stage);
            }
        }
    }

    internal static int Run()
    {
        checks = 0;
        Routing();
        Addresses();
        Responses();
        return checks;
    }
}
