using System.Collections.Generic;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Render;
using Xunit;

namespace OpenUtau.UiTest {
    public class PianoRollScrollControlsTest {
        [Fact]
        public void PathKeepsSegmentsCrossingEitherEdge() {
            PitchFollowPathSamplePoint[] samples = [new(0, 1), new(10, 2), new(20, 3), new(30, 4)];
            Assert.Equal((1, 3), PitchFollowPathCanvas.VisibleSamples(samples, 12, 18));
            Assert.Equal((0, 4), PitchFollowPathCanvas.VisibleSamples(samples, 5, 25));
            Assert.Equal((0, 0), PitchFollowPathCanvas.VisibleSamples(samples, -15, -1));
            Assert.Equal((0, 0), PitchFollowPathCanvas.VisibleSamples(samples, 31, 50));
        }

        [Fact]
        public void GridKeepsAllMarkersOnTheBoundary() {
            var positions = new List<int> { 0, 240, 240, 480 };
            Assert.Equal(1, TickBackground.FirstMarker(positions, 240, static p => p));
            Assert.Equal(3, TickBackground.FirstMarker(positions, 240.5, static p => p));
            Assert.Equal(4, TickBackground.FirstMarker(positions, 481, static p => p));
        }

        [Fact]
        public void WaveformSkipsOnlyRangesEndingBeforeOrAtColumnStart() {
            PhraseWaveformCache.RenderingRange[] ranges = [new(0, 1, 10, 20), new(0, 2, 40, 60)];
            Assert.Equal(0, WaveformImage.FirstRange(ranges, 19.9));
            Assert.Equal(1, WaveformImage.FirstRange(ranges, 20));
            Assert.Equal(1, WaveformImage.FirstRange(ranges, 50));
            Assert.Equal(2, WaveformImage.FirstRange(ranges, 60));
        }

        [Theory]
        [InlineData(3)]
        [InlineData(513)]
        [InlineData(2048)]
        [InlineData(2049)]
        [InlineData(3081)]
        [InlineData(7250)]
        public void MonoPreviewMatchesDuplicatedStereoPeaks(int count) {
            const int start = 7;
            var mono = new float[start + count + 1];
            var stereo = new float[mono.Length * 2];
            for (int i = 0; i < mono.Length; i++) {
                mono[i] = stereo[2 * i] = stereo[2 * i + 1] = (i * 113 % 8191) - 4000;
            }
            WaveformImage.MinMaxRange(stereo, start * 2, (start + count) * 2, out float min, out float max);
            WaveformImage.MinMaxRange(mono, start, start + count, out float actualMin, out float actualMax, mono: true);
            Assert.Equal((min, max), (actualMin, actualMax));
        }
    }
}
