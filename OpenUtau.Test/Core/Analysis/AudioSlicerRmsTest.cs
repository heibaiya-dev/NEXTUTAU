using System;
using System.Linq;
using Xunit;

namespace OpenUtau.Core.Analysis {
    public class AudioSlicerRmsTest {
        static double[] PaddedReference(float[] samples, int frame, int hop) {
            var padded = new float[samples.Length + frame];
            Array.Copy(samples, 0, padded, frame / 2, samples.Length);
            for (int i = 0; i < padded.Length; i++) padded[i] *= padded[i];
            return Enumerable.Range(0, samples.Length / hop)
                .Select(i => Math.Sqrt(padded[(i * hop)..(i * hop + frame)].Average()))
                .ToArray();
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(7, 3)]
        [InlineData(8, 16)]
        [InlineData(1764, 441)]
        [InlineData(2048, 512)]
        public void MatchesPaddedRmsAtBothEdgesAndOnPartialHops(int frame, int hop) {
            var random = new Random(181);
            foreach (int length in new[] { 0, 1, hop - 1, hop, hop + 1, frame - 1, frame, frame + 1, 44101 }
                .Concat(Enumerable.Range(0, 10).Select(_ => random.Next(5000)))) {
                var data = new float[length];
                for (int i = 0; i < length; i++) data[i] = random.NextSingle() * 2 - 1;
                var original = data.ToArray();
                Assert.Equal(PaddedReference(data, frame, hop), AudioSlicer.get_rms(data, frame, hop));
                Assert.Equal(original, data);
            }
            float[] extremes = [0, -0f, 0.02f, float.Epsilon, float.MaxValue, float.NaN, float.PositiveInfinity];
            Assert.Equal(PaddedReference(extremes, frame, 1), AudioSlicer.get_rms(extremes, frame, 1));
        }

        [Fact]
        public void SliceRetainsOriginalSilenceBoundaries() {
            const int hop = 441;
            var shortClip = new float[100 * hop];
            Assert.Same(shortClip, Assert.Single(AudioSlicer.Slice(shortClip)).samples);
            var samples = new float[200 * hop];
            Assert.Empty(AudioSlicer.Slice(samples));
            Array.Fill(samples, 0.5f, 50 * hop, 100 * hop);
            var chunk = Assert.Single(AudioSlicer.Slice(samples));
            // First non-silent window is 49. Keep ten hops before it.
            Assert.Equal(390, chunk.offsetMs, 8);
            Assert.Equal(samples[(39 * hop)..(152 * hop)], chunk.samples);
        }
    }
}
