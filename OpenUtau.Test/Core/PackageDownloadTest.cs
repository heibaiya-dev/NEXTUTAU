using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using Xunit;

namespace OpenUtau.Test.Core {
    public class PackageDownloadTest {
        [Fact]
        public async Task IdleReadsTimeOut() {
            using var source = new IdleStream();
            using var output = new MemoryStream();
            await Assert.ThrowsAsync<TimeoutException>(() => PackageManager.CopyPackageAsync(source, output, null,
                null, TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task UserCancellationIsNotAnIdleTimeout() {
            using var source = new IdleStream();
            using var output = new MemoryStream();
            using var cancel = new CancellationTokenSource();
            var download = PackageManager.CopyPackageAsync(source, output, null, null, TimeSpan.FromSeconds(10), cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        }

        [Fact]
        public async Task ProgressIsCoalescedAndFinishesAfterEof() {
            var data = new byte[200_000];
            using var source = new MemoryStream(data);
            using var output = new MemoryStream();
            var progress = new ProgressLog();
            await PackageManager.CopyPackageAsync(source, output, data.Length, progress, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            Assert.Equal(data.Length, output.Length);
            Assert.Equal(new[] { 0, 40, 81, 99, 100 }, progress.Values);
        }

        sealed class IdleStream : MemoryStream {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }

        sealed class ProgressLog : IProgress<int> {
            public List<int> Values { get; } = new();
            public void Report(int value) => Values.Add(value);
        }
    }
}
