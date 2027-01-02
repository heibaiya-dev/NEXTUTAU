using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App;
using OpenUtau.App.Updates;
using OpenUtau.App.ViewModels;
using Velopack;
using Velopack.Locators;
using Xunit;

namespace OpenUtau.UiTest {
    public sealed class HotfixPackagesTest : IDisposable {
        const string AppId = UpdaterViewModel.VelopackPackId;
        const string Rid = "win-x64";
        const string Channel = Rid + "-beta";
        const string Origin = "https://github.com/heibaiya-dev/NEXTUTAU-Hotfix/releases/download/Hotfix-00001/";
        static readonly string Current = AppReleaseVersion.PackageVersion;
        static readonly string Next = $"{SemanticVersion.Parse(Current).Major + 1}.1.0-canary.5.aurora.4.flash";
        static readonly byte[] Full = Nupkg(Next);
        static readonly byte[] Delta = "signed delta"u8.ToArray();
        readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("nextutau-hotfix-");
        static CancellationToken Token => TestContext.Current.CancellationToken;
        public void Dispose() => folder.Delete(true);

        static byte[] Nupkg(string version, string id = AppId, string channel = Channel) {
            using var bytes = new MemoryStream();
            using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true)) {
                using var writer = new StreamWriter(archive.CreateEntry(id + ".nuspec").Open());
                writer.Write($"""
                    <package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
                      <metadata><id>{id}</id><version>{version}</version><channel>{channel}</channel></metadata>
                    </package>
                    """);
            }
            return bytes.ToArray();
        }

        static HotfixPatch Patch(string kind = "fix", string? version = null, byte[]? bytes = null, bool delta = false) {
            version ??= Next;
            HotfixAsset Asset(string type, byte[] data) => new($"{AppId}-{version}-{Channel}-{type}.nupkg",
                data.Length, Convert.ToHexStringLower(SHA256.HashData(data)));
            return new HotfixPatch("Hotfix-00001", "Update title", kind, Current, Rid, "package",
                new HotfixPackage(version, Asset("full", bytes ?? Full), delta ? Asset("delta", Delta) : null), MinVersion: Current);
        }

        sealed class Packages(Func<Uri, byte[]> respond) : HttpMessageHandler {
            public readonly List<string> Requests = [];
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                token.ThrowIfCancellationRequested();
                var url = request.RequestUri!;
                Requests.Add(url.AbsoluteUri);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(respond(url)) });
            }
        }

        TestVelopackLocator Locator(string? version = null, string appId = AppId, VelopackAsset? local = null) =>
            new(appId, version ?? Current, folder.FullName, folder.FullName, folder.FullName,
                Path.Combine(folder.FullName, "Update.exe"), Channel, localPackage: local);

        sealed class Unavailable(string path, bool portable)
                : TestVelopackLocator(HotfixPackagesTest.AppId, HotfixPackagesTest.Current, path) {
            public override bool IsPortable => portable;
            public override SemanticVersion? CurrentlyInstalledVersion => portable ? base.CurrentlyInstalledVersion : null;
        }

        [Theory]
        [InlineData("fix")]
        [InlineData("beta")]
        [InlineData("feature")]
        public async Task OnlyAcceptanceFetchesTheSignedPackageAndCorruptWinnerIsRetried(string kind) {
            var patch = Patch(kind);
            var asset = patch.Package!.Full;
            var handler = new Packages(uri => uri.Host == "github.com" ? new byte[Full.Length] : Full);
            using var http = new HttpClient(handler);
            var offer = Assert.IsType<UpdateOffer>(await HotfixPackages.CreateOfferAsync(patch, Rid, Locator(), http, Token));
            Assert.Empty(handler.Requests);
            Assert.Empty(folder.GetFiles("*.nupkg"));
            Assert.Null(offer.Installer);
            Assert.Equal(Next, offer.Version.ToString());
            var info = Assert.IsType<UpdateInfo>(offer.Info);
            Assert.False(info.IsDowngrade);
            Assert.Empty(info.DeltasToTarget);
            Assert.Equal(patch.Title, info.TargetFullRelease.NotesMarkdown);
            Assert.Equal(asset.Sha256.ToUpperInvariant(), info.TargetFullRelease.SHA256);
            Assert.Equal(asset.Size, info.TargetFullRelease.Size);
            var hosts = new List<string>();
            Assert.Null(await offer.DownloadAsync(_ => { }, hosts.Add, Token));
            string url = Origin + asset.FileName;
            Assert.Equal(new[] { url, "https://ghfast.top/" + url }, handler.Requests);
            Assert.Equal(new[] { "github.com", "ghfast.top" }, hosts);
            Assert.Equal(Full, File.ReadAllBytes(Path.Combine(folder.FullName, asset.FileName)));
        }

        [Fact]
        public async Task NoOfferForUnsupportedInstallationsWrongBaseOrNonUpgrade() {
            var handler = new Packages(_ => throw new InvalidOperationException("Unexpected request."));
            using var http = new HttpClient(handler);
            var patch = Patch();
            var locator = Locator();
            Assert.Null(await HotfixPackages.CreateOfferAsync(patch, null, locator, http, Token));
            Assert.Null(await HotfixPackages.CreateOfferAsync(patch, Rid, null, http, Token));
            foreach (var invalid in new TestVelopackLocator[] { new Unavailable(folder.FullName, false),
                    new Unavailable(folder.FullName, true), Locator(appId: "Other"), Locator("1.0.0"), Locator(Next) }) {
                Assert.Null(await HotfixPackages.CreateOfferAsync(patch, Rid, invalid, http, Token));
            }
            foreach (var invalid in new[] { patch with { From = "any", MinVersion = null },
                    Patch(delta: true) with { From = "any" }, patch with { Rid = "win-arm64" },
                    patch with { Action = null }, patch with { Package = null }, Patch(version: "invalid"),
                    Patch(version: "0.0.1"), Patch(version: Current), Patch(version: Current + "+metadata") }) {
                Assert.Null(await HotfixPackages.CreateOfferAsync(invalid, Rid, locator, http, Token));
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                HotfixPackages.CreateOfferAsync(patch, new CancellationToken(true)));
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task RejectsUnsafePathsAndUnboundedOrUnverifiedAssetsBeforeAnyRequest() {
            var handler = new Packages(_ => throw new InvalidOperationException("Unexpected request."));
            using var http = new HttpClient(handler);
            var patch = Patch();
            var package = patch.Package!;
            var asset = package.Full;
            var locator = Locator();
            foreach (var invalid in new[] { asset with { FileName = "../" + asset.FileName },
                    asset with { FileName = asset.FileName.Replace(Rid, "win-arm64") }, asset with { Size = -1 },
                    asset with { Size = 0 }, asset with { Size = 1073741825 }, asset with { Sha256 = new string('x', 64) },
                    asset with { Sha256 = "sha256:" + asset.Sha256 } }) {
                Assert.Null(await HotfixPackages.CreateOfferAsync(patch with { Package = package with { Full = invalid } },
                    Rid, locator, http, Token));
            }
            Assert.Null(await HotfixPackages.CreateOfferAsync(patch with { Id = "Hotfix-../other" }, Rid, locator, http, Token));
            Assert.Null(await HotfixPackages.CreateOfferAsync(patch with { Package = package with { Delta = asset } }, Rid, locator, http, Token));
            await Assert.ThrowsAsync<ArgumentException>(() => new FastMirrorDownload(http).DownloadAsync(
                new Uri(Origin + asset.FileName), Path.Combine(folder.FullName, asset.FileName), asset.Size,
                asset.Sha256, _ => { }, _ => { }, Token));
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task DeltaRequiresMatchingCachedBaseAndCannotReplaceSignedMetadata() {
            var patch = Patch(delta: true);
            var handler = new Packages(_ => Delta);
            using var http = new HttpClient(handler);
            var local = new VelopackAsset { PackageId = AppId, Type = VelopackAssetType.Full,
                FileName = $"{AppId}-{Current}-{Channel}-full.nupkg", Version = SemanticVersion.Parse(Current) };
            foreach (var other in new VelopackAsset?[] { null, local with { Version = SemanticVersion.Parse("1.0.0") },
                    local with { PackageId = "Other" } }) {
                var fullOnly = await HotfixPackages.CreateOfferAsync(patch, Rid, Locator(local: other), http, Token);
                Assert.Empty(Assert.IsType<UpdateOffer>(fullOnly).Info!.DeltasToTarget);
            }
            var newer = local with { Version = SemanticVersion.Parse(Next.Split('-')[0]) };
            Assert.Null(await HotfixPackages.CreateOfferAsync(patch, Rid, Locator(local: newer), http, Token));
            var offer = Assert.IsType<UpdateOffer>(await HotfixPackages.CreateOfferAsync(patch, Rid, Locator(local: local), http, Token));
            var delta = Assert.Single(offer.Info!.DeltasToTarget);
            Assert.Equal(VelopackAssetType.Delta, delta.Type);
            Assert.Equal(patch.Package!.Delta!.FileName, delta.FileName);
            var path = Path.Combine(folder.FullName, delta.FileName);
            Task Download(VelopackAsset entry) => offer.Source.DownloadReleaseEntry(null!, entry, path, _ => { }, Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => Download(delta with { SHA256 = new string('0', 64) }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Download(delta with { Size = delta.Size + 1 }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Download(delta with { FileName = "other-delta.nupkg" }));
            Assert.Empty(handler.Requests);
            await Download(delta);
            Assert.Equal(Origin + delta.FileName, Assert.Single(handler.Requests));
            Assert.Equal(Delta, File.ReadAllBytes(path));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CachedPackageMustMatchTheSignedBytes(bool valid) {
            var patch = Patch();
            var handler = new Packages(_ => Full);
            using var http = new HttpClient(handler);
            var offer = Assert.IsType<UpdateOffer>(await HotfixPackages.CreateOfferAsync(patch, Rid, Locator(), http, Token));
            string path = Path.Combine(folder.FullName, patch.Package!.Full.FileName);
            File.WriteAllBytes(path, valid ? Full : new byte[Full.Length]);
            await offer.DownloadAsync(_ => { }, _ => { }, Token);
            if (valid) Assert.Empty(handler.Requests);
            else Assert.Single(handler.Requests);
            Assert.Equal(Full, File.ReadAllBytes(path));
        }

        [Fact]
        public async Task DelayedAcceptanceCannotReplaceANewerPreparedUpdate() {
            var handler = new Packages(_ => throw new InvalidOperationException("Unexpected request."));
            using var http = new HttpClient(handler);
            var offer = Assert.IsType<UpdateOffer>(await HotfixPackages.CreateOfferAsync(Patch(), Rid, Locator(), http, Token));
            var newer = Next.Split('-')[0];
            var path = Path.Combine(folder.FullName, $"{AppId}-{newer}-{Channel}-full.nupkg");
            var bytes = Nupkg(newer);
            File.WriteAllBytes(path, bytes);
            await Assert.ThrowsAsync<InvalidOperationException>(() => offer.DownloadAsync(_ => { }, _ => { }, Token));
            Assert.Empty(handler.Requests);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }

        [Fact]
        public async Task OnlyTimedOutHotfixRoutesRetryAndVerifiedHostLeadsNextRace() {
            int attempts = 0;
            var handler = new Packages(uri => {
                if (uri.Host != "gh-proxy.com") return Full[..^1];
                if (++attempts == 1) throw new TimeoutException();
                return Full;
            });
            using var http = new HttpClient(handler);
            var downloader = new FastMirrorDownload(http);
            var patch = Patch();
            var path = Path.Combine(folder.FullName, patch.Package!.Full.FileName);
            Task Download() => downloader.DownloadHotfixAsync(patch, false, path, _ => { }, _ => { }, Token);
            await Download();
            Assert.Equal(5, handler.Requests.Count);
            Assert.Equal(2, attempts);
            Assert.Equal(Full, File.ReadAllBytes(path));
            handler.Requests.Clear();
            await Download();
            Assert.StartsWith("https://gh-proxy.com/" + Origin, Assert.Single(handler.Requests));
            Assert.Empty(folder.GetFiles("*.partial"));
        }

        [Fact]
        public async Task NoValidMirrorLeavesNoPackageToApply() {
            var handler = new Packages(uri => uri.Host == "github.com" ? Full[..^1] : new byte[Full.Length]);
            using var http = new HttpClient(handler);
            var offer = Assert.IsType<UpdateOffer>(await HotfixPackages.CreateOfferAsync(Patch(), Rid, Locator(), http, Token));
            await Assert.ThrowsAsync<IOException>(() => offer.DownloadAsync(_ => { }, _ => { }, Token));
            Assert.Equal(4, handler.Requests.Count);
            Assert.Empty(folder.GetFiles("*.nupkg"));
            Assert.Empty(folder.GetFiles("*.partial"));
        }

        [Fact]
        public async Task ValidDigestCannotAuthorizeWrongAppVersionOrChannel() {
            foreach (var bytes in new[] { Nupkg(Next, "Other"), Nupkg(Current), Nupkg(Next, channel: "win-arm64-beta") }) {
                var patch = Patch(bytes: bytes);
                using var http = new HttpClient(new Packages(_ => bytes));
                var offer = Assert.IsType<UpdateOffer>(await HotfixPackages.CreateOfferAsync(patch, Rid, Locator(), http, Token));
                await Assert.ThrowsAsync<InvalidDataException>(() => offer.DownloadAsync(_ => { }, _ => { }, Token));
                Assert.Empty(folder.GetFiles("*.nupkg"));
            }
        }
    }
}
