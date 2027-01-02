using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Updates;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using Velopack;
using Xunit;
using JsonConvert = Newtonsoft.Json.JsonConvert;

namespace OpenUtau.UiTest {
    public sealed class HotfixTest : IDisposable {
        const string Version = "26.1.0-canary.5.aurora.3.flash";
        const string Rid = "win-x64";
        static readonly HotfixEnvironment Device = new("12345678-12345678-90ABCDEF-90ABCDEF", "windows", "zh-CN",
            new HotfixLocation(IPAddress.Parse("8.8.8.8"), "US", "US-CA"));
        static readonly HotfixSettings All = new(true, true);
        static readonly HotfixSettings FixesOnly = new(false, false);
        static readonly HotfixPatch Fix = new("Hotfix-00001", "备份模式", "fix", "any", "any", "backup-autosave");
        static readonly HotfixPatch Feature = new("Hotfix-00002", "最近工程搜索", "feature", Version, Rid, "recent-search");
        static readonly HotfixPatch Beta = new("Hotfix-00003", "简洁标题", "beta", "any", "any", "compact-title",
            MinVersion: "26.0.0", Requires: [Feature.Id]);
        readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("nextutau-hotfix-test-");
        readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        readonly DateTimeOffset now = DateTimeOffset.Now;
        readonly Mock mock = new();
        readonly HttpClient http;
        readonly HotfixSource source;
        readonly HotfixStore store;
        readonly Tick progress = new();
        string PublicKey => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        static CancellationToken Token => TestContext.Current.CancellationToken;

        public HotfixTest() {
            http = new HttpClient(mock);
            source = new HotfixSource(http, PublicKey);
            store = new HotfixStore(source, folder.FullName, Version, Rid);
        }
        public void Dispose() {
            http.Dispose();
            key.Dispose();
            folder.Delete(true);
        }

        sealed class Tick : IProgress<(int Done, int Total)> {
            public readonly ConcurrentBag<(int Done, int Total)> Reports = [];
            public void Report((int Done, int Total) value) => Reports.Add(value);
        }

        sealed class Mock : HttpMessageHandler {
            public readonly ConcurrentBag<Uri> Requests = [];
            public readonly Dictionary<string, byte[]> Files = [];
            public Func<Uri, byte[]?> Override = _ => null;
            public Func<Uri, CancellationToken, Task>? BeforeResponse;
            public Task Wait = Task.CompletedTask;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                var url = request.RequestUri!;
                Requests.Add(url);
                Assert.Equal("https", url.Scheme);
                Assert.DoesNotContain(Device.DeviceCode, url.AbsoluteUri);
                Assert.DoesNotContain(Device.Target, url.AbsoluteUri);
                Assert.Null(request.Headers.Authorization);
                if (url.Host is "api.ip.sb" or "ipwho.is") {
                    Assert.True(request.Headers.CacheControl?.NoStore);
                    Assert.True(request.Headers.CacheControl?.NoCache);
                    Assert.True(url.Query is "" or "?fields=success,ip,country_code,region_code");
                } else Assert.Empty(url.Query);
                if (BeforeResponse != null) await BeforeResponse(url, token);
                if (url.AbsolutePath.EndsWith(".nuhtfx")) await Wait.WaitAsync(token);
                var bytes = Override(url) ?? Files[url.Segments[^1]];
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
        }

        HotfixCatalog Catalog(params HotfixPatch[] patches) => new(1, 1, now.AddMinutes(-1), now.AddDays(2), patches);
        HotfixPlan Select(HotfixCatalog catalog, bool beta = true, bool features = true) =>
            HotfixPlan.Select(catalog, Version, Rid, Device, features, beta, now);

