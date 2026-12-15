using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Puls
{
    internal sealed class AgentConfig
    {
        private const int Limit = 8192;
        internal bool Enabled;
        internal Uri Endpoint;
        internal string Issuer, Thumbprint;

        internal static AgentConfig Read()
        {
            string folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string file = Path.Combine(folder, "agent.json");
            if (!File.Exists(file)) return new AgentConfig();
            if (((File.GetAttributes(folder) | File.GetAttributes(file)) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (stream.Length < 2 || stream.Length > Limit) throw new InvalidDataException();
                using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), false))
                    return Parse(reader.ReadToEnd().TrimStart('\uFEFF'));
            }
        }

        // Consume four scalar JSON properties in any order, with no duplicates or object deserialization.
        private static readonly Regex Field = new Regex(
            @"\G[ \t\r\n]*([,{])[ \t\r\n]*""(enabled|gateway|issuer|thumbprint)""[ \t\r\n]*:[ \t\r\n]*" +
            @"(true|false|""(?:[^""\\\x00-\x1f]|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*"")",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

        internal static AgentConfig Parse(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > Limit) throw new InvalidDataException();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            var decoder = new JavaScriptSerializer { MaxJsonLength = Limit, RecursionLimit = 2 };
            int offset = 0;
            for (int i = 0; i < 4; i++)
            {
                Match part = Field.Match(json, offset);
                string key = part.Groups[2].Value, value = part.Groups[3].Value;
                if (!part.Success || part.Groups[1].Value != (i == 0 ? "{" : ",") ||
                    fields.ContainsKey(key) || (key == "enabled") == value.StartsWith("\"", StringComparison.Ordinal))
                    throw new InvalidDataException();
                fields.Add(key, key == "enabled" ? value : decoder.Deserialize<string>(value));
                offset += part.Length;
            }
            if (!Regex.IsMatch(json.Substring(offset), @"\A[ \t\r\n]*\}[ \t\r\n]*\z")) throw new InvalidDataException();
            var config = new AgentConfig { Enabled = fields["enabled"] == "true", Issuer = fields["issuer"],
                Thumbprint = fields["thumbprint"].ToUpperInvariant() };
            Uri origin;
            string gateway = fields["gateway"];
            if (gateway.Length > 512 || !Regex.IsMatch(gateway,
                    @"\Ahttps://(?:[a-zA-Z0-9.-]+|\[[0-9a-fA-F:]+\])(?::[0-9]{1,5})?/?\z") ||
                !Uri.TryCreate(gateway, UriKind.Absolute, out origin) || !origin.IsWellFormedOriginalString() ||
                origin.Port < 1 || origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" ||
                origin.HostNameType == UriHostNameType.Basic || origin.HostNameType == UriHostNameType.Unknown)
                throw new InvalidDataException();
            config.Endpoint = new Uri(origin, "/v1/heartbeat");
            if (config.Enabled && (config.Issuer.Length == 0) == (config.Thumbprint.Length == 0))
                throw new InvalidDataException();
            if (config.Thumbprint.Length > 0 && !Regex.IsMatch(config.Thumbprint, @"\A[0-9A-F]{40}\z"))
                throw new InvalidDataException();
            if (config.Issuer.Length > 0 && (config.Issuer.Length > 1024 || config.Issuer != config.Issuer.Trim() ||
                !config.Issuer.Contains("=") || Regex.IsMatch(config.Issuer, @"[\x00-\x1F]")))
                throw new InvalidDataException();
            return config;
        }

        internal bool Same(AgentConfig other)
        {
            return other != null && Enabled == other.Enabled && Endpoint == other.Endpoint &&
                Issuer == other.Issuer && Thumbprint == other.Thumbprint;
        }
    }

    internal sealed class DeviceCertificate
    {
        internal string Subject, Issuer, Thumbprint;
        internal bool HasKey, ClientAuth, Signing;
        internal DateTime From, Until;

        private static DeviceCertificate Describe(X509Certificate2 cert)
        {
            bool auth = false, signing = false;
            foreach (var ext in cert.Extensions)
            {
                var usage = ext as X509KeyUsageExtension;
                if (usage != null) signing = (usage.KeyUsages & X509KeyUsageFlags.DigitalSignature) != 0;
                var eku = ext as X509EnhancedKeyUsageExtension;
                if (eku != null)
                    foreach (Oid oid in eku.EnhancedKeyUsages)
                        if (oid.Value == "1.3.6.1.5.5.7.3.2") auth = true;
            }
            return new DeviceCertificate { Subject = cert.Subject, Issuer = cert.Issuer,
                Thumbprint = cert.Thumbprint, HasKey = cert.HasPrivateKey, ClientAuth = auth, Signing = signing,
                From = cert.NotBefore.ToUniversalTime(), Until = cert.NotAfter.ToUniversalTime() };
        }

        internal static int Pick(AgentConfig config, IList<DeviceCertificate> entries, DateTime utc)
        {
            if (config == null || !config.Enabled) return -1;
            Guid identity = Guid.Empty;
            int selected = -1;
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                Guid id;
                if (item == null || !item.ClientAuth || !item.HasKey || !item.Signing ||
                    item.From > utc || item.Until <= utc || item.Subject == null || item.Subject.Length != 39 ||
                    !item.Subject.StartsWith("CN=", StringComparison.OrdinalIgnoreCase) ||
                    !Guid.TryParseExact(item.Subject.Substring(3), "D", out id) || id == Guid.Empty) continue;
                if (config.Issuer.Length != 0 ? config.Issuer != item.Issuer :
                    !String.Equals(config.Thumbprint, item.Thumbprint, StringComparison.OrdinalIgnoreCase)) continue;
                if (identity != Guid.Empty && identity != id) return -1;
                identity = id;
                if (selected < 0 || item.From > entries[selected].From ||
                    (item.From == entries[selected].From && item.Until > entries[selected].Until)) selected = i;
            }
            return selected;
        }

        internal static X509Certificate2 Find(AgentConfig config)
        {
            using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                var certs = store.Certificates;
                try
                {
                    var entries = new List<DeviceCertificate>();
                    foreach (X509Certificate2 cert in certs)
                    {
                        try { entries.Add(Describe(cert)); }
                        catch (CryptographicException) { entries.Add(null); }
                    }
                    int selected = Pick(config, entries, DateTime.UtcNow);
                    return selected < 0 ? null : new X509Certificate2(certs[selected]);
                }
                finally { foreach (X509Certificate2 cert in certs) cert.Dispose(); }
            }
        }
    }

    internal static class AgentTransport
    {
        internal static HttpClientHandler CreateHandler()
        {
            return new HttpClientHandler {
                ClientCertificateOptions = ClientCertificateOption.Manual, SslProtocols = SslProtocols.Tls12,
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false, UseDefaultCredentials = false,
                PreAuthenticate = false, AutomaticDecompression = DecompressionMethods.None
            };
        }

        internal static async Task<bool> Send(HttpMessageHandler handler, Uri endpoint, string payload,
            CancellationToken stop)
        {
            using (var client = new HttpClient(handler))
            using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.MaxResponseContentBufferSize = 1024;
                request.Headers.ConnectionClose = true;
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using (var reply = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, stop)
                    .ConfigureAwait(false))
                {
                    if (reply.StatusCode != HttpStatusCode.OK) return false;
                    byte[] body = await reply.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return body.Length <= 1024 && Regex.IsMatch(new UTF8Encoding(false, true).GetString(body),
                        @"\A[ \t\r\n]*\{[ \t\r\n]*""ok""[ \t\r\n]*:[ \t\r\n]*true[ \t\r\n]*\}[ \t\r\n]*\z");
                }
            }
        }
    }
}
