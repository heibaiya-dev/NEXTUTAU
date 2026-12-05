using System;
using System.Threading;
using OpenUtau.Core.Render;
using Xunit;

namespace OpenUtau.Test.Core.Render {
    public class RenderCancellationTest {
        [Fact]
        public void ReplacingARenderCancelsButLeavesItsSourceAliveUntilTheWorkerExits() {
            RenderCancellation? slot = null;
            using var old = RenderCancellation.Replace(ref slot);
            using var next = RenderCancellation.Replace(ref slot);
            Assert.True(old.Source.Token.IsCancellationRequested);
            Assert.False(next.Source.Token.IsCancellationRequested);
            old.Dispose();
            Assert.Throws<ObjectDisposedException>(() => _ = old.Source.Token);
            old.Cancel();
            Assert.Same(next, slot);
        }

        [Fact]
        public void FinishingDuringCancellationDefersDisposalUntilCallbacksReturn() {
            using var render = new RenderCancellation();
            using var registration = render.Source.Token.Register(() => {
                render.Dispose();
                Assert.True(render.Source.Token.IsCancellationRequested);
            });
            render.Cancel();
            Assert.Throws<ObjectDisposedException>(() => _ = render.Source.Token);
            render.Cancel();
        }
    }
}
