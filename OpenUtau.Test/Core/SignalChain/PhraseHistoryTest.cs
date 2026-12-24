using System;
using System.Linq;
using System.Threading;
using OpenUtau.Core.DawIntegration;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.SignalChain {
    public class PhraseHistoryTest {
        static float[] Register(MixPlanner planner, UVoicePart part, ulong hash, int length = 2) {
            var samples = new float[length];
            planner.RegisterPcm(part, hash, 0, 100, 1, samples);
            return samples;
        }

        [Fact]
        public void UndoReclaimsEveryMatchingHashBeforeEvictingThePreviousVersion() {
            var planner = new MixPlanner(2 * sizeof(float));
            var part = new UVoicePart();
            planner.SetCurrentPhrases(part, [1, 1, 2]);
            var first = Register(planner, part, 1);
            var unchanged = Register(planner, part, 2, 10);
            planner.SetCurrentPhrases(part, [2, 3]);
            var next = Register(planner, part, 3);
            for (int i = 0; i < 10; i++) {
                planner.SetCurrentPhrases(part, [1, 1, 2]);
                Assert.True(planner.TryGetPhrasePcm(part, 1, out var undo));
                Assert.Same(first, undo.pcm.Buffer);
                planner.SetCurrentPhrases(part, [2, 3]);
                Assert.True(planner.TryGetPhrasePcm(part, 3, out var redo));
                Assert.Same(next, redo.pcm.Buffer);
            }
            planner.SetCurrentPhrases(part, [2, 4]);
            Assert.False(planner.TryGetPhrasePcm(part, 1, out _));
            Assert.True(planner.TryGetPhrasePcm(part, 3, out _));
            Assert.True(planner.TryGetPhrasePcm(part, 2, out var current));
            Assert.Same(unchanged, current.pcm.Buffer);
        }

        [Fact]
        public void HistoryIsBoundedAcrossPartsAndLateResultsWithoutChargingWaveSources() {
            var planner = new MixPlanner(2 * sizeof(float));
            var first = new UVoicePart();
            var second = new UVoicePart();
            var wave = new UWavePart();
            planner.RegisterWavePcm(wave, 0, 10, 2, new float[100]);
            planner.SetCurrentPhrases(first, [1]);
            Register(planner, first, 1);
            planner.SetCurrentPhrases(first, []);
            planner.SetCurrentPhrases(second, [1]);
            var current = Register(planner, second, 1);
            Register(planner, second, 2); // Completed after an edit.
            Assert.False(planner.TryGetPhrasePcm(first, 1, out _));
            Assert.True(planner.TryGetPhrasePcm(second, 1, out var active));
            Assert.Same(current, active.pcm.Buffer);
            Assert.True(planner.TryGetPhrasePcm(second, 2, out _));
            Register(planner, first, 2, 4); // Too large even on its own.
            Assert.False(planner.TryGetPhrasePcm(first, 2, out _));
            Assert.True(planner.TryGetPhrasePcm(second, 2, out _));
            Assert.True(planner.TryGetPhrasePcm(wave, 0, out _));
        }

        [Fact]
        public void ZeroHistoryDoesNotBreakWarmPlaybackPartialSelectionOrDawExtraction() {
            var planner = new MixPlanner(0);
            var project = new UProject();
            project.timeAxis.BuildSegments(project);
            var part = new UVoicePart { Duration = 960 };
            planner.SetCurrentPhrases(part, [1, 1, 2]);
            planner.RegisterPcm(part, 1, 0, 100, 1, [0.25f, 0.5f]);
            Register(planner, part, 2);
            planner.BeginSession([new(part, 0, 1, 0, 100, 1), new(part, 0, 1, 100, 100, 1)]);
            planner.MarkPartComplete(part, [1, 1]); // Range render, not the full layout.
            Assert.True(planner.TryGetPhrasePcm(part, 2, out _));
            Assert.False(planner.IsPartReady(part, [1, 1, 2]));
            planner.MarkPartComplete(part, [1, 1, 2]);
            var placements = new[] { (1UL, 0d, 100d), (1UL, 100d, 200d), (2UL, 200d, 300d) };
            Assert.True(DawAudio.TryExtractPart(project, part, planner, placements, out var extracted));
            Assert.True(extracted[0] > 0);
            Assert.Equal(extracted[0], extracted[8820]);

            var playing = planner.GetTrackSource(0);
            planner.SetCurrentPhrases(part, [2, 3]);
            Assert.False(planner.TryGetPhrasePcm(part, 1, out _));
            Assert.False(DawAudio.TryExtractPart(project, part, planner, placements, out _));
            Assert.True(planner.IsPartReady(part)); // The old session still owns both slots.
            var samples = new float[8824];
            playing.Mix(0, samples, 0, samples.Length);
            Assert.Equal(0.25f, samples[0]);
            Assert.Equal(0.25f, samples[8820]);
            planner.BeginSession([new(part, 0, 3, 0, 100, 1)]);
            Assert.False(planner.IsPartReady(part));
            Register(planner, part, 3);
            Assert.True(planner.IsPartReady(part));
        }

        [Fact]
        public void ReplacementFailureAndExplicitClearsUnlinkEveryRetiredEntry() {
            var planner = new MixPlanner(3 * sizeof(float));
            var part = new UVoicePart();
            planner.SetCurrentPhrases(part, []);
            Register(planner, part, 1, 3);
            Register(planner, part, 1, 1);
            Register(planner, part, 2);
            Assert.True(planner.TryGetPhrasePcm(part, 1, out _));
            planner.MarkFailed(part, 1);
            planner.EvictPart(part);
            Register(planner, part, 3);
            planner.Clear();
            Register(planner, part, 4);
            Register(planner, part, 5);
            Assert.False(planner.TryGetPhrasePcm(part, 4, out _));
            Assert.True(planner.TryGetPhrasePcm(part, 5, out _));
            var cancelled = new CancellationToken(true);
            Assert.Throws<OperationCanceledException>(() => planner.PublishRenderedPcm(part, 6, 0, 100, 1, [0f], cancelled));
            Assert.Throws<OperationCanceledException>(() => planner.TryCompleteRender(part, [5], cancelled));
            Assert.False(planner.TryGetPhrasePcm(part, 6, out _));
            Assert.False(planner.IsPartReady(part, [5]));
        }

        [Fact]
        public void SilentHistoryIsBoundedEvenWhenSamplesTakeNoSpace() {
            var planner = new MixPlanner(0);
            var part = new UVoicePart();
            planner.SetCurrentPhrases(part, []);
            foreach (int hash in Enumerable.Range(1, 3000)) Register(planner, part, (ulong)hash, 0);
            Assert.False(planner.TryGetPhrasePcm(part, 1, out _));
        }
    }
}
