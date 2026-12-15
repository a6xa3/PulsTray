using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Puls;

internal static class UpdateFeedTests
{
    private const string Root = "https://github.com/a6xa3/PulsTray/releases/";
    private const string Latest = Root + "latest/download/Puls-update.txt";
    private const string Tag = "v60123.2.7";
    private const string Tagged = Root + "download/" + Tag + "/";
    private const string Asset = "https://release-assets.githubusercontent.com/github-production-release-asset/42/sample";
    private static readonly Version Old = new Version(1, 0, 0, 0);
    private static readonly CancellationToken None = CancellationToken.None;
    private static int checks;

    private static void Check(bool success, string message)
    {
        checks++;
        if (!success) throw new Exception("Update feed: " + message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidOperationException ex)
        {
            Check(ex.InnerException == null && !ex.Message.Contains("private") &&
                !ex.Message.Contains("https://"), "Never expose remote errors or URLs");
            return;
        }
        throw new Exception("Update feed: expected rejection");
    }

    // The test handler never accesses a network or credential store.
    private sealed class Mock : HttpMessageHandler
    {
        internal readonly Queue<HttpResponseMessage> Responses = new Queue<HttpResponseMessage>();
        internal readonly List<string> Requests = new List<string>();
        internal CancellationTokenSource Cancel;
        internal bool NoCredentials = true;

        internal void Bytes(byte[] data)
        {
            Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }

        internal void Redirect(string url)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(url, UriKind.RelativeOrAbsolute);
            Responses.Enqueue(response);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Requests.Add(req.RequestUri.AbsoluteUri);
            NoCredentials &= req.Method == HttpMethod.Get && req.Headers.Authorization == null &&
                req.Headers.ProxyAuthorization == null && !req.Headers.Contains("Cookie") && req.Content == null;
            if (Cancel != null) { Cancel.Cancel(); token.ThrowIfCancellationRequested(); }
            if (!Responses.Any()) throw new HttpRequestException("private transport error");
            return Task.FromResult(Responses.Dequeue());
        }