        byte[] Publish(HotfixCatalog catalog) {
            var entries = catalog.Patches.Select(p => {
                var (entry, bytes) = HotfixManifest.BuildBundle(p);
                mock.Files[p.Id + ".nuhtfx"] = bytes;
                return entry;
            }).ToArray();
            var payload = JsonSerializer.SerializeToUtf8Bytes(catalog with { Patches = entries }, HotfixManifest.Json);
            var signature = Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256));
            return mock.Files["manifest.json"] = Encoding.UTF8.GetBytes("{\"catalog\":" + Encoding.UTF8.GetString(payload) +
                ",\"signature\":\"" + signature + "\"}");
        }
        Task<HotfixSnapshot> Refresh(HotfixSnapshot? previous = null) => store.RefreshAsync(previous, All, Device, now, progress, Token);

        [Fact]
        public void StablePrivateDeviceCodeAndDenyTakesPrecedence() {
            var code = HotfixDevice.FormatCode("  Device-1  ");
            Assert.Equal(code, HotfixDevice.FormatCode("device-1"));
            Assert.NotEqual(code, HotfixDevice.FormatCode("device-2"));
            Assert.Equal(HotfixAudience.Target(code), HotfixAudience.Target(code.Replace("-", "").ToLowerInvariant()));
            var allow = new HotfixAudience([Device.Target]);
            var deny = new HotfixAudience([Device.Target], [Device.Target]);
            var mine = Catalog(Fix with { Devices = allow });
            Assert.Single(Select(mine).Active);
            Assert.Empty(Select(mine with { Devices = deny }).Active);
            Assert.Empty(Select(Catalog(Fix with { Devices = deny }) with { Devices = allow }).Active);
            Assert.Empty(Select(Catalog(Fix with { Devices = new HotfixAudience([]) })).Active);
            Assert.Empty(Select(Catalog(Fix with { Devices = new HotfixAudience([HotfixAudience.Target(code)]) })).Active);
        }

        [Fact]
        public void RolloutIntersectsSystemLanguageNetworksAndStablePercentage() {
            var rule = new HotfixRollout(["windows"], ["zh", "fr-FR"], ["8.8.0.0/16"]);
            Assert.True(rule.Matches(Device, Fix.Id));
            var ipv6 = Device with { Location = new(IPAddress.Parse("2606:4700:4700::1111"), "US", "US-CA") };
            Assert.True((rule with { Networks = ["2606:4700::/32"] }).Matches(ipv6, Fix.Id));
            Assert.False((rule with { Networks = ["1.1.1.0/24"] }).Matches(Device, Fix.Id));
            Assert.True((rule with { Countries = ["CN", "us"], Regions = ["us-ca"] }).Matches(Device, Fix.Id));
            Assert.False((rule with { Countries = ["CN"] }).Matches(Device, Fix.Id));
            Assert.False((rule with { Regions = ["US-NY"] }).Matches(Device, Fix.Id));
            Assert.False((rule with { Systems = ["macos"] }).Matches(Device, Fix.Id));
            Assert.False((rule with { Languages = ["zh-TW"] }).Matches(Device, Fix.Id));
            Assert.False((rule with { Percent = 0 }).Matches(Device, Fix.Id));
            Assert.False(rule.Matches(Device with { Location = null }, Fix.Id));
            var group = rule with { Group = "stage", Percent = 10 };
            int selected = 0;
            for (int i = 0; i < 1000; i++) {
                var device = Device with { DeviceCode = HotfixDevice.FormatCode(i.ToString()) };
                Assert.Equal(group.Matches(device, Fix.Id), group.Matches(device, Beta.Id));
                if (!group.Matches(device, Fix.Id)) continue;
                selected++;
                Assert.True((group with { Percent = 20 }).Matches(device, Fix.Id));
            }
            Assert.InRange(selected, 60, 140);
            Assert.Throws<InvalidDataException>(() => (rule with { Percent = 101 }).Validate());
            Assert.Throws<InvalidDataException>(() => (rule with { Networks = ["192.168.0.1/66"] }).Validate());
        }

        [Fact]
        public async Task MobileRulesCoexistWithDesktopWithoutRequestingTheirBundlesOrLocation() {
            var mobile = Feature with { Rid = "any", Rollout = new(Systems: ["android", "ios"], Countries: ["US"]) };
            var android = mobile with { Id = "Hotfix-arm64", Rid = "android-arm64", Rollout = new(Systems: ["android"]) };
            var desktop = Fix with { Rollout = new(Systems: ["windows", "macos", "linux"]) };
            var signed = source.Verify(Publish(Catalog(mobile, android, desktop)));
            HotfixPatch[] Preview(string system, string rid) => HotfixPlan.Select(signed.Catalog, Version, rid,
                Device with { System = system }, true, true, now, preview: true).Active;
            Assert.Equal(new[] { mobile.Id, android.Id }, Preview("android", "android-arm64").Select(p => p.Id));
            Assert.Equal(mobile.Id, Assert.Single(Preview("android", "android-x64")).Id);
            Assert.Equal(mobile.Id, Assert.Single(Preview("ios", "ios-arm64")).Id);
            Assert.Equal(desktop.Id, Assert.Single(Preview("windows", Rid)).Id);
            var cached = await Refresh();
            Assert.Equal(desktop.Id, Assert.Single(cached.Files).Key);
            Assert.DoesNotContain(mock.Requests, url => url.Host is "api.ip.sb" or "ipwho.is" ||
                url.AbsolutePath.Contains(mobile.Id) || url.AbsolutePath.Contains(android.Id));
            Assert.Throws<InvalidDataException>(() => new HotfixRollout(Systems: ["andriod"]).Validate());
        }

        [Fact]
        public void PublisherRequiresAMobileAudienceForMobileOnlyActions() {
            var fix = Fix with { Action = "mobile-https-links" };
            foreach (string rid in new[] { "android-arm64", "android-x64", "ios-arm64", "iossimulator-x64" }) {
                var (entry, bytes) = HotfixManifest.BuildBundle(fix with { Rid = rid });
                Assert.Equal(fix.Action, HotfixManifest.ReadBundle(entry, bytes).Action);
                Assert.Empty(Select(Catalog(entry)).Active);
            }
            var mobile = fix with { Rollout = new(Systems: ["android", "ios"]) };
            var (restricted, patch) = HotfixManifest.BuildBundle(mobile);
            Assert.Equal(mobile.Action, HotfixManifest.ReadBundle(restricted, patch).Action);
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(fix));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(mobile with { Kind = "feature" }));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(mobile with { Rid = Rid }));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(Fix with { Rid = "android-x64" }));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(Beta with { Rollout = new(Systems: ["ios"]) }));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(mobile with { Rid = "ios-arm64", Rollout = new(Systems: ["android"]) }));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.ReadBundle(restricted with { Rollout = new(Systems: ["windows", "ios"]) }, patch));
        }

        [Fact]
        public void TenMinuteIntervalSurvivesRestartMidnightAndFailure() {
            var start = new DateTimeOffset(DateTime.Today.AddHours(23).AddMinutes(55));
            var snapshot = new HotfixSnapshot(source.Verify(Publish(Catalog() with {
                PublishedAt = start, ExpiresAt = start.AddDays(1) })), [], start, false);
            Assert.False(snapshot.Due(start.AddMinutes(10).AddTicks(-1)));
            Assert.True(snapshot.Due(start.AddMinutes(10)));
            Assert.True(snapshot.Due(start.AddSeconds(-10)));
            Assert.False((snapshot with { Incomplete = true }).Due(start.AddMinutes(9)));
            Assert.True((snapshot with { Incomplete = true }).Due(start.AddMinutes(10)));
            Assert.Equal(TimeSpan.FromMinutes(1), HotfixService.NextDelay(snapshot, default, start.AddMinutes(9)));
            Assert.Equal(TimeSpan.FromSeconds(598), HotfixService.NextDelay(snapshot, default, start.AddSeconds(2)));
            Assert.Equal(TimeSpan.FromSeconds(595), HotfixService.NextDelay(null, start + HotfixSnapshot.ScanInterval, start.AddSeconds(5)));
        }

        [Theory]
        [InlineData("192.168.4.1")]
        [InlineData("10.0.0.1")]
        [InlineData("127.0.0.1")]
        [InlineData("172.18.0.4")]
        [InlineData("100.64.1.6")]
        [InlineData("198.18.0.2")]
        [InlineData("::ffff:10.0.0.2")]
        [InlineData("::1")]
        [InlineData("fe80::2")]
        [InlineData("fc00::1")]
        [InlineData("2001:db8::2")]
        [InlineData("not-an-address")]
        public void NeverUsesPrivateOrSyntheticAddressForRegion(string address) {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { ip = address, country_code = "CN", region_code = "GD" });
            Assert.Null(HotfixSource.ParseLocation(body));
        }

        [Fact]
        public async Task OnlyOtherwiseEligibleSignedRulesQueryAnExitAndNeverUseTheLan() {
            var rule = new HotfixRollout(Countries: ["CN"], Regions: ["CN-GD"]);
            Assert.Throws<InvalidDataException>(() => (rule with { Networks = ["192.168.0.0/16"] }).Validate());
            Assert.Throws<InvalidDataException>(() => (rule with { Regions = ["GD"] }).Validate());
            Assert.Throws<InvalidDataException>(() => (rule with { Countries = ["China"] }).Validate());
            Publish(Catalog(Fix, Feature with { Rollout = rule with { Percent = 0 } }, Beta with { Rollout = rule }));
            var first = await Refresh();
            Assert.DoesNotContain(mock.Requests, url => url.Host is "api.ip.sb" or "ipwho.is");
            Assert.Single(first.Files);
            Publish(Catalog(Fix, Feature with { Rollout = rule, Devices = new(Deny: [Device.Target]) }) with { Revision = 2 });
            await Refresh(first);
            Assert.DoesNotContain(mock.Requests, url => url.Host is "api.ip.sb" or "ipwho.is");
        }

        [Fact]
        public async Task PublicExitCanMoveAcrossRegionsBetweenScansAndIsNeverPersisted() {
            var rule = new HotfixRollout(Networks: ["223.5.5.0/24"], Countries: ["CN"], Regions: ["CN-GD"]);
            Publish(Catalog(Fix, Feature with { Rollout = rule }, Beta));
            byte[] response = """{"ip":"1.1.1.1","country_code":"AU","region_code":"NSW"}"""u8.ToArray();
            mock.Override = url => url.Host is "api.ip.sb" or "ipwho.is" ? response : null;
            var first = await Refresh();
            Assert.Single(first.Files);
            Assert.Single(store.Apply(first, All, Device, now).Active);
            mock.Requests.Clear();
            response = """{"ip":"223.5.5.5","country_code":"cn","region_code":"gd"}"""u8.ToArray();
            var moved = await store.RefreshAsync(first, All, Device, now.AddMinutes(1), progress, Token, refreshIndex: false);
            Assert.DoesNotContain(mock.Requests, u => u.AbsolutePath.EndsWith("manifest.json"));
            Assert.Equal(first.CheckedAt, moved.CheckedAt);
            Assert.Equal(3, store.Apply(moved, All, Device, now).Active.Length);
            Assert.Null(store.Load()!.Location);
            Assert.DoesNotContain("223.5.5.5", await File.ReadAllTextAsync(Path.Combine(folder.FullName, "snapshot.json"), Token));
            Assert.Single(store.Apply(store.Load(), All, Device, now).Active);
            response = """{"ip":"223.5.5.7","country_code":"CN","region_code":"CN-ZJ"}"""u8.ToArray();
            var another = await Refresh(moved);
            Assert.Single(store.Apply(another, All, Device, now).Active);
            response = "<html>offline</html>"u8.ToArray();
            var offline = await Refresh(moved);
            Assert.Null(offline.Location);
            Assert.Single(store.Apply(offline, All, Device, now).Active);
            Assert.Contains(mock.Requests, u => u.Host == "ipwho.is");
        }

        [Fact]
        public async Task LookupUsesOneProvidersObservationAndFallsBackOnBadData() {
            mock.Override = url => url.Host == "api.ip.sb"
                ? """{"ip":"223.5.5.5","country_code":"CN"}"""u8.ToArray()
                : """{"success":true,"ip":"::ffff:8.8.8.8","country_code":"US","region_code":"CA"}"""u8.ToArray();
            Assert.Equal(Device.Location, await source.LocateAsync(true, true, Token));
            mock.Override = _ => """{"success":false,"ip":"8.8.8.8","country_code":"US"}"""u8.ToArray();
            Assert.Null(await source.LocateAsync(true, false, Token));
            mock.Override = _ => new byte[17000];
            Assert.Null(await source.LocateAsync(true, false, Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.LocateAsync(true, false, new CancellationToken(true)));
        }

        [Fact]
        public void PreviewRequiresConsentVersionAndAnActiveDependencyNotJustAnIndexEntry() {
            var catalog = Catalog(Beta, Feature, Fix);
            Assert.Equal(3, Select(catalog).Active.Length);
            Assert.False(Select(catalog, beta: false).Has("compact-title"));
            var optedOut = Select(catalog, features: false);
            Assert.Equal(Fix.Id, Assert.Single(optedOut.Active).Id);
            Assert.Equal(Feature.Id, Assert.Single(Assert.Single(optedOut.Blocked).Missing));
            var newer = Select(Catalog(Beta with { MinVersion = "26.1.0" }, Feature));
            Assert.True(Assert.Single(newer.Blocked).NeedsVersion);
            Assert.False(newer.Has("compact-title"));
            Assert.Empty(Select(Catalog(Beta, Feature with { Requires = [Beta.Id] })).Active);
            Assert.Empty(Select(Catalog(Feature with { Rid = "linux-x64" }, Fix with { From = "26.1.0" })).Active);
            Assert.Empty(Select(catalog with { ExpiresAt = now }).Active);
            var unloaded = source.Verify(Publish(catalog)).Catalog;
            Assert.Empty(Select(unloaded).Active);
            Assert.Equal(Feature.Id, Assert.Single(Assert.Single(Select(unloaded).Blocked).Missing));
        }

        [Fact]
        public void RejectsUnsafeBundlesInvalidPoliciesAndUntrustedSignatures() {
            var signed = Publish(Catalog(Fix));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.Verify(signed, HotfixManifest.PublicKey));
            var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(signed).Replace("Hotfix-00001", "Hotfix-00009"));
            Assert.Throws<InvalidDataException>(() => source.Verify(tampered));
            Assert.Throws<InvalidDataException>(() => source.Verify(Publish(Catalog(Beta with { MinVersion = null, Requires = null }))));
            Assert.Throws<InvalidDataException>(() => source.Verify(Publish(Catalog(Fix, Fix))));
            Assert.Throws<InvalidDataException>(() => source.Verify(Publish(Catalog(Fix with { Devices = new([Device.DeviceCode]) }))));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(Fix with { Id = "Hotfix-../evil" }));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(Fix with { Action = "script" }));
            var (entry, bytes) = HotfixManifest.BuildBundle(Fix);
            Assert.Throws<InvalidDataException>(() => HotfixManifest.ReadBundle(entry with { Id = Beta.Id }, bytes));
            bytes[^1] ^= 1;
            Assert.Throws<InvalidDataException>(() => HotfixManifest.ReadBundle(entry, bytes));
        }

        [Fact]
        public async Task NewestSignedMirrorWinsAndCorruptPayloadFallsBackWithoutInstallingTwice() {
            var stale = Publish(Catalog());
            var current = Publish(Catalog(Beta, Feature, Fix) with { Revision = 2 });
            mock.Override = url => url.Host switch {
                "raw.githubusercontent.com" => stale,
                "cdn.jsdelivr.net" when url.AbsolutePath.EndsWith(".json") => current,
                "cdn.jsdelivr.net" => "not signed"u8.ToArray(),
                "gh-proxy.com" => new byte[HotfixManifest.MaxBytes + 1],
                _ => null,
            };
            var snapshot = await Refresh();
            Assert.Equal(2, snapshot.Catalog.Revision);
            Assert.Equal(3, store.Apply(store.Load(), All, Device, now).Active.Length);
            Assert.Equal(5, mock.Requests.Count(x => x.AbsolutePath.EndsWith("manifest.json")));
            Assert.Contains(mock.Requests, u => u.AbsolutePath.EndsWith("/Hotfix-00002/Hotfix-00002.nuhtfx"));
            Assert.Contains((0, 3), progress.Reports);
            Assert.Contains((3, 3), progress.Reports);
            Assert.False(snapshot.Due(now));
            Assert.True(snapshot.Due(now.AddDays(1)));
            mock.Requests.Clear();
            await Refresh(snapshot);
            Assert.DoesNotContain(mock.Requests, u => u.AbsolutePath.EndsWith("nuhtfx"));
            mock.Override = _ => stale;
            await Assert.ThrowsAsync<IOException>(() => Refresh(snapshot));
            var cached = store.Load()!;
            Assert.Equal(2, cached.Catalog.Revision);
            Assert.Equal(Fix.Id, Assert.Single(store.Apply(cached, FixesOnly, Device, now).Active).Id);
            Assert.Empty(store.Apply(snapshot, All, Device, now.AddDays(4)).Active);
        }

        [Fact]
        public async Task EquallyCurrentMirrorsMustAgreeOnSignedContentNotEnvelopeFormatting() {
            var original = Publish(Catalog(Fix));
            byte[] spaced = [.. original, (byte)'\n'];
            var snapshot = await Refresh();
            mock.Override = uri => uri.Host == "cdn.jsdelivr.net" ? spaced : null;
            await source.LatestAsync(0, now, Token);
            mock.Override = _ => spaced;
            await Refresh(snapshot);
            Publish(Catalog(Feature));
            mock.Override = uri => uri.Host == "cdn.jsdelivr.net" ? original : null;
            await Assert.ThrowsAsync<InvalidDataException>(() => source.LatestAsync(0, now, Token));
        }

        [Fact]
        public async Task FastestCurrentIndexLeadsAndAStalledBundleYieldsToItsVerifiedPeer() {
            var stale = Publish(Catalog());
            Publish(Catalog(Fix) with { Revision = 2 });
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mock.Override = uri => uri.Host is "raw.githubusercontent.com" or "cdn.jsdelivr.net" ? null : stale;
            mock.BeforeResponse = (uri, token) => uri.Host == "raw.githubusercontent.com"
                ? hold.Task.WaitAsync(token) : Task.CompletedTask;
            var checking = source.LatestAsync(0, now, Token);
            hold.SetResult();
            var signed = await checking;
            var entry = Assert.Single(signed.Catalog.Patches);
            mock.Requests.Clear();
            var peerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            mock.BeforeResponse = async (uri, token) => {
                if (uri.Host != "cdn.jsdelivr.net") return;
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { peerStarted.TrySetResult(mock.Requests.Any(r => r.Host == "raw.githubusercontent.com")); }
            };
            var bytes = await source.BundleAsync(entry, signed.Source, Token);
            Assert.True(await peerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), Token));
            Assert.Equal(2, mock.Requests.Count);
            Assert.Equal(Fix.Action, HotfixManifest.ReadBundle(entry, bytes).Action);
            mock.Requests.Clear();
            await source.BundleAsync(entry, signed.Source, Token);
            Assert.Equal("raw.githubusercontent.com", Assert.Single(mock.Requests).Host);
        }

        [Fact]
        public async Task BlacklistRevokesActivePatchesAndBrokenDependenciesDoNotEnrollBeta() {
            Publish(Catalog(Fix, Feature, Beta));
            mock.Override = uri => uri.AbsolutePath.EndsWith(Feature.Id + ".nuhtfx") ? "fault"u8.ToArray() : null;
            var partial = await Refresh();
            Assert.True(partial.Incomplete);
            var plan = store.Apply(partial, All, Device, now);
            Assert.Single(plan.Active);
            Assert.Contains(Feature.Id, Assert.Single(plan.Blocked).Missing);
            mock.Override = _ => null;
            var repaired = await Refresh(partial);
            Assert.False(repaired.Incomplete);
            Assert.Equal(3, store.Apply(repaired, All, Device, now).Active.Length);
            Publish(Catalog(Fix, Feature, Beta) with { Revision = 3, Devices = new(Deny: [Device.Target]) });
            var withdrawn = await Refresh(repaired);
            Assert.Empty(store.Apply(withdrawn, All, Device, now).Active);
            Publish(Catalog() with { Revision = 4 });
            Assert.Empty((await Refresh(withdrawn)).Files);
        }

        [Fact]
        public async Task OptOutPreventsTransfersAndCancellationPreservesLastVerifiedSnapshot() {
            Publish(Catalog(Fix, Feature, Beta));
            var first = await store.RefreshAsync(null, FixesOnly, Device, now, progress, Token);
            Assert.Single(first.Files);
            Assert.DoesNotContain(mock.Requests, u => u.AbsolutePath.Contains(Feature.Id) || u.AbsolutePath.Contains(Beta.Id));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RefreshAsync(first, All, Device, now, progress, cancelled.Token));
            Assert.Single(store.Load()!.Files);
            Assert.Empty(Directory.GetFiles(folder.FullName, "*.tmp"));
            http.DefaultRequestHeaders.Authorization = new("Bearer", "test-only");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Refresh(first));
        }

        static readonly HotfixPatch Thanks = new("Hotfix-00004", "感谢吾生紫砂金主", "feature", "any", "any",
            "sponsor-thanks", MinVersion: "26.1.0-canary.5.aurora.5.ltsc.1", Rollout: new(Percent: 100));

        [Fact]
        public async Task SilentThanksSkipsOriginalLtscAndDisabledFeatures() {
            Publish(Catalog(Thanks));
            var original = new HotfixStore(source, folder.FullName, "26.1.0-canary.5.aurora.5.ltsc", Rid);
            var snapshot = await original.RefreshAsync(null, All, Device, now, progress, Token);
            Assert.Empty(snapshot.Files);
            Assert.False(snapshot.Incomplete);
            var updated = new HotfixStore(source, folder.FullName, Thanks.MinVersion!, Rid);
            var disabled = await updated.RefreshAsync(snapshot, All with { Features = false }, Device, now, progress, Token);
            Assert.Empty(disabled.Files);
            Assert.DoesNotContain(mock.Requests, uri => uri.AbsolutePath.EndsWith(".nuhtfx"));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(Thanks with { Kind = "fix" }));
            Assert.Throws<InvalidDataException>(() => HotfixManifest.BuildBundle(Thanks with { Kind = "beta" }));
            var received = await updated.RefreshAsync(disabled, All, Device, now, progress, Token);
            var plan = updated.Apply(received, All, Device, now);
            Assert.True(plan.Has("sponsor-thanks"));
            Assert.Null(plan.Package);
            Assert.Empty(updated.Apply(received, All with { Features = false }, Device, now).Active);
        }

        static void Wait(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(() => {
            HeadlessUi.Flush();
            return condition();
        }, TimeSpan.FromSeconds(8)));

        [Fact]
        public void LegacyOptOutCannotBlockFixesEvenWhenTheGuideIsSkipped() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var before = Preferences.Default;
            bool previousCheck = UpdaterDialog.CheckForUpdateEnabled;
            Preferences.Default = JsonConvert.DeserializeObject<Preferences.SerializablePreferences>("""
                { "HotfixesEnabled": false, "CheckForUpdatesOnStartup": false,
                  "HotfixFeatures": false, "HotfixBeta": false, "ThemeHubCatalogUrl": "about:blank" }
                """)!;
            Publish(Catalog(Fix, Feature, Beta with { Requires = null }));
            var service = new HotfixService(store, () => Device);
            var host = new MainWindow(service);
            try {
                UpdaterDialog.CheckForUpdateEnabled = true;
                host.Show();
                var blocker = new Window();
                blocker.Show(host);
                host.ShowStartupNotices();
                Wait(() => service.Revision == 1 && !service.Busy);
                Assert.Equal(Fix.Id, Assert.Single(service.Plan.Active).Id);
                Assert.Equal(Fix.Id, Assert.Single(store.Load()!.Files).Key);
                Assert.False(Preferences.Default.CheckForUpdatesOnStartup);
                Assert.DoesNotContain("HotfixesEnabled", JsonConvert.SerializeObject(Preferences.Default));
            } finally {
                host.Close();
                UpdaterDialog.CheckForUpdateEnabled = previousCheck;
                Preferences.Default = before;
                Preferences.Save();
            }
        });

        [Fact]
        public void SilentThanksWaitsForExistingDialogAndSurvivesRescanAndRestart() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var before = Preferences.Default;
            bool previousCheck = UpdaterDialog.CheckForUpdateEnabled;
            Preferences.Default = new Preferences.SerializablePreferences {
                CheckForUpdatesOnStartup = false, ThemeHubCatalogUrl = "about:blank", HotfixFeatures = true,
                WelcomeGuideCompleted = true, CanaryV5NoticeShown = true, ReduceAnimations = true,
            };
            HotfixService Service() => new(new HotfixStore(source, folder.FullName, Thanks.MinVersion!, Rid), () => Device);
            Publish(Catalog(Thanks));
            var service = Service();
            var host = new MainWindow(service);
            HeadlessUi.Errors.Clear();
            try {
                UpdaterDialog.CheckForUpdateEnabled = true;
                host.Show();
                var blocker = new Window();
                blocker.Show(host);
                Wait(() => service.Plan.Has("sponsor-thanks") && !service.Busy);
                Assert.False(Preferences.Default.SponsorThanksShown);
                Assert.Empty(host.OwnedWindows.OfType<SponsorThanksDialog>());
                blocker.Close();
                Wait(() => Preferences.Default.SponsorThanksShown);
                var dialog = Assert.Single(host.OwnedWindows.OfType<SponsorThanksDialog>());
                var image = dialog.FindControl<Image>("Portrait")!;
                Assert.Equal(640, image.Source!.Size.Width);
                Assert.Equal(640, image.Source.Size.Height);
                Assert.Equal("感谢吾生紫砂金主", dialog.FindControl<TextBlock>("Headline")!.Text);
                Assert.Equal("没有你不会有软件的今天", dialog.FindControl<TextBlock>("Message")!.Text);
                Assert.Equal("感谢金主爸爸为软件开发提供资金支持", dialog.FindControl<TextBlock>("Support")!.Text);
                var button = dialog.FindControl<Button>("ThanksButton")!;
                Assert.Equal("卧槽牛逼", Assert.IsType<TextBlock>(button.Content).Text);
                Assert.True(button.IsDefault && button.IsCancel);
                HeadlessUi.SaveScreenshot(dialog, "Sponsor-Thanks");
                dialog.FitToScreen(620, 490);
                HeadlessUi.Flush();
                Assert.True(button.IsEffectivelyVisible && button.Bounds.Bottom <= dialog.ClientSize.Height);
                HeadlessUi.SaveScreenshot(dialog, "Sponsor-Thanks-Compact");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Wait(() => !dialog.IsVisible);
                var rescan = service.SyncAsync(true);
                Wait(() => rescan.IsCompletedSuccessfully);
                Assert.Empty(host.OwnedWindows.OfType<SponsorThanksDialog>());
                host.Close();
                Preferences.Load();
                Assert.True(Preferences.Default.SponsorThanksShown);
                var restart = Service();
                host = new MainWindow(restart);
                host.Show();
                Wait(() => restart.Plan.Has("sponsor-thanks") && !restart.Busy);
                Assert.Empty(host.OwnedWindows.OfType<SponsorThanksDialog>());
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally {
                host.Close();
                UpdaterDialog.CheckForUpdateEnabled = previousCheck;
                Preferences.Default = before;
                Preferences.Save();
            }
        });

        [Fact]
        public void FirstRunScansAfterGuideAndShowsProgressWithoutNetworkOrRealDeviceData() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var before = Preferences.Default;
            bool previousCheck = UpdaterDialog.CheckForUpdateEnabled;
            Preferences.Default = new Preferences.SerializablePreferences {
                CheckForUpdatesOnStartup = false, ThemeHubCatalogUrl = "about:blank", ReduceAnimations = true,
                HotfixFeatures = true, HotfixBeta = true,
            };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mock.Wait = ready.Task;
            Publish(Catalog(Fix, Feature, Beta));
            var service = new HotfixService(store, () => Device);
            var host = new MainWindow(service) { Width = 1100, Height = 700 };
            HeadlessUi.Errors.Clear();
            try {
                UpdaterDialog.CheckForUpdateEnabled = true;
                host.Show();
                host.ShowFirstRunGuide();
                Wait(() => host.OwnedWindows.OfType<WelcomeGuide>().Any());
                var guide = Assert.Single(host.OwnedWindows.OfType<WelcomeGuide>());
                var skip = guide.FindControl<Button>("SkipButton")!;
                for (int i = 0; i < 4; i++) {
                    Assert.Empty(mock.Requests);
                    skip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    HeadlessUi.Flush();
                }
                Wait(() => host.OwnedWindows.OfType<HotfixSyncDialog>().Any());
                var progressDialog = Assert.Single(host.OwnedWindows.OfType<HotfixSyncDialog>());
                Assert.Equal(3, progressDialog.FindControl<ProgressBar>("Transfer")!.Maximum);
                HeadlessUi.SaveScreenshot(progressDialog, "Hotfix-Sync");
                progressDialog.Close();
                ready.SetResult();
                Wait(() => service.Plan.Active.Length == 3 && !service.Busy);
                var home = host.FindControl<ProjectHome>("ProjectHomeView")!;
                Assert.True(home.FindControl<TextBox>("RecentSearch")!.IsVisible);
                var offer = new UpdateOffer(SemanticVersion.Parse("30.0.0"), null, null!, null, null);
                var dialog = new UpdaterDialog(offer, service);
                dialog.Show(host);
                HeadlessUi.Flush();
                HeadlessUi.SaveScreenshot(dialog, "Hotfix-Release");
                dialog.ShowHotfixes();
                HeadlessUi.Flush();
                Assert.Null(dialog.FindControl<CheckBox>("HotfixAutoCheck"));
                var features = dialog.FindControl<CheckBox>("FeaturesCheck")!;
                var beta = dialog.FindControl<CheckBox>("BetaCheck")!;
                Assert.True(features.Bounds.Width > 110 && beta.Bounds.Width > 110);
                Assert.Equal(Device.DeviceCode, dialog.ViewModel.DeviceCode);
                Assert.Contains(Feature.Title, dialog.ViewModel.HotfixDetails);
                HeadlessUi.SaveScreenshot(dialog, "Hotfix-Settings");
                Publish(Catalog(Fix, Feature, Beta) with { Revision = 2 });
                features.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                Wait(() => service.Revision == 2 && !service.Busy);
                Assert.False(home.FindControl<TextBox>("RecentSearch")!.IsVisible);
                Assert.True(beta.IsEffectivelyEnabled && beta.IsChecked == true);
                Assert.Equal(Fix.Id, Assert.Single(service.Plan.Active).Id);
                Assert.False(dialog.ViewModel.AutoCheck);
                Assert.True(dialog.FindControl<Button>("HotfixCheck")!.IsEffectivelyEnabled);
                Publish(Catalog(Fix) with { Revision = 3 });
                dialog.ViewModel.OnCheckHotfix();
                Wait(() => service.Revision == 3 && !service.Busy);
                dialog.Close();
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally {
                ready.TrySetResult();
                host.Close();
                UpdaterDialog.CheckForUpdateEnabled = previousCheck;
                Preferences.Default = before;
                Preferences.Save();
            }
        });
    }
}
