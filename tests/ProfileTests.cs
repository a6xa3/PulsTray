using System;
using System.Linq;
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
        return n;
    }
}
