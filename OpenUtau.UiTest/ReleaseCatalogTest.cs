using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App.Updates;
using Xunit;

namespace OpenUtau.UiTest {
    public class ReleaseCatalogTest {
        const string Root = "https://github.com/heibaiya-dev/NEXTUTAU/releases";
        const string Chinese = "%E9%B8%9F%E9%B8%9F%E7%89%88";
        const string Setup = "NEXTUTAU-26.1-Aurora-CanaryV3-win-x64-Setup.exe";
        static readonly string Hash = new('a', 64);

        sealed class Handler(Func<Uri, HttpResponseMessage> serve) : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                Assert.NotEmpty(request.Headers.UserAgent);
                Assert.Equal(Uri.UriSchemeHttps, request.RequestUri!.Scheme);
                Assert.Contains(request.RequestUri.Host, new[] { "github.com", "api.github.com" });
                return Task.FromResult(serve(request.RequestUri));
            }
        }

        static HttpResponseMessage Body(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 2)]
        public async Task ChecksReleaseChannelAndBindsAssetToTagAndRepository(bool preview, int count) {
            static object Asset(string name, string url) =>
                new { name, browser_download_url = url, size = 12345, digest = "sha256:" + Hash };
            object Release(string tag, bool draft, bool prerelease) => new {
                tag_name = tag, draft, prerelease,
                assets = new[] {
                    Asset(Setup, Root + "/download/" + Uri.EscapeDataString(tag) + "/" + Setup),
                    Asset("other.exe", Root + "/download/wrong/other.exe"),
                    Asset("untrusted.exe", "https://example.org/untrusted.exe"),
                    Asset("wrongname.exe", Root + "/download/" + tag + "/other.exe"),
                }
            };
            var json = JsonSerializer.Serialize(new[] {
                Release("draft", true, false), Release("候选", false, true), Release("鸟鸟版", false, false)
            });
            using var client = new HttpClient(new Handler(uri => {
                Assert.Equal("api.github.com", uri.Host);
                return Body(json);
            }));
            var files = await new ReleaseCatalog(client).ListAsync(preview, CancellationToken.None);
            Assert.Equal(count, files.Count);
            Assert.Equal(Root + "/download/" + Chinese + "/" + Setup, files.Last().Url.AbsoluteUri);
            Assert.All(files, file => {
                Assert.Equal(Setup, file.FileName);
                Assert.Equal(12345L, file.Size);
                Assert.Equal(Hash, file.Sha256);
            });
        }

        [Fact]
        public async Task RateLimitedApiUsesOnlyOfficialAssetRowsWithTheirOwnDigest() {
            const string feed = "releases.win-x64-beta.json";
            string Section(string label, string url, string status = "") =>
                $"<section id=\"release-{label}\"><span>{status}</span><include-fragment src=\"/refs?tag_name=tag\"></include-fragment><include-fragment loading=\"lazy\" src=\"{url}\"></include-fragment></section>";
            string Row(string name, string digest) =>
                $"<li><a href=\"/heibaiya-dev/NEXTUTAU/releases/download/{Chinese}/{name}\">file</a><span>{digest}</span></li>";
            string page = Section("draft", Root + "/expanded_assets/draft", "Draft")
                + Section("pre", Root + "/expanded_assets/pre", "Pre-release")
                + Section("foreign", "https://example.org/expanded_assets/foreign")
                + Section("鸟鸟版", Root + "/expanded_assets/" + Chinese);
            string assets = Row(feed, "") + Row(Setup, "sha256:" + Hash)
                + Row("other.exe", "sha256:invalid") + Row("..%2Fbad.exe", "sha256:" + Hash);
            using var client = new HttpClient(new Handler(uri => {
                if (uri.Host == "api.github.com") return new HttpResponseMessage(HttpStatusCode.Forbidden);
                if (uri.AbsoluteUri == Root) return Body(page);
                Assert.Equal(Root + "/expanded_assets/" + Chinese, uri.AbsoluteUri);
                return Body(assets);
            }));
            var files = await new ReleaseCatalog(client).ListAsync(false, CancellationToken.None);
            Assert.Equal(new[] { feed, Setup, "other.exe" }, files.Select(file => file.FileName));
            Assert.Null(files[0].Sha256);
            Assert.Equal(Hash, files[1].Sha256);
            Assert.Equal(-1L, files[1].Size);
            Assert.Null(files[2].Sha256);
        }

        [Fact]
        public async Task FallbackHasBoundedFanOutAndRejectsUnexpectedRedirects() {
            int requests = 0;
            var page = string.Concat(Enumerable.Range(1, 12).Select(i =>
                $"<section id=\"release-v{i}\"><include-fragment src=\"{Root}/expanded_assets/v{i}\"></include-fragment></section>"));
            using var client = new HttpClient(new Handler(uri => {
                if (uri.Host == "api.github.com") return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (uri.AbsoluteUri == Root) return Body(page);
                Interlocked.Increment(ref requests);
                var response = Body("");
                response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://example.org/wrong");
                return response;
            }));
            await Assert.ThrowsAsync<System.IO.InvalidDataException>(() =>
                new ReleaseCatalog(client).ListAsync(true, CancellationToken.None));
            Assert.Equal(4, requests);
        }

        [Fact]
        public async Task CancellationDoesNotTriggerFallback() {
            int requests = 0;
            using var cancellation = new CancellationTokenSource();
            using var client = new HttpClient(new Handler(uri => {
                requests++;
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new ReleaseCatalog(client).ListAsync(true, cancellation.Token));
            Assert.Equal(1, requests);
        }
    }
}
