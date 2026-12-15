using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Puls
{
    internal sealed class Wan
    {
        public string Name;
        public bool Up;
        public long? Received, Sent, Errors, Discards;
        public TimeSpan? Uptime;
    }

    internal sealed class Router
    {
        public bool Ok;
        public string Error;
        public TimeSpan? Uptime;
        public double? Load, Memory;
        public List<Wan> Ports = new List<Wan>();

        private const int MaxOutput = 8192;
        private const string Options =
            "-T -a -x -o BatchMode=yes -o PreferredAuthentications=publickey " +
            "-o StrictHostKeyChecking=yes -o CheckHostIP=no -o UpdateHostKeys=no -o VerifyHostKeyDNS=no " +
            "-o ClearAllForwardings=yes -o PermitLocalCommand=no -o ControlMaster=no " +
            "-o ControlPath=none -o ControlPersist=no -o ProxyCommand=none -o ProxyJump=none " +
            "-o KnownHostsCommand=none -o RemoteCommand=none -o Tunnel=no -o AddKeysToAgent=no " +
            "-o CanonicalizeHostname=no -o ConnectTimeout=5 -o ConnectionAttempts=1 " +
            "-o ForkAfterAuthentication=no -o StdinNull=no -o LogLevel=ERROR -- ";

        // The script is constant. Keep the network dump on the router. Send only
        // selected numeric fields and validated WAN names over the SSH channel.
        private const string Probe = @"exec 2>/dev/null
export LC_ALL=C
command -v jsonfilter >/dev/null || exit 20
sys=$(ubus -S call system info) || exit 21
net=$(ubus -S call network.interface dump) || exit 22
number() { case ""$1"" in ''|*[!0-9]*) printf '%s' - ;; *) printf '%s' ""$1"" ;; esac; }
metric() { number ""$(printf '%s' ""$sys"" | jsonfilter -e ""@.$1"")""; }
field() { printf '%s' ""$net"" | jsonfilter -e ""@.interface[@.interface='$name'].$1""; }
printf 'PULS1 %s %s %s %s\n' ""$(metric uptime)"" ""$(metric 'load[0]')"" ""$(metric memory.total)"" ""$(metric memory.available)""
seen=''
printf '%s' ""$net"" | jsonfilter -e '@.interface[*].interface' | while IFS= read -r name; do
    case ""$name"" in *[!A-Za-z0-9_-]*) continue ;; *[Ww][Aa][Nn]*) ;; *) continue ;; esac
    case ""$(field up)"" in true|1) up=1 ;; false|0) up=0 ;; *) continue ;; esac
    age=-
    stats=''
    if [ ""$up"" = 1 ]; then
        age=$(number ""$(field uptime)"")
        dev=$(field l3_device)
        [ -n ""$dev"" ] || dev=$(field device)
        case ""$dev"" in ''|*[!A-Za-z0-9_.-]*) dev='' ;; esac
        case "" $seen "" in *"" $dev ""*) dev='' ;; esac
        if [ -n ""$dev"" ]; then
            seen=""$seen $dev""
            stats=$(awk -v d=""$dev"" '{sub(/:/,"" ""); if ($1==d && NF>=17) {printf ""%s %s %s %s %s %s"", $2,$10,$4,$12,$5,$13; exit}}' /proc/net/dev)
        fi
    fi
    [ -n ""$stats"" ] || stats='- - - - - -'
    printf 'W %s %s %s %s\n' ""$name"" ""$up"" ""$age"" ""$stats""
