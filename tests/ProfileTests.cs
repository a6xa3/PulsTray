using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Puls;

internal static class ProfileTests
{
    internal static int Run()
    {
        int n = 0;
        Action<bool, string> check = (ok, text) => {
            if (!ok) throw new InvalidOperationException(text);
            n++;
        };
        var settings = new Preferences();
        check(!settings.AutoAi, "Fresh installation offline");
        var old = Preferences.Parse(new[] { "autoOpenRouterFree=1", "ssd=72", "poll=30" });
        check(old.AutoAi && old.Ai.Provider == "OpenRouter" && old.Ai.Free &&
              old.SsdLimit == 72 && old.Poll == 30, "Migrate a free-only opt-in");
        check(!Preferences.Parse(new[] { "autoOpenRouterFree=1", "aiModel=paid" }).AutoAi,
            "No legacy opt-in for other models");
        foreach (var provider in AiProfile.Providers)
        {
            var profile = AiProfile.Default(provider);
            if (string.IsNullOrEmpty(profile.Model)) profile.Model = "sample-chat:latest";
            if (string.IsNullOrEmpty(profile.BaseUrl)) profile.BaseUrl = "https://service.example/v1";
            settings.Ai = profile;
            settings.AutoAi = true;
            var saved = settings.Lines();
            var restored = Preferences.Parse(saved);
            check(!restored.ReadFailed && restored.AutoAi && restored.Ai.Provider == profile.Provider &&
                restored.Ai.Model == profile.Model && restored.Ai.BaseUrl == profile.BaseUrl, "Settings round trip");
            check(!Preferences.Parse(saved.Concat(new[] { "aiModel=another-model" }).ToArray()).AutoAi, "Model switch");
            check(!Preferences.Parse(saved.Concat(new[] { "aiBase=https://other.example/v1" }).ToArray()).AutoAi,
                "Address switch");
            profile.SessionKey = Guid.NewGuid().ToString("N");
            saved = settings.Lines();
            check(!saved.Any(x => x.Contains(profile.SessionKey)), "Credentials must stay out of the config");
            restored = Preferences.Parse(saved);
            check(string.IsNullOrEmpty(restored.Ai.SessionKey) && !restored.AutoAi, "Session credentials expire");
        }
        check(Preferences.Parse(new[] { "aiProvider=unrecognized" }).ReadFailed, "Unknown provider");
        check(!Preferences.Parse(new[] { "autoAiFor=bad" }).AutoAi, "Reject unknown binding");
        CredentialTests(check);
        return n;
    }

    // Test doubles only. No Credential Manager, environment lookup, network or file I/O.
    private sealed class Vault : ICredentialStore
    {
        internal readonly Dictionary<string, string> Data = new Dictionary<string, string>();
        internal int Reads, Writes, Deletes;
        internal bool DenyRead, DenyWrite;
        internal string Protected;

        public string Read(string target)
        {
            Reads++;
            if (DenyRead) throw new UnauthorizedAccessException();
            string value;
            return Data.TryGetValue(target, out value) ? value : null;
        }

        public bool Write(string target, string value)
        {
            Writes++;
            if (DenyWrite) throw new UnauthorizedAccessException(value);
            Data.Add(target, value);
            return true;
        }

        public bool Delete(string target)
        {
            Deletes++;
            if (Protected == target) return false;
            Data.Remove(target);
            return true;
        }
    }