        // Each Fetch creates its own client; the queue represents the entire exchange.
        protected override void Dispose(bool disposing) { }
    }

    private sealed class UnknownLength : MemoryStream
    {
        internal UnknownLength(int size) : base(new byte[size]) { }
        public override bool CanSeek { get { return false; } }
    }

    private static byte[] Hash(byte[] data)
    {
        using (var sha = SHA256.Create()) return sha.ComputeHash(data);
    }

    private static string PublicKey(ECDsaCng signer)
    {
        return Convert.ToBase64String(signer.Key.Export(CngKeyBlobFormat.EccPublicBlob));
    }

    internal static int Run()
    {
        checks = 0;
        var method = typeof(UpdateFeed).GetMethod("Handler", BindingFlags.Static | BindingFlags.NonPublic);
        using (var handler = (HttpClientHandler)method.Invoke(null, null))
            Check(!handler.AllowAutoRedirect && !handler.UseProxy && !handler.UseCookies &&
                !handler.UseDefaultCredentials && handler.Credentials == null, "Manual redirects, isolated HTTP");

        // CNG creates an ephemeral P-256 key. Only its public coordinates are exported.
        using (var signer = new ECDsaCng(256))
        using (var another = new ECDsaCng(256))
        {
            var mock = new Mock();
            var source = new UpdateFeed.Source(PublicKey(signer), () => mock);
            var wrong = new UpdateFeed.Source(PublicKey(another), () => mock);
            byte[] image = Encoding.ASCII.GetBytes("MZ mock bytes only");
            string digest = BitConverter.ToString(Hash(image)).Replace("-", "").ToLowerInvariant();
            string text = "PulsTray " + Tag + "\n" + digest + "  Puls.exe\n";
            byte[] manifest = Encoding.ASCII.GetBytes(text);
            byte[] signature = signer.SignHash(Hash(manifest));
            Check(signature.Length == 64, "Raw P1363 signature");
            var valid = source.Verify(manifest, signature);
            Check(valid.Tag == Tag && valid.Version == new Version(60123, 2, 7) && valid.Digest == digest,
                "Manifest fields");
            Check(source.ValidImage(valid, image) && !wrong.ValidImage(valid, image), "Isolated trust roots");
            Check(!source.ValidImage(new ReleaseInfo { Version = valid.Version, Tag = valid.Tag, Digest = digest }, image),
                "Reject a forged release");
            Check(!source.ValidImage(valid, null) && !source.ValidImage(null, image) &&
                !source.ValidImage(valid, new byte[0]) && !source.ValidImage(valid, new byte[8388609]),
                "Invalid image sizes");
            byte[] tampered = (byte[])image.Clone();
            tampered[3] ^= 1;
            Check(!source.ValidImage(valid, tampered), "Modified executable");
            valid.Tag = "v1.0.0";
            Check(!source.ValidImage(valid, image), "Changed tag");
            valid.Tag = Tag;
            valid.Digest = new string('0', 64);
            Check(!source.ValidImage(valid, image), "Changed digest");
            valid.Digest = digest;
            valid.Version = new Version(0, 1, 0);
            Reject(() => source.DownloadAsync(valid, None).GetAwaiter().GetResult());
            Check(mock.Requests.Count == 0, "Reject mutation before networking");

            Reject(() => wrong.Verify(manifest, signature));
            Reject(() => source.Verify(null, signature));
            Reject(() => source.Verify(manifest, null));
            Reject(() => source.Verify(new byte[513], signature));
            Reject(() => source.Verify(manifest, new byte[65]));
            byte[] bad = (byte[])signature.Clone();
            bad[0] ^= 1;
            Reject(() => source.Verify(manifest, bad));
            Reject(() => source.Verify(Encoding.ASCII.GetBytes(text.Replace(Tag, "v1.2.3")), signature));
            foreach (string malformed in new[] {
                text.TrimEnd(), text + "\n", "\uFEFF" + text, text.Replace("\n", "\r\n"),
                text.Replace("  Puls.exe", " Puls.exe"), text.Replace("Puls.exe", "Updater.exe"),
                text.Replace(digest, digest.ToUpperInvariant()), text.Replace(digest, digest.Substring(1)),
                text.Replace(Tag, "v1.2.3-beta"), text.Replace(Tag, "v01.2.3"), text.Replace(Tag, "v1.2"),
                text.Replace(Tag, "v1.2.3.0"), text.Replace(Tag, "v65536.0.0"), text.Replace(Tag, "../other")
            })
            {
                var bytes = Encoding.UTF8.GetBytes(malformed);
                Reject(() => source.Verify(bytes, signer.SignHash(Hash(bytes))));
            }

            mock.Redirect(Tagged + "Puls-update.txt");
            mock.Redirect(Asset + "?private=sample");
            mock.Bytes(manifest);
            mock.Redirect(Asset.Replace("release-assets.", "objects."));
            mock.Bytes(signature);
            mock.Bytes(image);
            var release = source.CheckAsync(Old, None).GetAwaiter().GetResult();
            Check(release != null && release.Tag == Tag, "Newer stable release");
            Check(source.DownloadAsync(release, None).GetAwaiter().GetResult().SequenceEqual(image),
                "Verified mock download");
            Check(mock.NoCredentials && mock.Requests.SequenceEqual(new[] { Latest, Tagged + "Puls-update.txt",
                Asset + "?private=sample", Tagged + "Puls-update.sig", Asset.Replace("release-assets.", "objects."),
                Tagged + "Puls.exe" }), "Signature and binary pinned to the same tag");
            mock.Bytes(tampered);
            Reject(() => source.DownloadAsync(release, None).GetAwaiter().GetResult());
            foreach (Version current in new[] { release.Version, new Version(60123, 2, 7, 0),
                new Version(60123, 2, 7, 1), new Version(60124, 0, 0) })
            {
                mock.Bytes(manifest);
                mock.Bytes(signature);
                Check(source.CheckAsync(current, None).GetAwaiter().GetResult() == null, "No upgrade or downgrade");
            }
            mock.Redirect(Tagged.Replace(Tag, "v1.3.0") + "Puls-update.txt");
            mock.Bytes(manifest);
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            mock.Bytes(manifest);
            mock.Redirect(Tagged.Replace(Tag, "v1.3.0") + "Puls-update.sig");
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            mock.Bytes(manifest);
            mock.Bytes(bad);
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            foreach (string location in new[] {
                Asset.Replace("https://", "http://"), Asset.Replace(".com/", ".com.example.invalid/"),
                Asset.Replace(".com/", ".com:1234/"), Asset.Replace("https://", "https://private@"),
                Asset.Replace("/github-production-release-asset/", "/unknown/"), Asset + "#fragment",
                Tagged + "Puls.exe", Tagged + "Puls-update.sig", Tagged.Replace(Tag, "v1.0.0-rc") + "Puls-update.txt",
                Tagged.Replace("PulsTray/", "other/") + "Puls-update.txt", "https://example.invalid/"
            })
            {
                int before = mock.Requests.Count;
                mock.Redirect(location);
                Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
                Check(mock.Requests.Count == before + 1, "No request to a disallowed redirect");
            }
            for (int i = 0; i < 4; i++) mock.Redirect(Asset);
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            mock.Bytes(new byte[513]);
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            mock.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StreamContent(new UnknownLength(513)) });
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            mock.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.PartialContent)
                { Content = new ByteArrayContent(manifest) });
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            Reject(() => source.CheckAsync(Old, None).GetAwaiter().GetResult());
            using (var cancel = new CancellationTokenSource())
            {
                mock.Cancel = cancel;
                int before = mock.Requests.Count;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try { source.CheckAsync(Old, cancel.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException ex)
                    {
                        Check(ex.CancellationToken == cancel.Token && mock.Requests.Count == before + 1,
                            "Cancellation before and during fetch");
                        continue;
                    }
                    throw new Exception("Update feed: cancellation lost");
                }
            }
        }
        return checks;
    }
}
