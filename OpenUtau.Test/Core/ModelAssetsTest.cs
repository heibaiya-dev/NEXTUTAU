using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace OpenUtau.Core {
    public sealed class ModelAssetsTest : IDisposable {
        readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("nextutau-models-");
        public void Dispose() => temp.Delete(true);

        [Fact]
        public void CatalogMatchesOriginalModelFilesAndNeverResolvesUnknownPaths() {
            foreach (var asset in ModelCatalog.All) {
                Assert.True(asset.Sha256.Length == 64 && asset.Sha256.All(char.IsAsciiHexDigit), asset.Id);
                Assert.StartsWith("https://", asset.Url);
                Assert.True(asset.Bytes > 0);
                Assert.DoesNotContain("..", asset.LocalPath);
                if (asset.IsPackage || asset.Id == ModelCatalog.Separation) continue;
                string path = Path.Combine(AppContext.BaseDirectory, "ModelFixtures", asset.Id);
                Assert.True(File.Exists(path), asset.Id);
                Assert.Equal(asset.Bytes, new FileInfo(path).Length);
                using var stream = File.OpenRead(path);
                Assert.True(Convert.ToHexString(SHA256.HashData(stream)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase), asset.Id);
            }
            Assert.Throws<ArgumentException>(() => ModelAssets.GetPath("../unrecognized.onnx"));
        }

        sealed class Response(Func<HttpRequestMessage, HttpContent> content) : HttpMessageHandler {
            public int Count;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                Interlocked.Increment(ref Count);
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content(request) });
            }
        }

        sealed class PausedStream(byte[] bytes, int stopAfter, bool timeout = false) : MemoryStream(bytes, writable: false) {
            public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int BytesRead { get; private set; }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) {
                if (BytesRead >= stopAfter) {
                    Waiting.TrySetResult();
                    if (timeout) throw new OperationCanceledException("Simulated read deadline");
                    await Task.Delay(Timeout.Infinite, token);
                }
                int read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, stopAfter - BytesRead)], token);
                BytesRead += read;
                return read;
            }
        }

        sealed class ProgressLog : List<double>, IProgress<double> {
            public void Report(double value) => Add(value);
        }

        static byte[] Fixture(ModelResource asset) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ModelFixtures", asset.Id));

        [Fact]
        public async Task RacesBodyBytesAndReusesOnlyTheVerifiedRouteForSmallModels() {
            var asset = ModelCatalog.Get("Analysis/Crepe/tiny.onnx");
            var small = ModelCatalog.Get(ModelCatalog.Mel);
            var bytes = Fixture(asset);
            using var slow = new PausedStream(bytes, 4096);
            var urls = new List<Uri>();
            using var client = new HttpClient(new Response(request => {
                urls.Add(request.RequestUri);
                if (urls.Count == 1) return new StreamContent(slow);
                return new ByteArrayContent(urls.Count == 2 ? bytes : Fixture(small));
            }));
            var store = new ModelStore(temp.FullName, client);
            var token = TestContext.Current.CancellationToken;
            var result = await store.EnsureAsync(asset, null, token);
            Assert.Equal(bytes, File.ReadAllBytes(result.Path));
            Assert.Equal(4096, slow.BytesRead);
            Assert.False(slow.CanRead);
            Assert.Equal(2, urls.Count);
            Assert.EndsWith("/" + asset.Url, urls[0].AbsoluteUri);
            Assert.Equal(asset.Url, urls[1].AbsoluteUri);
            Assert.True((await store.EnsureAsync(small, null, token)).Installed);
            Assert.Equal(small.Url, Assert.Single(urls.Skip(2)).AbsoluteUri);
        }

        [Theory]
        [InlineData(4096)]
        [InlineData(262144)]
        public async Task CancellationStopsTheRaceOrActiveDownloadWithoutRetrying(int stopAfter) {
            var asset = ModelCatalog.Get("Analysis/Crepe/tiny.onnx");
            var bytes = Fixture(asset);
            using var first = new PausedStream(bytes, stopAfter);
            using var other = new PausedStream(bytes, stopAfter);
            var handler = new Response(req => new StreamContent(req.RequestUri.AbsoluteUri == asset.Url ? other : first));
            using var client = new HttpClient(handler);
            var token = TestContext.Current.CancellationToken;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var task = new ModelStore(temp.FullName, client).EnsureAsync(asset, null, cancel.Token);
            await first.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (stopAfter == 4096) await other.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            int requests = handler.Count;
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2), token));
            Assert.Equal(requests, handler.Count);
            Assert.InRange(handler.Count, 1, 2);
            Assert.Empty(temp.GetFiles("*", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task SlowRouteCanFinishAfterOtherNodesFailWithoutRegressingProgress() {
            var asset = ModelCatalog.Get("Analysis/Crepe/tiny.onnx");
            var bytes = Fixture(asset);
            using var interrupted = new PausedStream(new byte[bytes.Length], 512 * 1024, timeout: true);
            string firstHost = null;
            int attempts = 0;
            using var client = new HttpClient(new Response(request => {
                firstHost ??= request.RequestUri.Host;
                if (request.RequestUri.Host != firstHost) return new ByteArrayContent([0]);
                if (++attempts == 1) return new StreamContent(interrupted);
                return new ByteArrayContent(bytes);
            }));
            var progress = new ProgressLog();
            var store = new ModelStore(temp.FullName, client);
            var result = await store.EnsureAsync(asset, progress, TestContext.Current.CancellationToken);
            Assert.Equal(2, attempts);
            Assert.Equal(bytes, File.ReadAllBytes(result.Path));
            Assert.Equal(progress.Order().Distinct().ToArray(), progress.ToArray());
            Assert.Equal(.97, progress[^2]);
            Assert.Equal(1, progress[^1]);
            Assert.Single(temp.GetFiles("*", SearchOption.AllDirectories));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(1)]
        public async Task RejectsWrongActualLengthEvenWithMatchingHeaderAndDigest(int extraBytes) {
            var asset = ModelCatalog.Get(ModelCatalog.Mel);
            byte[] data = new byte[asset.Bytes + extraBytes];
            asset = asset with { Sha256 = Convert.ToHexString(SHA256.HashData(data)) };
            using var client = new HttpClient(new Response(_ => {
                var content = new ByteArrayContent(data);
                content.Headers.ContentLength = asset.Bytes;
                return content;
            }));
            var store = new ModelStore(temp.FullName, client);
            await Assert.ThrowsAsync<IOException>(() => store.EnsureAsync(asset, null, TestContext.Current.CancellationToken));
            Assert.Empty(temp.GetFiles("*", SearchOption.AllDirectories));
            Assert.False(store.TryFind(asset, out _));
        }

        [Fact]
        public async Task VerifiesBeforePublishingAndSkipsConcurrentAndExistingResources() {
            var asset = ModelCatalog.Get(ModelCatalog.Mel);
            byte[] bytes = Fixture(asset);
            bool corrupt = true;
            var handler = new Response(_ => new ByteArrayContent(corrupt ? new byte[bytes.Length] : bytes));
            using var client = new HttpClient(handler);
            var store = new ModelStore(temp.FullName, client);
            var token = TestContext.Current.CancellationToken;
            await Assert.ThrowsAsync<IOException>(() => store.EnsureAsync(asset, null, token));
            Assert.Empty(temp.GetFiles("*", SearchOption.AllDirectories));
            int count = handler.Count;
            corrupt = false;
            var requests = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => store.EnsureAsync(asset, null, token)));
            Assert.Single(requests, item => item.Installed);
            Assert.Equal(count + 1, handler.Count);
            Assert.True(store.TryFind(asset, out var path));
            Assert.Equal(bytes, File.ReadAllBytes(path));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.EnsureAsync(asset, null, cancelled.Token));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }

        [Fact]
        public void DeferredPolishComponentKeepsTheProjectIdAndLoadsAfterVerification() {
            var wrapper = new DiffSinger.DiffSingerPolishPhonemizer();
            var implementation = System.Reflection.Assembly.Load(ModelAssets.ReadBytes(ModelCatalog.Polish))
                .GetType(wrapper.Id, throwOnError: true);
            var instance = Assert.IsAssignableFrom<OpenUtau.Api.Phonemizer>(Activator.CreateInstance(implementation));
            Assert.Equal(wrapper.Id, instance.Id);
        }

        [Fact]
        public async Task RealPublishedPackagesInstallWhenProvided() {
            string root = Environment.GetEnvironmentVariable("NEXTUTAU_TEST_MODEL_PACKAGES");
            if (string.IsNullOrWhiteSpace(root)) { Assert.Skip("Supply NEXTUTAU_TEST_MODEL_PACKAGES for the full package sample set."); return; }
            string[] names = ["pkg0.oudep", "pkg1.oudep", "pkg2.oudep", "pkg3.oudep", "some.oudep", "rhythm.oudep", ModelCatalog.MdxFile];
            string[] ids = ["game", "rmvpe", Analysis.Hnsep.PackageId, Classic.Hifisampler.HifiVocoder.PackageId, "some", ModelCatalog.Rhythmizer, ModelCatalog.Separation];
            foreach (var (id, name) in ids.Zip(names)) {
                var asset = ModelCatalog.Get(id);
                var handler = new Response(_ => new StreamContent(File.OpenRead(Path.Combine(root, name))));
                using var client = new HttpClient(handler);
                var store = new ModelStore(temp.FullName, client);
                var result = await store.EnsureAsync(asset, null, TestContext.Current.CancellationToken);
                Assert.True(result.Installed);
                Assert.True(store.TryFind(asset, out _), id);
                Assert.InRange(handler.Count, 1, 2);
            }
        }
    }
}