    private sealed class NoTransport : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            throw new InvalidOperationException();
        }
    }

    private static void CredentialTests(Action<bool,string> check)
    {
        var type = typeof(CredentialStore).GetNestedType("Credential", BindingFlags.NonPublic);
        check(Marshal.SizeOf(type) == (IntPtr.Size == 8 ? 80 : 52), "CREDENTIALW size");
        check(Marshal.OffsetOf(type, "Blob").ToInt32() == (IntPtr.Size == 8 ? 40 : 28), "Blob alignment");
        var store = new Vault();
        var p = new Preferences();
        string[] lines = null;
        Action save = () => lines = p.Lines();
        var draft = p.Ai.Snapshot();
        string sample = Guid.NewGuid().ToString("N");
        check(!draft.RememberKey && !draft.KeyUnavailable, "Credentials are opt-in");
        check(p.SaveConnection(draft, true, store, save) != null && store.Writes == 0,
            "Never persist an environment key when no key was entered");
        draft.SessionKey = sample;
        check(p.SaveConnection(draft, false, store, save) == null && !p.Ai.RememberKey &&
            store.Writes + store.Reads + store.Deletes == 0, "Session only by default");
        p.AutoAi = true;
        check(p.SaveConnection(draft, true, store, save) == null && p.Ai.RememberKey && !p.AutoAi &&
            store.Writes == 1, "Explicit opt-in does not extend automatic approval");
        var first = p.Ai.KeyReference;
        check(!first.Contains(sample) && !lines.Any(x => x.Contains(sample)), "Reference and config exclude keys");
        p.AutoAi = true;
        save();
        var restored = Preferences.Parse(lines, store);
        check(restored.AutoAi && restored.Ai.SessionKey == sample && !restored.Ai.KeyUnavailable &&
            restored.Ai.RememberKey && store.Reads == 1, "Startup with explicit saved key and consent");
        check(p.SaveConnection(restored.Ai, true, store, save) == null && p.AutoAi &&
            store.Writes == 1 && store.Deletes == 0, "Unchanged connection preserves approval without rewriting");
        var changed = restored.Ai.Snapshot();
        changed.Model = "sample-model";
        check(!Preferences.Parse(lines.Concat(new[] { "aiModel=" + changed.Model }).ToArray(), store).AutoAi,
            "Automatic opt-in bound to model");
        check(p.SaveConnection(changed, true, store, save) == null && !p.AutoAi && p.Ai.KeyReference == first,
            "Changing model reuses credential but revokes auto opt-in");

        int reads = store.Reads;
        foreach (var tail in new[] {
            new[] { "aiProvider=Другой" },
            new[] { "aiBase=" + draft.BaseUrl + "/" },
            new[] { "aiBase=https://example.invalid/v1" },
            new[] { "aiKeyRef=" + sample }
        })
        {
            var other = Preferences.Parse(lines.Concat(tail).ToArray(), store);
            check(!other.AutoAi && other.Ai.KeyUnavailable && other.Ai.Validate(true) != null &&
                store.Reads == reads, "Reject a changed provider, exact URL or malformed reference before lookup");
        }
        changed.BaseUrl = "https://example.invalid/v1";
        changed.Provider = "Другой";
        check(changed.Snapshot().Validate(false) != null, "Snapshot never transfers existing credentials");
        store.DenyRead = true;
        var missing = Preferences.Parse(lines, store);
        check(!missing.AutoAi && missing.Ai.KeyUnavailable && missing.Ai.RememberKey &&
            missing.Ai.KeyReference == first && string.IsNullOrEmpty(missing.Ai.SessionKey),
            "Unavailable credential preserves its reference and blocks automation");
        foreach (bool list in new[] { false, true })
        {
            var h = new NoTransport();
            int lookups = 0;
            bool rejected = false;
            try
            {
                Advisor.SendAsync(h, name => { lookups++; return sample; }, missing.Ai, list,
                    "sample", CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException) { rejected = true; }
            check(rejected && h.Calls == 0 && lookups == 0, "Missing saved key blocks requests and fallback");
        }
        store.DenyRead = false;
        store.Data.Remove(first);
        check(Preferences.Parse(lines, store).Ai.KeyUnavailable, "Deleted externally");
        store.Data[first] = "\r\n";
        check(Preferences.Parse(lines, store).Ai.KeyUnavailable, "Corrupt stored secret");
        store.Data[first] = sample;
        check(Preferences.Parse(missing.Lines(), store).Ai.SessionKey == sample, "Settings save permits credential recovery");

        var replacement = p.Ai.Snapshot();
        replacement.SessionKey = Guid.NewGuid().ToString("N");
        store.DenyWrite = true;
        string failed = p.SaveConnection(replacement, true, store, save);
        check(failed != null && !failed.Contains(replacement.SessionKey) && p.Ai.KeyReference == first &&
            store.Data.Count == 1, "Failed write preserves old credential and redacts errors");
        store.DenyWrite = false;
        check(p.SaveConnection(replacement, true, store, () => { throw new Exception(); }) != null &&
            store.Data.Count == 1 && p.Ai.KeyReference == first && store.Data.ContainsKey(first),
            "Failed settings save removes only the newly added target");
        store.Protected = first;
        check(p.SaveConnection(replacement, true, store, save) != null && p.Ai.KeyReference == first &&
            Preferences.Parse(lines, store).Ai.SessionKey == sample && store.Data.Count == 1,
            "Failed removal rolls settings back");
        store.Protected = null;
        check(p.SaveConnection(replacement, true, store, save) == null && !store.Data.ContainsKey(first) &&
            store.Data.Count == 1 && Preferences.Parse(lines, store).Ai.SessionKey == replacement.SessionKey,
            "Replace a saved key");
        check(p.SaveConnection(p.Ai, false, store, save) == null && !p.Ai.RememberKey &&
            p.Ai.SessionKey == replacement.SessionKey && store.Data.Count == 0 &&
            string.IsNullOrEmpty(Preferences.Parse(lines, store).Ai.SessionKey), "Return to session-only storage");
        draft.SessionKey = new string('x', CredentialStore.MaximumLength + 1);
        check(p.SaveConnection(draft, true, store, save) != null && store.Data.Count == 0,
            "Reject oversized saved keys");
        var local = AiProfile.Default("Ollama");
        local.Model = "test";
        local.SessionKey = sample;
        check(p.SaveConnection(local, true, store, save) == null, "Local service with explicit key");
        store.DenyRead = true;
        check(Preferences.Parse(lines, store).Ai.Validate(false) != null, "No blank-key fallback on local service");
        check(p.SaveConnection(new AiProfile(), false, store, save) == null &&
            !p.Ai.RememberKey && string.IsNullOrEmpty(p.Ai.SessionKey) && store.Data.Count == 0,
            "Explicit removal clears active and stored credential");
    }
}