done
printf 'END\n'
";

        internal static bool Valid(string host)
        {
            if (string.IsNullOrEmpty(host) || host.Length > 320) return false;
            int at = host.IndexOf('@');
            if (at >= 0)
            {
                if (!Regex.IsMatch(host.Substring(0, at), @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z")) return false;
                host = host.Substring(at + 1);
            }
            if (host.Length == 0 || host.Length > 253) return false;
            if (host.Contains(":"))
            {
                IPAddress address;
                return Regex.IsMatch(host, @"\A[0-9a-fA-F:.]+\z") && IPAddress.TryParse(host, out address)
                    && address.AddressFamily == AddressFamily.InterNetworkV6;
            }
            foreach (string part in host.Split('.'))
                if (!Regex.IsMatch(part, @"\A[A-Za-z0-9_][A-Za-z0-9_-]{0,62}\z")) return false;
            return true;
        }

        private static Router Failure(string message) { return new Router { Error = message }; }

        internal static Router Read(string host)
        {
            if (!Valid(host)) return Failure("Укажите псевдоним SSH или адрес в формате пользователь@хост.");
            string directory = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
                ? "Sysnative" : "System32";
            string ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                directory, "OpenSSH", "ssh.exe");
            if (!File.Exists(ssh)) return Failure("Клиент OpenSSH для Windows не установлен.");
            using (var process = new Process())
            {
                process.StartInfo = new ProcessStartInfo(ssh, Options + host + " sh -s")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                try
                {
                    process.Start();
                    var output = Drain(process.StandardOutput, true);
                    var errors = Drain(process.StandardError, false);
                    using (var input = process.StandardInput) input.Write(Probe.Replace("\r", ""));
                    if (!process.WaitForExit(9000) || !Task.WaitAll(new Task[] { output, errors }, 500))
                        return Failure("Роутер не ответил вовремя.");
                    if (process.ExitCode == 20) return Failure("На роутере недоступен jsonfilter.");
                    if (process.ExitCode == 21 || process.ExitCode == 22)
                        return Failure("Нет доступа к данным ubus на роутере.");
                    if (process.ExitCode != 0)
                        return Failure("Проверьте адрес, ключ SSH и сохранённый ключ хоста.");
                    return Parse(output.Result);
                }
                catch (Exception) { return Failure("Не удалось получить данные через OpenSSH."); }
                finally
                {
                    try { if (!process.HasExited) { process.Kill(); process.WaitForExit(500); } }
                    catch (Exception) { }
                }
            }
        }

        private static async Task<string> Drain(StreamReader stream, bool keep)
        {
            var buffer = new char[1024];
            var text = keep ? new StringBuilder() : null;
            int count;
            while ((count = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (text == null) continue;
                if (text.Length + count > MaxOutput) text = null;
                else text.Append(buffer, 0, count);
            }
            return text == null ? null : text.ToString();
        }

        private static long? Value(string word)
        {
            long n;
            return long.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n >= 0
                ? (long?)n : null;
        }

        private static long? Sum(string left, string right)
        {
            long? a = Value(left), b = Value(right);
            return a.HasValue && b.HasValue && a <= long.MaxValue - b ? a + b : null;
        }

        private static TimeSpan? Duration(string text)
        {
            long? seconds = Value(text);
            if (!seconds.HasValue || seconds > UInt32.MaxValue) return null;
            return TimeSpan.FromSeconds(seconds.Value);
        }

        internal static Router Parse(string text)
        {
            const string invalid = "Роутер вернул неполные данные OpenWrt.";
            if (string.IsNullOrEmpty(text) || text.Length > MaxOutput) return Failure(invalid);
            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2 || lines[lines.Length - 1] != "END") return Failure(invalid);
            var sys = lines[0].Split(' ');
            if (sys.Length != 5 || sys[0] != "PULS1") return Failure(invalid);
            var router = new Router { Uptime = Duration(sys[1]) };
            if (!router.Uptime.HasValue) return Failure(invalid);
            long? load = Value(sys[2]), total = Value(sys[3]), available = Value(sys[4]);
            if (load <= UInt32.MaxValue) router.Load = load / 65536.0;
            if (total > 0 && available > 0 && available <= total)
                router.Memory = 100.0 * (total - available) / total;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 1; i < lines.Length - 1; i++)
            {
                string[] row = lines[i].Split(' ');
                if (row.Length != 10 || row[0] != "W" || (row[2] != "0" && row[2] != "1") ||
                    !Regex.IsMatch(row[1], @"\A[A-Za-z0-9_-]{1,63}\z") ||
                    row[1].IndexOf("wan", StringComparison.OrdinalIgnoreCase) < 0 ||
                    !seen.Add(row[1])) return Failure(invalid);
                router.Ports.Add(new Wan {
                    Name = row[1], Up = row[2] == "1", Uptime = Duration(row[3]),
                    Received = Value(row[4]), Sent = Value(row[5]),
                    Errors = Sum(row[6], row[7]), Discards = Sum(row[8], row[9])
                });
            }
            router.Ok = true;
            return router;
        }
    }
}
