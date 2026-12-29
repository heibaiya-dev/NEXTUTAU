using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App.Updates;
using OpenUtau.App.ViewModels;
using Velopack;
using Velopack.Locators;
using Xunit;

namespace OpenUtau.UiTest {
    public sealed class DesktopUpdateSourceTest {
        const string Channel = "win-x64-beta";
        const string Repo = "https://github.com/heibaiya-dev/NEXTUTAU/releases/download/tag/";
        const string FileName = "NEXTUTAU.Local-26.1.0-canary.4.aurora-full.nupkg";
        const string Version = "26.1.0-canary.4.aurora";
        const string FeedName = "releases.win-x64-beta.json";
        static readonly byte[] Content = "test update package"u8.ToArray();

        [Theory]
        [InlineData("26.1-Aurora-CanaryV4", true, Version)]
        [InlineData("26.1-Aurora-CanaryV4", false, null)]
        [InlineData("26.1.2.3.4", false, "26.1.2003004")]
        [InlineData("26.1", true, "26.1.0")]
        [InlineData("26.1-AlphaV9", true, "26.1.0-alpha.9")]
        [InlineData("26.1-Aurora-CanaryV04", true, null)]
        [InlineData("26.1-Aurora-CanaryV5.1Flash", true, "26.1.0-canary.5.aurora.1.flash")]
        [InlineData("26.1-Aurora-CanaryV5.3-Fast", true, "26.1.0-canary.5.aurora.3.fast")]
        [InlineData("26.1-Aurora-CanaryV5.3-Flash", true, "26.1.0-canary.5.aurora.3.flash")]
        [InlineData("26.1-Aurora-CanaryV5.3-Flash", false, null)]
        [InlineData("26.1-Aurora-CanaryV5.5-LTSC", true, "26.1.0-canary.5.aurora.5.ltsc")]
        [InlineData("26.1-Aurora-CanaryV5.5LTSC", true, "26.1.0-canary.5.aurora.5.ltsc")]
        [InlineData("26.1-Aurora-CanaryV5.5-LTSC", false, null)]
        public void RecognizesOnlyEligibleSetups(string label, bool preview, string? expected) {
            string file = $"NEXTUTAU-{label}-win-x64-Setup.exe";
            Assert.Equal(expected, DesktopUpdateSource.SetupVersion(file, "win-x64", preview)?.ToString());
            Assert.Null(DesktopUpdateSource.SetupVersion(file, "win-arm64", preview));
        }

        sealed class MockRelease(string feed) : HttpMessageHandler {
            public int Downloads;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                HttpContent body;
                if (request.RequestUri!.AbsoluteUri == Repo + FeedName) body = new StringContent(feed);
                else {
                    Assert.EndsWith(FileName, request.RequestUri.AbsoluteUri);
                    Downloads++;
                    body = new ByteArrayContent(Content);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
            }
        }

        [Theory]
        [InlineData("26.1.0-canary.3.aurora", true)]
        [InlineData("26.1.0-canary.4.aurora", false)]
        [InlineData("26.1.0", false)]
        public async Task OnlyNewerPackagesAreOfferedAndNoProbeBeforeAcceptance(string current, bool expected) {
            var dir = Directory.CreateTempSubdirectory("nextutau-feed-");
            try {
                var feed = JsonSerializer.Serialize(new { Assets = new[] { new {
                    PackageId = UpdaterViewModel.VelopackPackId, Version, FileName, Type = "Full",
                    Size = Content.Length, SHA256 = Convert.ToHexString(SHA256.HashData(Content)),
                    SHA1 = Convert.ToHexString(SHA1.HashData(Content)),
                } } });
                var handler = new MockRelease(feed);
                using var http = new HttpClient(handler);
                var source = new DesktopUpdateSource(http, [
                    new ReleaseFile(new Uri(Repo + FeedName), FeedName, -1, null),
                    new ReleaseFile(new Uri(Repo + FileName), FileName, Content.Length, null)
                ], CancellationToken.None);
                var locator = new TestVelopackLocator(UpdaterViewModel.VelopackPackId, current, dir.FullName);
                var manager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = Channel,
                    AllowVersionDowngrade = false }, locator);
                var info = await manager.CheckForUpdatesAsync();
                Assert.Equal(expected, info != null);
                Assert.Equal(0, handler.Downloads);
                if (info == null) return;
                Assert.Equal(Version, info.TargetFullRelease.Version.ToString());
                var path = Path.Combine(dir.FullName, FileName);
                await source.DownloadReleaseEntry(null!, info.TargetFullRelease, path, _ => { }, CancellationToken.None);
                Assert.Equal(Content, File.ReadAllBytes(path));
            } finally {
                dir.Delete(true);
            }
        }
    }
}
