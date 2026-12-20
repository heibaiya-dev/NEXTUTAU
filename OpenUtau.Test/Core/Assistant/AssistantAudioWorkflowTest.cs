using System;
using System.Linq;
using System.Numerics;
using OpenUtau.Core.Assistant.Transcribe;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class AssistantAudioWorkflowTest {
        [Theory]
        [InlineData(15)]
        [InlineData(6144)]
        [InlineData(7680)]
        public void MdxTransformMatchesKnownFrequencyAndRoundTrips(int n) {
            var original = Enumerable.Range(0, n).Select(i => Complex.FromPolarCoordinates(.4, Math.Tau * 3 * i / n)).ToArray();
            var data = original.ToArray();
            var fft = new VocalSeparationService.ArbitraryFft(n);
            fft.Transform(data, inverse: false);
            Assert.InRange(data[3].Magnitude, .4 * n - 1e-8, .4 * n + 1e-8);
            Assert.InRange(data.Where((_, index) => index != 3).Max(value => value.Magnitude), 0, 1e-8);
            fft.Transform(data, inverse: true);
            Assert.InRange(data.Zip(original, (a, b) => (a-b).Magnitude).Max(), 0, 1e-10);
        }

        [Fact]
        public async System.Threading.Tasks.Task MdXSmokeWithRealModelWhenAvailable() {
            string? model = Environment.GetEnvironmentVariable("NEXTUTAU_TEST_MDX_MODEL");
            if (string.IsNullOrEmpty(model)) { Assert.Skip("Set NEXTUTAU_TEST_MDX_MODEL to run the real model smoke test."); return; }
            var folder = System.IO.Directory.CreateTempSubdirectory("nextutau-mdx-smoke-");
            try {
                string input = System.IO.Path.Combine(folder.FullName, "music.wav");
                string output = System.IO.Path.Combine(folder.FullName, "accompaniment.wav");
                // Cross the first MDX window and end in a partial window.
                const int length = 288000;
                using (var writer = new NAudio.Wave.WaveFileWriter(input, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2))) {
                    var data = new float[length * 2];
                    for (int i = 0; i < length; i++) {
                        data[i * 2] = .26f * (float)Math.Sin(Math.Tau * i * 110 / 44100);
                        data[i * 2 + 1] = data[i * 2] + .15f * (float)Math.Sin(Math.Tau * i * 330 / 44100);
                    }
                    writer.WriteSamples(data, 0, data.Length);
                }
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(2));
                await VocalSeparationService.SeparateModelAsync(model, input, output, false, null, cts.Token);
                using var wave = new NAudio.Wave.WaveFileReader(output);
                Assert.Equal(44100, wave.WaveFormat.SampleRate);
                Assert.Equal(2, wave.WaveFormat.Channels);
                Assert.Equal(length * 8, wave.Length);
                var samples = OpenUtau.Core.Format.Wave.GetStereoSamples(wave);
                Assert.All(samples, value => Assert.True(float.IsFinite(value)));
                Assert.True(samples.Max(Math.Abs) > .001f);
                string vocals = System.IO.Path.Combine(folder.FullName, "vocals.wav");
                await VocalSeparationService.SeparateModelAsync(model, input, vocals, true, null, cts.Token);
                using var vocalWave = new NAudio.Wave.WaveFileReader(vocals);
                using var source = new NAudio.Wave.WaveFileReader(input);
                var voice = OpenUtau.Core.Format.Wave.GetStereoSamples(vocalWave);
                var mix = OpenUtau.Core.Format.Wave.GetStereoSamples(source);
                Assert.Equal(mix.Length, voice.Length);
                Assert.Equal(mix.Length, samples.Length);
                Assert.InRange(mix.Select((value, i) => Math.Abs(value - samples[i] - voice[i])).Max(), 0, .0001f);
            } finally { folder.Delete(recursive: true); }
        }

        [Fact]
        public void PitchLineKeepsStableDetuningButRejectsInvalidAndUnvoicedFrames() {
            var track = new RmvpeFrameTrack(new[] { 60.2f, 62.9f, 60.3f, 60.2f, 72.0f, 60.1f },
                new[] { true, true, true, false, true, true }, .01);
            Assert.Equal(30, AssistantTranscribeService.StablePitchDeviation(track, 10, 60), 2);
            Assert.True(double.IsNaN(AssistantTranscribeService.StablePitchDeviation(track, 30, 60)));
            Assert.True(double.IsNaN(AssistantTranscribeService.StablePitchDeviation(track, 40, 60)));
            Assert.True(double.IsNaN(AssistantTranscribeService.StablePitchDeviation(track, -1, 60)));
            Assert.True(double.IsNaN(AssistantTranscribeService.StablePitchDeviation(track, 200, 60)));
        }
    }
}
