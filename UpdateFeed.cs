using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Puls
{
    internal sealed class ReleaseInfo
    {
        public Version Version;
        public string Digest, Tag;
    }

    internal static class UpdateFeed
    {
        private const string Root = "https://github.com/a6xa3/PulsTray/releases/";
        private const string Manifest = "Puls-update.txt", Signature = "Puls-update.sig", Image = "Puls.exe";
        private const int SmallLimit = 512, ImageLimit = 8 * 1024 * 1024;
        private const string Stable = @"v(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}";
        private static readonly Source Official = new Source(SigningKey.PublicBlob, Handler);

        private static HttpMessageHandler Handler()
        {
            return new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
                UseDefaultCredentials = false, PreAuthenticate = false,
                AutomaticDecompression = DecompressionMethods.None,
                SslProtocols = SslProtocols.Tls12
            };
        }

        internal static Task<ReleaseInfo> CheckAsync(Version current, CancellationToken token)
        {
            return Official.CheckAsync(current, token);
        }

        internal static Task<byte[]> DownloadAsync(ReleaseInfo release, CancellationToken token)
        {
            return Official.DownloadAsync(release, token);
        }

        internal static bool ValidImage(ReleaseInfo release, byte[] image)
        {
            return Official.ValidImage(release, image);
        }

        internal static ReleaseInfo Verify(byte[] manifest, byte[] signature)
        {
            return Official.Verify(manifest, signature);
        }

        private static InvalidOperationException Invalid()
        {
            return new InvalidOperationException("Проверка подлинности обновления не пройдена.");
        }

        private static ReleaseInfo Parse(byte[] data)
        {
            if (data == null || data.Length > SmallLimit) throw Invalid();
            var m = Regex.Match(Encoding.ASCII.GetString(data),
                @"\APulsTray (" + Stable + @")\n([0-9a-f]{64})  Puls\.exe\n\z", RegexOptions.CultureInvariant);
            if (!m.Success) throw Invalid();
            string tag = m.Groups[1].Value;
            Version version;
            if (!Version.TryParse(tag.Substring(1), out version) ||
                version.Major > 65534 || version.Minor > 65534 || version.Build > 65534) throw Invalid();
            return new ReleaseInfo { Version = version, Tag = tag, Digest = m.Groups[2].Value };
        }

        private static bool Newer(Version next, Version current)
        {
            if (current == null) throw Invalid();
            return new Version(next.Major, next.Minor, next.Build, 0) >
                new Version(current.Major, current.Minor, Math.Max(0, current.Build), Math.Max(0, current.Revision));
        }

        // Test feeds can use synthetic HTTP and an ephemeral key. Their verified
        // objects are isolated from the official feed even within the same process.
        internal sealed class Source
        {
            private readonly string publicBlob;
            private readonly Func<HttpMessageHandler> create;
            private readonly ConditionalWeakTable<ReleaseInfo, ReleaseInfo> trusted =
                new ConditionalWeakTable<ReleaseInfo, ReleaseInfo>();

            internal Source(string publicBlob, Func<HttpMessageHandler> create)
            {
                this.publicBlob = publicBlob;
                this.create = create;
            }

            internal ReleaseInfo Verify(byte[] manifest, byte[] signature)
            {
                if (manifest == null || manifest.Length > SmallLimit ||
                    signature == null || signature.Length != 64) throw Invalid();
                var bytes = (byte[])manifest.Clone();
                var release = Parse(bytes);
                try
                {
                    // BCRYPT_ECDSA_PUBLIC_P256_MAGIC, cbKey = 32, X and Y coordinates.
                    byte[] blob = Convert.FromBase64String(publicBlob);
                    if (blob.Length != 72 || BitConverter.ToUInt32(blob, 0) != 0x31534345 ||
                        BitConverter.ToUInt32(blob, 4) != 32) throw Invalid();
                    using (var key = CngKey.Import(blob, CngKeyBlobFormat.EccPublicBlob))
                    using (var ec = new ECDsaCng(key))
                    using (var sha = SHA256.Create())
                        if (!ec.VerifyHash(sha.ComputeHash(bytes), signature)) throw Invalid();
                }
                catch (Exception) { throw Invalid(); }
                trusted.Add(release, new ReleaseInfo {
                    Version = release.Version, Tag = release.Tag, Digest = release.Digest });
                return release;
            }

            private ReleaseInfo Approved(ReleaseInfo release)
            {
                ReleaseInfo expected;
                if (release == null || !trusted.TryGetValue(release, out expected) ||
                    expected.Version != release.Version || expected.Tag != release.Tag ||
                    expected.Digest != release.Digest) return null;
                return expected;
            }

            internal bool ValidImage(ReleaseInfo release, byte[] image)
            {
                var approved = Approved(release);
                if (approved == null || image == null || image.Length == 0 || image.Length > ImageLimit) return false;
                using (var sha = SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(image)).Replace("-", "").ToLowerInvariant()
                        == approved.Digest;
            }

            internal async Task<ReleaseInfo> CheckAsync(Version current, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (current == null) throw Invalid();
                byte[] manifest = await Fetch(null, Manifest, token).ConfigureAwait(false);
                // Before verification, the only field used is a strictly numeric tag
                // under the fixed repository path. Never fetch a signature from latest.
                string tag = Parse(manifest).Tag;
                byte[] signature = await Fetch(tag, Signature, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var release = Verify(manifest, signature);
                return Newer(release.Version, current) ? release : null;
            }

            internal async Task<byte[]> DownloadAsync(ReleaseInfo release, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var expected = Approved(release);
                if (expected == null || !Newer(expected.Version, typeof(UpdateFeed).Assembly.GetName().Version))
                    throw Invalid();
                byte[] image = await Fetch(expected.Tag, Image, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!ValidImage(release, image)) throw Invalid();
                return image;
            }

            private async Task<byte[]> Fetch(string tag, string asset, CancellationToken caller)
            {
                int limit = asset == Image ? ImageLimit : SmallLimit;
                try
                {
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller))
                    using (var client = new HttpClient(create()))
                    {
                        timeout.CancelAfter(asset == Image ? 60000 : 20000);
                        var token = timeout.Token;
                        var url = new Uri(Root + (tag == null ? "latest/download/" : "download/" + tag + "/") + asset);
                        client.DefaultRequestHeaders.UserAgent.ParseAdd("PulsTray");
                        for (int hop = 0; hop <= 3; hop++)
                        {
                            token.ThrowIfCancellationRequested();
                            using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead,
                                token).ConfigureAwait(false))
                            {
                                int status = (int)response.StatusCode;
                                if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                                {
                                    url = Redirect(url, response.Headers.Location, asset, ref tag);
                                    continue;
                                }
                                if (status != 200 || response.Content == null) throw Invalid();
                                using (token.Register(() => response.Dispose()))
                                {
                                    byte[] result = await ReadLimited(response.Content, limit, token).ConfigureAwait(false);
                                    token.ThrowIfCancellationRequested();
                                    if (asset == Manifest && tag != null && Parse(result).Tag != tag) throw Invalid();
                                    return result;
                                }
                            }
                        }
                        throw Invalid();
                    }
                }
                catch (Exception)
                {
                    caller.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Не удалось получить или проверить обновление с GitHub.");
                }
            }
        }

        private static Uri Redirect(Uri previous, Uri location, string asset, ref string tag)
        {
            if (location == null) throw Invalid();
            var next = new Uri(previous, location);
            if (next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
                next.Fragment.Length != 0) throw Invalid();
            if (next.Host == "github.com" && next.Query.Length == 0 && previous.Host == "github.com")
            {
                var match = Regex.Match(next.AbsolutePath, @"\A/a6xa3/PulsTray/releases/download/(" +
                    Stable + ")/" + Regex.Escape(asset) + @"\z", RegexOptions.CultureInvariant);
                if (!match.Success || (tag != null && tag != match.Groups[1].Value)) throw Invalid();
                tag = match.Groups[1].Value;
                return next;
            }
            if ((next.Host == "release-assets.githubusercontent.com" || next.Host == "objects.githubusercontent.com") &&
                next.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal))
                return next;
            throw Invalid();
        }

        private static async Task<byte[]> ReadLimited(HttpContent content, int limit, CancellationToken token)
        {
            long? expected = content.Headers.ContentLength;
            if (expected > limit || expected == 0 || content.Headers.ContentEncoding.Count != 0) throw Invalid();
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var output = new MemoryStream())
            {
                byte[] buffer = new byte[Math.Min(limit + 1, 16384)];
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int count = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                    if (count == 0) break;
                    if (output.Length + count > limit) throw Invalid();
                    output.Write(buffer, 0, count);
                }
                if (output.Length == 0 || (expected.HasValue && output.Length != expected.Value)) throw Invalid();
                return output.ToArray();
            }
        }
    }
}
