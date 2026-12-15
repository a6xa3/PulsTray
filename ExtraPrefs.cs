using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Puls
{
    internal sealed class ExtraPrefs
    {
        internal readonly Dictionary<string,int> TbwOverrides = new Dictionary<string,int>();
        internal bool Pinned, Ping, PollRouter, KeepHistory = true, AutoUpdate = true;
        internal string Adapter = "", RouterHost = "";

        internal static string Hash(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""))).Replace("-", "");
        }

        internal void Parse(string name, string value)
        {
            switch(name)
            {
                case "pinned": Pinned = value == "1"; break;
                case "pingGateway": Ping = value == "1"; break;
                case "history": KeepHistory = value == "1"; break;
                case "autoUpdate": AutoUpdate = value == "1"; break;
                case "adapter": Adapter = Regex.IsMatch(value, @"\A[A-F0-9]{64}\z") ? value : ""; break;
                case "router": RouterHost = Router.Valid(value) ? value : ""; break;
                case "routerPoll": PollRouter = value == "1"; break;
                default:
                    int tbw;
                    if (Regex.IsMatch(name, @"\Atbw\.[A-F0-9]{64}\z") && int.TryParse(value, out tbw) &&
                        tbw >= 1 && tbw <= 10000000) TbwOverrides[name.Substring(4)] = tbw;
                    break;
            }
        }

        internal IEnumerable<string> Lines()
        {
            yield return "pinned=" + (Pinned ? "1" : "0");
            yield return "pingGateway=" + (Ping ? "1" : "0");
            yield return "history=" + (KeepHistory ? "1" : "0");
            yield return "autoUpdate=" + (AutoUpdate ? "1" : "0");
            yield return "adapter=" + Adapter;
            yield return "router=" + (Router.Valid(RouterHost) ? RouterHost : "");
            yield return "routerPoll=" + (PollRouter && Router.Valid(RouterHost) ? "1" : "0");
            foreach (var pair in TbwOverrides) yield return "tbw." + pair.Key + "=" + pair.Value;
        }
    }
}
