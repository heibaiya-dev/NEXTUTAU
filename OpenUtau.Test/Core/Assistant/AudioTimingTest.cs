using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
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

        [Theory]
        [InlineData(170)]
        [InlineData(-130)]
        public void MatchesSeveralPitchedAttacksAndReturnsTheShiftToApply(int vocalDelay) {
            var backing = Clip(Melody(0));
            var vocal = Clip(Melody(vocalDelay, octave: 1));
            var match = Assert.IsType<VocalAlignment.Match>(VocalAlignment.Find(backing, new[] { vocal }, 0, 3300, CancellationToken.None));
            Assert.InRange(match.ShiftMs, -vocalDelay - 10, -vocalDelay + 10);
            Assert.Equal(6, match.Matches);
        }

        [Fact]
        public void RejectsAmbiguousRepeatedMelodyAndUnrelatedPercussion() {
            var voice = Clip(Melody(0));
            var layer = Melody(-150);
            float[] repeat = Melody(150);
            for (int i = 0; i < layer.Length; i++) layer[i] += repeat[i];
            Assert.Null(VocalAlignment.Find(Clip(layer), new[] { voice }, 0, 3300, CancellationToken.None));
            Assert.Null(VocalAlignment.Find(Clip(Melody(180, fixedTone: true)), new[] { voice }, 0, 3300, CancellationToken.None));
        }

        [Fact]
        public void ProposalGuardsOverlapOutOfRangeAndTempoChanges() {
            var project = Format.Ustx.Create();
            var axis = project.timeAxis;
            var proposed = VocalAlignment.Propose(axis, 3, 480, 960, Array.Empty<(int,int)>(), Array.Empty<int>(), -170, 600, "user_anchors");
            Assert.Equal("ready", proposed.status);
            Assert.Equal(axis.MsPosToTickPos(430) - axis.MsPosToTickPos(600) + 480, proposed.move_args!.position);
            Assert.Equal(480, proposed.move_args.expected_position);
            Assert.Null(VocalAlignment.Propose(axis, 3, 480, 960, new[] {(100, 470)}, Array.Empty<int>(), -170, 600, "user_anchors").move_args);
            Assert.Equal("variable_tempo", VocalAlignment.Propose(axis, 3, 480, 960, Array.Empty<(int,int)>(), new[] {720}, -170, 600, "user_anchors").status);
            Assert.Equal("out_of_range", VocalAlignment.Propose(axis, 3, 0, 960, Array.Empty<(int,int)>(), Array.Empty<int>(), -170, 600, "user_anchors").status);
        }

        [Fact]
        public void ReadsActualBackingAndRendersWithoutPlaybackOrExistingPcm() {
            var dir = Directory.CreateTempSubdirectory("nextutau-audio-alignment-");
            try {
                var project = Format.Ustx.Create();
                string path = Path.Combine(dir.FullName, "reference.wav");
                Format.Wave.WriteMono16Wav(path, Melody(0));
                var backing = new UWavePart { FilePath = path, trackNo = 0 };
                backing.Load(project);
                backing.Peaks.GetAwaiter().GetResult();
                backing.Validate(new ValidateOptions(), project, project.tracks[0]);
                project.parts.Add(backing);
                var track = new UTrack("Lead") { TrackNo = 1, Singer = new FixtureSinger() };
                project.tracks.Add(track);
                int position = project.timeAxis.MsPosToTickPos(170);
                var renderer = new FixtureRenderer(Melody(0));
                track.RendererSettings.Renderer = renderer;
                var part = new UVoicePart { trackNo = 1, position = position, Duration = 3840 };
                project.parts.Add(part);
                var note = project.CreateNote(60, 0, 3300);
                note.ExtendedDuration = note.duration;
                part.notes.Add(note);
                var phoneme = new UPhoneme { Parent = note, phoneme = "a", position = 0 };
                part.phonemes.Add(phoneme);
                phoneme.Validate(new ValidateOptions(), project, track, part, note);
                part.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, part));
                var phrase = Assert.Single(part.renderPhrases);
                Assert.False(PlaybackManager.Inst.MixPlanner.TryGetPhrasePcm(part, phrase.hash, out _));
                using var args = JsonDocument.Parse("""{"accompaniment_part":0,"vocal_part":1,"align":true,"start_ms":0,"duration_ms":3500}""");
                var job = CompareAudioTool.Prepare(project, args.RootElement);
                Assert.Equal(0, renderer.Calls);
                var result = job(CancellationToken.None);
                Assert.True(result.Ok, result.Summary + result.Detail);
                Assert.Equal(1, renderer.Calls);
                using var json = JsonDocument.Parse(result.Detail!);
                Assert.Equal(1, json.RootElement.GetProperty("rendered_on_demand").GetInt32());
                var alignment = json.RootElement.GetProperty("alignment");
                Assert.Equal("ready", alignment.GetProperty("status").GetString());
                var move = alignment.GetProperty("move_args");
                Assert.Equal(0, move.GetProperty("position").GetInt32());
                Assert.Equal(position, move.GetProperty("expected_position").GetInt32());
                Assert.Equal(position, part.position);
                Assert.False(PlaybackManager.Inst.MixPlanner.TryGetPhrasePcm(part, phrase.hash, out _));
            } finally { dir.Delete(true); }
        }

        sealed class FixtureSinger : USinger {
            public FixtureSinger() { found = loaded = true; }
            public override string Id => "fixture-alignment";
            public override IList<USubbank> Subbanks => Array.Empty<USubbank>();
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = UOto.OfDummy(phoneme);
                return true;
            }
        }

        sealed class FixtureRenderer(float[] samples) : IRenderer {
            public int Calls { get; private set; }
            public USingerType SingerType => USingerType.Classic;
            public bool SupportsRenderPitch => false;
            public bool SupportsExpression(UExpressionDescriptor descriptor) => false;
            public RenderResult Layout(RenderPhrase phrase) => new() { positionMs = phrase.positionMs, estimatedLengthMs = 4000 };
            public Task<RenderResult> Render(RenderPhrase phrase, Render.Progress progress, int trackNo,
                    CancellationTokenSource cancellation, bool isPreRender = false, RenderPhraseEvents? events = null) {
                cancellation.Token.ThrowIfCancellationRequested();
                Calls++;
                return Task.FromResult(new RenderResult { samples = samples });
            }
            public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null;
            public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) => Array.Empty<UExpressionDescriptor>();
        }

        static CompareAudioTool.Source Clip(float[] samples) => new(samples, samples.Length, 1, 0, 0, samples.Length);

        static float[] Melody(int shiftMs, int octave = 0, bool fixedTone = false) {
            var samples = new float[SampleRate * 4];
            int[] attacks = { 280, 770, 1350, 1760, 2360, 2980 };
            int[] notes = { 57, 60, 62, 65, 64, 69 };
            for (int n = 0; n < attacks.Length; n++) {
                int start = (attacks[n] + shiftMs) * SampleRate / 1000;
                int length = 130 * SampleRate / 1000;
                double hz = 440 * Math.Pow(2, ((fixedTone ? 55 : notes[n] + octave * 12) - 69) / 12d);
                for (int i = 0; i < length; i++) {
                    samples[start + i] = (float)(.4 * Math.Sin(Math.Tau * hz * i / SampleRate));
                }
            }
            return samples;
        }
    }
}
