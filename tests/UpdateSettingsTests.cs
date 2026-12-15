using System;
using System.Linq;
using Puls;
internal static class UpdateSettingsTests
{
    internal static int Run()
    {
        int n = 0;
        Action<bool,string> check = (v,reason) => { if (!v) throw new Exception(reason); n++; };
        var settings = new Preferences { Notify=false, LoadAlerts=false, Poll=300, FreeLimit=19,
            HddLimit=48, SsdLimit=69, AutoAi=true, Ai=AiProfile.Default("Ollama") };
        settings.Ai.Model="example:local";
        settings.Extra.RouterHost="monitor@example.invalid";
        settings.Extra.PollRouter=true;
        settings.Extra.Pinned=true;
        settings.Extra.Ping=true;
        settings.Extra.Adapter=ExtraPrefs.Hash("test");
        settings.Extra.TbwOverrides[ExtraPrefs.Hash("sample")]=400;
        settings.Extra.KeepHistory=false;
        settings.Extra.AutoUpdate=false;
        string[] before=settings.Lines();
        string[] proof=UpdateManager.Proof(settings);
        var candidate=Preferences.Parse(before);
        check(UpdateManager.Matches(candidate,proof), "All settings survive update");
        check(candidate.Lines().SequenceEqual(before), "Persisted values are stable");
        foreach (var value in before)
        {
            if(value.StartsWith("aiKeyRef=") || value.StartsWith("aiBase=")) continue;
            var missing=Preferences.Parse(before.Where(x=>x!=value).ToArray());
            check(!UpdateManager.Matches(missing,proof),"Lost setting must block upgrade: "+value.Split('=')[0]);
        }
        candidate.ReadFailed=true;
        check(!UpdateManager.Matches(candidate,proof), "Read error must block upgrade");
        var token = Guid.NewGuid().ToString("N");
        settings.Ai.SessionKey=token;
        check(UpdateManager.Problem(settings)!=null,"Do not silently close an active session");
        check(!UpdateManager.Proof(settings).Any(x=>x.Contains(token)),"Transient key not in proof");
        settings.Ai.SessionKey="";
        settings.Ai.KeyReference="bad-reference";
        check(UpdateManager.Problem(settings)!=null,"No silent missing credential");
        return n;
    }
}
