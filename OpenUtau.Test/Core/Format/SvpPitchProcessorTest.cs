using System;
using Xunit;
using static OpenUtau.Core.Format.SvpPitchProcessor;

namespace OpenUtau.Core.Format {
    public class SvpPitchProcessorTest {
        // A fixed phase and unit depth expose the envelope directly as the pitch.
        static NoteVibrato ConstantVibrato(double start = 0) => new() {
            NoteLengthTick = 16,
            VibratoStartSec = start,
            EaseInSec = 0,
            EaseOutSec = 0,
            DepthSemitone = 2,
            FrequencyHz = 0,
            PhaseRad = Math.PI / 2,
        };

        [Fact]
        public void EnvelopeHoldsBetweenSamplesAndDefaultsOutsideItsBounds() {
            var points = ProcessInput([new(0, 0)], "linear", [ConstantVibrato()], [],
                [new(2, 0.25), new(10, 0.75), new(12, 0.3)], "linear", null);

            Assert.Equal([(0, 100), (4, 25), (8, 50), (12, 30), (16, 100)], ToPitdPoints(points));
        }

        [Fact]
        public void LastTempoAtDuplicateTickDeterminesVibratoOnset() {
            // At 120 BPM tick 4 is at 4.17 ms. At 60 BPM tick 8 then lands at 12.5 ms.
            var points = ProcessInput([new(0, 0)], "linear", [ConstantVibrato(0.011)],
                [(0, 120), (4, 240), (4, 60)], [], null, null);

            Assert.Equal([(0, 0), (8, 100)], ToPitdPoints(points));
        }

        [Fact]
        public void CombinedCurvesAreSortedAndDuplicateTicksAreAveraged() {
            var points = ProcessInput([new(8, 1), new(0, 0), new(8, 0.5)],
                "linear", [], [], [], null, null);

            Assert.Equal([(0, 0), (4, 38), (8, 75)], ToPitdPoints(points));
        }
    }
}
