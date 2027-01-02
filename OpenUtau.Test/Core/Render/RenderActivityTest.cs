using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core.Render {
    public class RenderActivityTest {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        [Fact]
        public void NewAndLegacyInstallsStartEnabledButAnExplicitOptOutSurvives() {
            Assert.True(new Preferences.SerializablePreferences().PreRender);
            var prefs = JsonConvert.DeserializeObject<Preferences.SerializablePreferences>("{\"PreRender\":false}")!;
            Assert.True(prefs.PreRender);
            prefs.PreRender = false;
            var saved = JsonConvert.SerializeObject(prefs);
            Assert.False(JsonConvert.DeserializeObject<Preferences.SerializablePreferences>(saved)!.PreRender);
        }

        [Theory]
        [InlineData(false, 2)]
        [InlineData(false, 3)]
        [InlineData(true, 2)]
        [InlineData(true, 3)]
        public void DiffSingerUsesFullPipelineAfterThirtySecondsWithOrWithoutPlayback(bool playing, int slots) {
            int Limit(long ms, bool stalled = false, int capacity = 12) => RenderWork.PhraseLimit(
                RenderActivity.Classify(ms, stalled), playing, true, false, capacity, slots);
            Assert.Equal(playing ? 2 : 1, Limit(0));
            Assert.Equal(2, Limit(29_999));
            Assert.Equal(slots + 1, Limit(30_000));
            Assert.Equal(slots + 1, Limit(600_000));
            Assert.Equal(1, Limit(600_000, stalled: true));
            Assert.Equal(1, Limit(600_000, capacity: 1));
            Assert.True(Limit(1) < Limit(30_000));
        }

        [Fact]
        public async Task OneBatchWidensWhileFirstPhraseIsBlockedAndShrinksWithoutCancelling() {
            int limit = 1, entered = 0, active = 0, afterInputPeak = 0;
            var counts = new int[24];
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource(Timeout);
            var pass = RenderWork.DispatchAsync(Enumerable.Range(0, counts.Length).ToArray(), 3,
                () => Volatile.Read(ref limit), stop.Token, async (i, token) => {
                    Interlocked.Increment(ref counts[i]);
                    int n = Interlocked.Increment(ref entered);
                    if (n <= 3) {
                        if (n == 1) first.TrySetResult();
                        if (n == 3) full.TrySetResult();
                        await release.Task.WaitAsync(token);
                    } else {
                        if (Interlocked.Increment(ref active) > 1) Interlocked.Exchange(ref afterInputPeak, 1);
                        await Task.Yield();
                        Interlocked.Decrement(ref active);
                    }
                });
            await first.Task.WaitAsync(stop.Token);
            Assert.Equal(1, Volatile.Read(ref entered));
            Volatile.Write(ref limit, 3);
            await full.Task.WaitAsync(stop.Token);
            Volatile.Write(ref limit, 1);
            release.SetResult();
            await pass.WaitAsync(stop.Token);
            Assert.Equal(0, afterInputPeak);
            Assert.All(counts, count => Assert.Equal(1, count));
        }

        [Fact]
        public void OnlyThePublishedPcmKeepsItsCurvesAcrossHandoff() {
            var planner = new MixPlanner();
            var part = new Ustx.UVoicePart();
            using var original = new CancellationTokenSource();
            using var next = new CancellationTokenSource();
            planner.BeginRender(original);
            var ticket = planner.BeginPart(part, original, false)!;
            Assert.True(ticket.CanDeliverCurves(part, 42));
            Assert.True(planner.PublishRenderedPcm(part, 42, 0, 10, 1, [0f], original.Token, ticket));
            planner.BeginRender(next);
            Assert.False(ticket.IsCurrent);
            Assert.False(planner.PublishRenderedPcm(part, 43, 0, 10, 1, [0f], original.Token, ticket));
            Assert.True(ticket.CanDeliverCurves(part, 42));
            Assert.False(ticket.CanDeliverCurves(part, 43));
            planner.EvictPart(part);
            planner.RegisterPcm(part, 42, 0, 10, 1, [1f]);
            Assert.False(ticket.CanDeliverCurves(part, 42));
        }

        [Fact]
        public async Task CancelDrainsParkedWorkersAndNoFurtherPhraseStarts() {
            using var stop = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int started = 0;
            var pass = RenderWork.DispatchAsync(new[] { 0, 1, 2, 3 }, 3, () => 1, stop.Token, async (_, token) => {
                Interlocked.Increment(ref started);
                entered.TrySetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            });
            await entered.Task.WaitAsync(Timeout);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(Timeout));
            Assert.Equal(1, started);
        }
    }
}
