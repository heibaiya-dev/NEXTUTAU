using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Analysis {
    public class MidiDownmixTest {
        sealed class Probe : MidiExtractor<object> {
            internal float[]? Received;
            protected override int ExpectedSampleRate => 44100;
            protected override List<TranscribedNote> TranscribeWaveform(float[] samples, object options) {
                Received = samples;
                return [];
            }
            protected override void DisposeManaged() { }
        }

        static float[] Reference(float[] samples, int channels) =>
            Enumerable.Range(0, samples.Length / channels)
                .Select(i => samples[(i * channels)..((i + 1) * channels)].Average()).ToArray();

        [Fact]
        public void MatchesFrameAveragesAndIgnoresIncompleteFrames() {
            using var probe = new Probe();
            var random = new Random(317);
            foreach (int channels in new[] { 1, 2, 3, 6, 8 }) {
                foreach (int length in new[] { 0, 1, channels - 1, channels, channels + 1, 44101 }
                    .Concat(Enumerable.Range(0, 12).Select(_ => random.Next(5000)))) {
                    var data = new float[length];
                    for (int i = 0; i < data.Length; i++) data[i] = random.NextSingle() * 2 - 1;
                    var original = data.ToArray();
                    var actual = probe.ToMono(data, channels);
                    if (channels == 1) Assert.Same(data, actual);
                    Assert.Equal(Reference(original, channels), actual);
                    Assert.Equal(original, data);
                }
            }
            float[] extremes = [float.MaxValue, float.MaxValue, float.MinValue, float.MaxValue, -0f, -0f,
                float.Epsilon, 0f, float.NaN, 0f, float.PositiveInfinity, float.NegativeInfinity];
            Assert.Equal(Reference(extremes, 2).Select(BitConverter.SingleToInt32Bits),
                probe.ToMono(extremes, 2).Select(BitConverter.SingleToInt32Bits));
        }

        [Fact]
        public async Task TranscriptionReceivesMixedAudioWithoutChangingThePart() {
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.wav");
            try {
                using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2))) {
                    var data = Enumerable.Range(0, 8192).Select(i => (i % 257 - 128) / 128f).ToArray();
                    writer.WriteSamples(data, 0, data.Length);
                }
                var project = new UProject();
                var wave = new UWavePart { FilePath = path };
                wave.Load(project);
                await wave.Peaks;
                var original = wave.Samples.ToArray();
                using var probe = new Probe();
                Assert.NotNull(probe.Transcribe(project, wave, null, null, null, (_, _) => { }));
                Assert.Equal(Reference(original, 2), probe.Received);
                Assert.Equal(original, wave.Samples);
            } finally {
                File.Delete(path);
            }
        }
    }
}
