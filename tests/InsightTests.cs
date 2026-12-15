using System;
using System.Collections.Generic;
using System.Linq;
using Puls;
internal static class InsightTests
{
    internal static int Run()
    {
        int count = 0;
        Action<bool,string> check = (v,reason) => { if(!v) throw new Exception(reason); count++; };
        var settings = new Preferences();
        var disk = new Disk { Model = "Lexar SSD ARES 1TB", Media="SSD", Bus="NVMe", Size=1024000000000,
            DataUnitsWritten=195312500, DataUnitsRead=1953125000, HostReadCommands=210000001, HostWriteCommands=100000000 };
        Func<Endurance> rate = () => Endurance.Get(disk, settings);
        check(rate().Tbw == 1000 && rate().Percent == 10.0, "Only bytes written contribute to TBW");
        disk.Model = "Lexar SSD ARES PRO 1TB";
        check(rate().Tbw == 750,"Separate editions");
        disk.Model = "Lexar NM790 2TB";
        check(rate().Tbw == 0,"Reject wrong size");
        disk.Size *= 2;
        check(rate().Tbw == 1500,"2TB decimal capacity");
        disk.Model = "Lexar SSD ARES OEM Example 2TB";
        check(rate().Tbw == 0,"Ambiguous edition");
        disk.Model = "YMTC PC41Q-2TB-A";
        check(rate().Tbw == 600,"OEM capacity and suffix");
        disk.Model = "YMTC PC41Q 1TB";
        check(rate().Tbw == 0,"Inconsistent size");
        disk.Size = 1024000000000;
        check(rate().Tbw == 300, "Family and capacity");
        disk.Model = "Samsung SSD 970 EVO Plus 1TB";
        check(rate().Tbw == 600, "Samsung rating");
        disk.Media = "HDD";
        check(rate().Tbw == 0 && Endurance.ModelKey(disk)==null, "HDD");
        disk.Media = "SSD";
        disk.Model = "Unknown disk";
        check(rate().Tbw == 0 && rate().Percent == null, "Unknown models");
        var key = Endurance.ModelKey(disk);
        settings.Extra.TbwOverrides[key] = 50;
        check(rate().Percent == 200.0 && rate().Manual, "Above TBW retained");
        disk.DataUnitsWritten = null;
        check(!rate().Percent.HasValue, "No guessed wear");
        check(Endurance.Busy(disk)=="—" && Endurance.Rate(null, 4)=="—" &&
            Endurance.RequestSize(0,0)=="—","Missing/short data");
        settings.Extra.Adapter=ExtraPrefs.Hash("SYNTHETIC");
        settings.Extra.Ping=true;
        settings.Extra.RouterHost="monitor@example.invalid";
        settings.Extra.PollRouter=true;
        settings.Extra.Pinned=true;
        settings.Extra.KeepHistory=false;
        var copy=Preferences.Parse(settings.Lines());
        check(copy.Extra.TbwOverrides[key]==50 && copy.Extra.Pinned && copy.Extra.Ping &&
            copy.Extra.Adapter==settings.Extra.Adapter && copy.Extra.PollRouter &&
            copy.Extra.RouterHost==settings.Extra.RouterHost && !copy.Extra.KeepHistory, "Preferences roundtrip");
        var net = new NetworkWatch(new ExtraPrefs { Ping=true });
        net.Links.Add(new Link { Id="SYNTHETIC", Name="SYNTHETIC", Address="SYNTHETIC", Dns="SYNTHETIC",
            Gateway="SYNTHETIC", Up=true, Preferred=true, Download=1400000, Upload=900000, NewDiscards=2 });
        net.Select();
        net.Replies.AddRange(new long?[] { null, 2, 4 });
        net.Device=new Router { Ok=true, Ports=new List<Wan>{ new Wan {Name="SYNTHETIC", Up=true} } };
        net.DeviceTime=DateTime.Now;
        check(net.Quality().Contains("1 из 3"), "Gateway reply summary");
        check(!net.Signals().Any(), "One missed packet is not an incident");
        net.Replies.AddRange(new long?[] { null, null, null, null });
        check(net.Signals().Any(x => x.Key == "net/gateway"), "Loss of a previously responsive gateway");
        net.Replies.RemoveRange(3,4);
        var state=new StorageState();
        disk.Model="SYNTHETIC";
        disk.ErrorLogEntries=15;
        disk.CriticalTempMinutes=13;
        state.Disks.Add(disk);
        var text=Report.Data(new Sample(),new List<Sample>(),state,new List<Issue>(),settings,new Trends(), net,
            new StorageEvents{Available=true});
        check(!text.Contains("SYNTHETIC") && !text.Contains("example.invalid") &&
            text.Contains("210000001") && text.Contains("контроллера 15") && text.Contains("1 из 3") &&
            text.Contains("storageEventsDays=7"), "Report privacy and diagnostics");
        check(Advisor.Prompt.Contains("простыми словами") && Advisor.Prompt.Contains("прогноз"),"Advice instructions");
        return count;
    }
}
