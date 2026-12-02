using System;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Assistant.Tools;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class AudioTimingTest {
        const int SampleRate = 44100;

        static float[] Tone(int delayMs, double hz, bool stereo = false) {
            int delay = delayMs * SampleRate / 1000;
            var result = new float[SampleRate * (stereo ? 2 : 1)];
            for (int i = delay; i < SampleRate; i++) {
                float signal = (float)(.3 * Math.Sin((i - delay) * 2 * Math.PI * hz / SampleRate));
                if (stereo) { result[i * 2] = signal; result[i * 2 + 1] = -signal; }
                else result[i] = signal;
            }
            return result;
        }

        [Fact]
        public void MeasuresActualSoundEntriesOnTheSameTimelineAndDistinguishesBands() {
            var backing = Tone(200, 160, stereo: true);
            var vocal = Tone(370, 1500);
            var first = CompareAudioTool.Analyze(new[] { new CompareAudioTool.Source(backing, backing.Length, 2, 500, 0, SampleRate) }, 500, 1000, CancellationToken.None);
            var second = CompareAudioTool.Analyze(new[] { new CompareAudioTool.Source(vocal, vocal.Length, 1, 500, 0, SampleRate) }, 500, 1000, CancellationToken.None);
            Assert.Equal(700, first.first_active_ms);
            Assert.Equal(870, second.first_active_ms);
            Assert.Null(first.frames[0].band_energy_percent);
            Assert.True(first.frames.Last().band_energy_percent![0] > 90);
            Assert.True(second.frames.Last().band_energy_percent![2] > 90);
        }

        [Fact]
        public void RespectsClipTrimAndDoesNotReportSilenceAsAnEvent() {
            var audio = Tone(500, 440);
            var empty = CompareAudioTool.Analyze(new[] { new CompareAudioTool.Source(audio, audio.Length, 1, 200, 0, SampleRate / 4) }, 200, 500, CancellationToken.None);
            Assert.Null(empty.first_active_ms);
            var trimmed = CompareAudioTool.Analyze(new[] { new CompareAudioTool.Source(audio, audio.Length, 1, 200, SampleRate / 2, SampleRate / 2) }, 200, 500, CancellationToken.None);
            Assert.Equal(200, trimmed.first_active_ms);
        }
    }
}
