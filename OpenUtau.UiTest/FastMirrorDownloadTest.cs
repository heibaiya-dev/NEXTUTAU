using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App.Updates;
using Xunit;

namespace OpenUtau.UiTest {
    public sealed class FastMirrorDownloadTest : IDisposable {
        static readonly Uri Origin = new("https://github.com/heibaiya-dev/NEXTUTAU/releases/download/v1.2.3/update.nupkg");
        static readonly Uri Legacy = new("https://github.com/heibaiya-dev/NEXTUTAU/releases/download/%E9%B8%9F%E9%B8%9F%E7%89%88/NEXTUTAU-26.1-Aurora-CanaryV3-win-x64-Setup.exe");
        static readonly byte[] Package = Enumerable.Range(0, 150000).Select(i => (byte)i).ToArray();
        static readonly string Hash = Convert.ToHexString(SHA256.HashData(Package));
        readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("nextutau-mirror-");
        string Destination => Path.Combine(folder.FullName, "update.nupkg");
        public void Dispose() => folder.Delete(true);

        sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(respond(request.RequestUri!));
            }
        }

        sealed class Stalled : MemoryStream {
            public bool Started, Cancelled;
            public override bool CanSeek => false;
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
                Started = true;
                try {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return 0;
                } finally {
                    Cancelled = cancellationToken.IsCancellationRequested;
                }
            }
        }

        static HttpResponseMessage Response(byte[] bytes) =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

        [Fact]
        public async Task LegacyInstallerKeepsUnicodeTagAndUsesWinningContentLength() {
            var hosts = new List<string>();
            var progress = new List<int>();
            using var client = new HttpClient(new Handler(uri => {
                if (uri == Legacy) {
                    var invalid = Response(Package);
                    invalid.Content.Headers.ContentLength = Package.Length + 1;
                    return invalid;
                }
                Assert.Equal("https://ghfast.top/" + Legacy.AbsoluteUri, uri.AbsoluteUri);
                return Response(Package);
            }));
            await new FastMirrorDownload(client).DownloadAsync(Legacy, Destination, -1, Hash,
                progress.Add, hosts.Add, TestContext.Current.CancellationToken);
            Assert.Equal(new[] { "github.com", "ghfast.top" }, hosts);
            Assert.Equal(Package, File.ReadAllBytes(Destination));
            Assert.Contains(progress, value => value > 0 && value < 100);
            Assert.Equal(100, progress.Last());
        }

        [Fact]
        public async Task LegacyInstallerRejectsMissingOversizedAndCorruptBodies() {
            using var client = new HttpClient(new Handler(uri => {
                if (uri == Legacy) return new(HttpStatusCode.OK) { Content = new StreamContent(new Stalled()) };
                var response = Response(Package);
                response.Content.Headers.ContentLength = uri.Host switch {
                    "ghfast.top" => 0L,
                    "gh-proxy.com" => 1024L * 1024 * 1024 + 1,
                    _ => Package.Length,
                };
                return response;
            }));
            var selected = new List<string>();
            await Assert.ThrowsAsync<IOException>(() => new FastMirrorDownload(client).DownloadAsync(
                Legacy, Destination, -1, new string('0', 64), _ => { }, selected.Add, TestContext.Current.CancellationToken));
            Assert.Equal("ghproxy.net", Assert.Single(selected));
            Assert.Empty(folder.GetFiles());
        }

        [Fact]
        public async Task OnlyLegacyInstallerWithDigestCanOmitSize() {
            using var client = new HttpClient(new Handler(_ => throw new Exception("Unexpected request.")));
            var download = new FastMirrorDownload(client);
            Task Attempt(Uri uri, long size, string digest) => download.DownloadAsync(uri, Destination, size,
                digest, _ => { }, _ => { }, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Attempt(Origin, -1, Hash));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Attempt(Legacy, 0, Hash));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Attempt(Legacy, -2, Hash));
            await Assert.ThrowsAsync<ArgumentException>(() => Attempt(Legacy, -1, ""));
            Assert.Empty(folder.GetFiles());
        }

        [Fact]
        public async Task FirstRealBytesWinAndCancelTheStalledBody() {
            var stalled = new Stalled();
            var hosts = new List<string>();
            var progress = new List<int>();
            int winnerRequests = 0;
            using var client = new HttpClient(new Handler(uri => {
                if (uri == Origin) return new(HttpStatusCode.OK) { Content = new StreamContent(stalled) };
                Assert.Equal("https://ghfast.top/" + Origin.AbsoluteUri, uri.AbsoluteUri);
                winnerRequests++;
                return Response(Package);
            }));
            await new FastMirrorDownload(client).DownloadAsync(Origin, Destination, Package.Length, "sha256:" + Hash.ToLowerInvariant(),
                progress.Add, hosts.Add, TestContext.Current.CancellationToken);
            Assert.True(stalled.Started && stalled.Cancelled);
            Assert.Equal("ghfast.top", Assert.Single(hosts));
            Assert.Equal(1, winnerRequests);
            Assert.Equal(Package, File.ReadAllBytes(Destination));
            Assert.Equal(0, progress.First());
            Assert.Equal(100, progress.Last());
            Assert.Equal(progress.Order().Distinct(), progress);
        }

        [Fact]
        public async Task CorruptWinnerIsDiscardedAndNextHostRestartsFromByteZero() {
            byte[] bad = (byte[])Package.Clone();
            bad[^1] ^= 1;
            var hosts = new List<string>();
            File.WriteAllText(Destination, "old");
            using var client = new HttpClient(new Handler(uri => {
                Assert.Equal("old", File.ReadAllText(Destination));
                return Response(uri == Origin ? bad : Package);
            }));
            await new FastMirrorDownload(client).DownloadAsync(Origin, Destination, Package.Length, Hash,
                _ => { }, hosts.Add, TestContext.Current.CancellationToken);
            Assert.Equal(new[] { "github.com", "ghfast.top" }, hosts);
            Assert.Equal(Package, File.ReadAllBytes(Destination));
            Assert.Single(folder.GetFiles());
        }

        [Fact]
        public async Task FailedSourcesNeverReplaceAnExistingFileOrLeavePartials() {
            var attempts = new HashSet<string>();
            File.WriteAllText(Destination, "old");
            using var client = new HttpClient(new Handler(uri => {
                Assert.True(attempts.Add(uri.Host));
                if (uri.Host == "github.com") return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (uri.Host == "ghfast.top") return Response([1, 2, 3]);
                var response = Response(uri.Host == "gh-proxy.com" ? Package[..^1] : [.. Package, 0]);
                response.Content.Headers.ContentLength = Package.Length;
                return response;
            }));
            await Assert.ThrowsAsync<IOException>(() => new FastMirrorDownload(client).DownloadAsync(Origin,
                Destination, Package.Length, Hash, value => Assert.True(value < 100), _ => { }, TestContext.Current.CancellationToken));
            Assert.Equal(4, attempts.Count);
            Assert.Equal("old", File.ReadAllText(Destination));
            Assert.Single(folder.GetFiles());
        }

        [Fact]
        public async Task CancellationWhileSavingDoesNotTriggerFallback() {
            using var cancel = new CancellationTokenSource();
            var hosts = new List<string>();
            using var client = new HttpClient(new Handler(_ => Response(Package)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FastMirrorDownload(client).DownloadAsync(
                Origin, Destination, Package.Length, Hash, value => { if (value > 0) cancel.Cancel(); }, hosts.Add, cancel.Token));
            Assert.Single(hosts);
            Assert.Empty(folder.GetFiles());
        }

        [Theory]
        [InlineData("http://github.com/heibaiya-dev/NEXTUTAU/releases/download/v1/update.nupkg")]
        [InlineData("https://github.com/other/NEXTUTAU/releases/download/v1/update.nupkg")]
        [InlineData("https://github.com/heibaiya-dev/NEXTUTAU/releases/download/v1/update.nupkg?secret=1")]
        [InlineData("https://user:secret@github.com/heibaiya-dev/NEXTUTAU/releases/download/v1/update.nupkg")]
        [InlineData("https://github.com/heibaiya-dev/NEXTUTAU/releases/download/v1/private%2Ffile")]
        [InlineData("https://github.com/heibaiya-dev/NEXTUTAU/releases/download/鸟鸟版%5C../update.nupkg")]
        [InlineData("https://github.com/heibaiya-dev/NEXTUTAU/releases/download/..%252F鸟鸟版/update.nupkg")]
        [InlineData("https://github.com:4433/heibaiya-dev/NEXTUTAU/releases/download/v1/update.nupkg")]
        [InlineData("https://github.com.heibaiya.dev/heibaiya-dev/NEXTUTAU/releases/download/v1/update.nupkg")]
        public async Task NonPublicAssetIsRejectedBeforeAnyRequest(string address) {
            using var client = new HttpClient(new Handler(_ => throw new InvalidOperationException("Unexpected request.")));
            await Assert.ThrowsAsync<ArgumentException>(() => new FastMirrorDownload(client).DownloadAsync(
                new Uri(address), Destination, Package.Length, Hash, _ => { }, _ => { }, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task MissingDigestAndAuthenticatedClientDoNotStartDownloads() {
            using var client = new HttpClient(new Handler(_ => throw new Exception("Unexpected request.")));
            var download = new FastMirrorDownload(client);
            Task Attempt(string hash) => download.DownloadAsync(Origin, Destination, Package.Length, hash,
                _ => { }, _ => { }, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<ArgumentException>(() => Attempt(""));
            client.DefaultRequestHeaders.Authorization = new("Bearer", "private");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(Hash));
            Assert.Empty(folder.GetFiles());
        }
    }
}
