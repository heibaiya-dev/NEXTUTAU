using System;
using AudioMarkReader;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NextUTAU.Watermarks;
using Xunit;

namespace OpenUtau.Core.SignalChain {
    public class AudioMarkTest {
        const string Code = "79BD835C-11709E83-A5EEA62B-BD993A92";
        const string Other = "8A6631D7-B1F1E65A-B3460072-A839F53D";
        const int Rate = AudioMarkDecoder.SampleRate;
        static readonly AudioMark Mark = new(Code, "1cb74f25" + new string('0', 56));

        static float[] Signal(int count, int rate) {
            var values = new float[count];
            for (int i = 0; i < count; i++) {
                double t = (double)i / rate;
                double phase = Math.Tau * 236 * t + 2 * Math.Sin(31 * t);
                values[i] = (float)(.19 * Math.Sin(phase) + .08 * Math.Sin(5 * phase) + .045 * Math.Cos(11 * phase));
            }
            return values;
        }

        [Theory]
        [InlineData(44100, 1)]
        [InlineData(44100, 2)]
        [InlineData(48000, 2)]
        public void StreamDoesNotDependOnBufferBoundaries(int rate, int channels) {
            var values = Signal(rate * channels * 2, rate * channels);
            Array.Clear(values, 491, 8192);
            var expected = (float[])values.Clone();
            Mark.CreateStream(rate, channels).Process(expected);
            var stream = Mark.CreateStream(rate, channels);
            for (int offset = 0; offset < values.Length; offset += 1073) {
                stream.Process(values.AsSpan(offset, Math.Min(1073, values.Length - offset)));
            }
            Assert.True(expected.AsSpan().SequenceEqual(values));
            Assert.Equal(-1, values.AsSpan(491, 8192).IndexOfAnyExcept(0f));
        }

        [Fact]
        public void StereoExportSurvivesMonoResamplingAndThreeSecondCrop() {
            var source = new SignalGenerator(44100, 2) { Frequency = 340, Gain = .17 };
            var mono = new StereoToMonoSampleProvider(Mark.Wrap(source));
            var converted = new WdlResamplingSampleProvider(mono, Rate);
            var data = new float[Rate * 4];
            Assert.Equal(data.Length, converted.Read(data, 0, data.Length));
            using var reader = new AudioMarkDecoder();
            reader.Scan(data.AsSpan(10073, AudioMarkDecoder.Window));
            Assert.Equal(new Match(Code, "1cb74f25"), reader.Result);
        }

        [Fact]
        public void ReacquiresEachSpliceAfterClippingAndQuantization() {
            var values = Signal(6 * Rate, Rate);
            Mark.CreateStream(Rate, 1).Process(values);
            float[] cut = new float[AudioMarkDecoder.Window];
            int[] starts = [83337, 5981, 44319, 110395, 22551, 67073];
            for (int i = 0; i < starts.Length; i++) Array.Copy(values, starts[i], cut, i * Rate / 2, Rate / 2);
            for (int i = 0; i < cut.Length; i++) cut[i] = MathF.Round(Math.Clamp(cut[i] * 40, -1, 1) * 31) / 31;
            using var reader = new AudioMarkDecoder();
            reader.Scan(cut);
            Assert.Equal(new Match(Code, "1cb74f25"), reader.Result);
        }

        static float[] MarkedSignal(AudioMark mark, int count, float noise = 0) {
            var values = Signal(count, Rate);
            mark.CreateStream(Rate, 1).Process(values);
            var random = new Random(321);
            for (int i = 0; i < count; i++) values[i] += noise * (2 * random.NextSingle() - 1);
            return values;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void WeakFragmentConflictsInEitherOrder(bool weakFirst) {
            // 恰好达到最短扫描长度，能同步但不能单独恢复完整码字。
            var weak = MarkedSignal(new AudioMark(Other, null), Rate / 5, .03f);
            var clean = MarkedSignal(Mark, AudioMarkDecoder.Window);
            using var reader = new AudioMarkDecoder();
            reader.Scan(weakFirst ? weak : clean);
            Assert.False(reader.Conflict);
            if (weakFirst) Assert.Null(reader.Result);
            else Assert.Equal(new Match(Code, "1cb74f25"), reader.Result);
            reader.Scan(new float[AudioMarkDecoder.Window]);
            reader.Scan(weakFirst ? clean : weak);
            Assert.True(reader.Conflict);
            reader.Scan(clean);
            Assert.True(reader.Conflict);
            Assert.Null(reader.Result);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(0)]
        [InlineData(7)]
        public void ChecksBothEndsOfLongWeakPrefix(int conflictingIndex) {
            // 多次弱窗口迫使待核对证据超过内存缓冲；同设备的弱证据本身不应导致拒识。
            var weak = MarkedSignal(Mark, Rate, .06f);
            var other = MarkedSignal(new AudioMark(Other, null), Rate, .06f);
            using var reader = new AudioMarkDecoder();
            for (int i = 0; i < 8; i++) reader.Scan(i == conflictingIndex ? other : weak);
            Assert.Null(reader.Result);
            Assert.False(reader.Conflict);
            reader.Scan(MarkedSignal(Mark, AudioMarkDecoder.Window));
            Assert.Equal(conflictingIndex >= 0, reader.Conflict);
            if (conflictingIndex < 0) Assert.Equal(new Match(Code, "1cb74f25"), reader.Result);
            else Assert.Null(reader.Result);
        }

        [Fact]
        public void RejectsSilenceUnmarkedAndConflictingClips() {
            using var reader = new AudioMarkDecoder();
            var data = new float[AudioMarkDecoder.Window];
            reader.Scan(data);
            Assert.Null(reader.Result);
            data = Signal(data.Length, Rate);
            reader.Scan(data);
            Assert.Null(reader.Result);
            Mark.CreateStream(Rate, 1).Process(data.AsSpan(0, data.Length / 2));
            new AudioMark(Other, null).CreateStream(Rate, 1).Process(data.AsSpan(data.Length / 2));
            reader.Scan(data);
            Assert.True(reader.Conflict);
            Assert.Null(reader.Result);
        }
    }
}
