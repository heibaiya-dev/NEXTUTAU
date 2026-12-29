using System;
using System.IO;
using System.Linq;
using System.Threading;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Test.Core.Editing {
    [CollectionDefinition(nameof(PitchReferenceCollection), DisableParallelization = true)]
    public sealed class PitchReferenceCollection { }

    [Collection(nameof(PitchReferenceCollection))]
    public sealed class SmartPitchModelTest {
        static (UProject Project, UTrack Track, UVoicePart Part) Score() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture(new ClassicRenderer());
            part.Duration = 1920;
            part.curves.RemoveAll(c => c.abbr == Expr.PITD);
            foreach (var n in part.notes) {
                n.tuning = 0;
                n.vibrato.length = 0;
                n.pitch = project.CreateNote(n.tone, n.position, n.duration).pitch;
                if (n.Prev?.End == n.position) n.pitch.data[0].Y = 10 * (n.Prev.tone - n.tone);
            }
            ClassicLivePitch.SetEnabled(part, true).Execute();
            return (project, track, part);
        }

        // 使用夹具基线合成可控的模型返回值，覆盖真实 ONNX 无法稳定复现的缺帧和边缘异常。
        static RenderPitchResult Offset(RenderPhrase phrase, float cents = 40) {
            int count = phrase.pitchWithoutVersion.Length;
            return new RenderPitchResult {
                ticks = [.. Enumerable.Range(0, count).Select(i => (float)(i * UCurve.interval - phrase.leading))],
                tones = [.. phrase.pitchWithoutVersion.Select(x => (x + cents) / 100)],
                voiced = [.. Enumerable.Repeat(true, count)],
            };
        }

        static SmartPitch.Job Job(UProject project, UVoicePart part, SmartPitchModel model, params UNote[] notes) =>
            new(new PitchEditSnapshot(project, part, notes, captureArticulations: true), SmartPitch.DefaultsFor(part), model);

        [Theory]
        [InlineData(0)]
        [InlineData(85)]
        [InlineData(100)]
        public void MixUsesOnePredictionForPreviewTakeAndLiveAndFallsBackInUnvoicedFrames(int mix) {
            var (project, track, part) = Score();
            var settings = SmartPitch.DefaultsFor(part) with { ModelMix = mix };
            ClassicLivePitch.SetSettings(part, settings).Execute();
            var source = PhraseSource.FromPart(project, track, part, part.phraseGeneration);
            var local = source.BuildPhrases();
            int calls = 0;
            var model = new SmartPitchModel(part, track.Singer, local, (p, _, _) => {
                ++calls;
                var frames = Offset(p);
                for (int i = 0; i < frames.ticks.Length; ++i)
                    if (frames.ticks[i] is >= 205 and <= 295) frames.voiced![i] = false;
                return frames;
            });
            var job = Job(project, part, model, part.notes.ToArray());
            var preview = job.Preview(settings)!;
            var result = job.Generate();
            Assert.Equal(mix != 0, result.UsedDiffSinger);
            Assert.Equal(mix != 0, preview.UsedDiffSinger);
            Assert.All(preview.Points, p => Assert.Equal(p.Cents, result.SampleDeviation(p.Tick)));
            var batches = model.PredictLive(source, 0, default).ToArray();
            Assert.Equal(mix == 0 ? 0 : 2, calls);
            var live = mix == 0 ? local : Assert.Single(batches).Source.BuildPhrases();
            int i = (150 + local[0].leading) / UCurve.interval;
            float delta = local[0].pitches[i] - local[0].pitchWithoutVersion[i];
            Assert.InRange(Math.Abs(live[0].pitches[i] - local[0].pitchWithoutVersion[i] -
                (delta + mix / 100f * (40 - delta))), 0, .01);
            int missing = (250 + local[0].leading) / UCurve.interval;
            Assert.Equal(local[0].pitches[missing], live[0].pitches[missing]);
            result.CreateTakeCommand("local").Execute();
            var saved = RenderPhrase.FromPart(project, track, part);
            for (int p = 0; p < live.Length; ++p) Assert.Equal(live[p].pitches, saved[p].pitches);
            Assert.False(PitchTakes.Active(part)!.TrySample(1100, out _));
        }

        [Fact]
        public void FailedMappingMissingSourceAndEmptyFramesUseLocalWithoutPoisoningCache() {
            var (project, track, part) = Score();
            var current = Preferences.Default.DiffSingerPitchSourceSingerId;
            try {
                Preferences.Default.DiffSingerPitchSourceSingerId = "missing-model-" + Guid.NewGuid();
                var local = SmartPitch.Prepare(project, part, part.notes).Generate();
                Assert.False(local.UsedDiffSinger);
                var source = PhraseSource.FromPart(project, track, part, part.phraseGeneration);
                int calls = 0;
                var model = new SmartPitchModel(part, track.Singer, source.BuildPhrases(), (p, _, _) => {
                    calls++;
                    if (calls <= 2) throw new InvalidDataException("unmapped alias");
                    var output = Offset(p);
                    if (calls <= 4) Array.Fill(output.voiced!, false);
                    return output;
                });
                var job = Job(project, part, model, part.notes.ToArray());
                var fallback = job.Generate();
                Assert.False(fallback.UsedDiffSinger);
                Assert.Equal(local.Curve!.ys, fallback.Curve!.ys);
                Assert.Empty(model.PredictLive(source, 0, default));
                Assert.True(job.Generate().UsedDiffSinger);
                Assert.Equal(6, calls);
                Assert.True(job.Generate().UsedDiffSinger);
                Assert.Equal(6, calls);
            } finally {
                Preferences.Default.DiffSingerPitchSourceSingerId = current;
            }
        }

        [Fact]
        public void ExtremeReleaseIsEasedWithoutFlatteningInteriorOrCrossingGaps() {
            var (project, track, part) = Score();
            var phrases = RenderPhrase.FromPart(project, track, part).ToArray();
            var model = new SmartPitchModel(part, track.Singer, phrases, (p, _, _) => {
                var output = Offset(p, 32);
                for (int i = 0; i < output.ticks.Length; i++) {
                    double remaining = p.duration - output.ticks[i];
                    if (remaining <= 65) output.tones[i] -= (float)Math.Clamp((70 - remaining) / 4, 0, 12);
                }
                return output;
            });
            var curve = model.Predict([0], 42, default);
            Assert.True(curve.TrySample(700, out var middle));
            Assert.InRange(middle, 31.99f, 32.01f);
            Assert.InRange(curve.runs.SelectMany(r => r.ys).Max(Math.Abs), 32, 300);
            Assert.False(curve.TrySample(1000, out _));
        }

        [Fact]
        public void LateAttackOutlierDoesNotDragDownTheVowelOrFlattenARealOctaveGlide() {
            var (project, track, part) = Score();
            var right = part.notes.ElementAt(1);
            right.tone = 72;
            right.pitch.data[0].Y = -120;
            var phrases = RenderPhrase.FromPart(project, track, part).ToArray();
            var model = new SmartPitchModel(part, track.Singer, phrases, (p, _, _) => {
                var frames = Offset(p, 12);
                for (int i = 0; i < frames.ticks.Length; ++i) {
                    if (frames.ticks[i] is >= 65 and <= 100) frames.tones[i] = 51;
                    if (frames.ticks[i] == 480) frames.tones[i] = 70;
                }
                return frames;
            });
            var curve = model.Predict([0], 42, default);
            Assert.True(curve.TrySample(85, out var attack));
            Assert.InRange(attack, -190, 0);
            Assert.True(curve.TrySample(480, out var glide));
            Assert.InRange(glide, 385, 415);
        }

        [Theory]
        [InlineData("SP")]
        [InlineData("AP")]
        [InlineData("sil")]
        [InlineData("PAU")]
        [InlineData("R")]
        [InlineData("br")]
        [InlineData("息")]
        [InlineData("-")]
        [InlineData("ap")]
        public void RestAndUserTuningCannotBeReplacedByModel(string rest) {
            var (project, track, part) = Score();
            var notes = part.notes.ToArray();
            notes[0].vibrato.length = 45;
            notes[1].pitch.data[0].X = -95;
            notes[2].lyric = rest;
            var manual = new UCurve(project.expressions[Expr.PITD]) { xs = [0, 470], ys = [45, -16] };
            part.curves.Add(manual);
            var model = new SmartPitchModel(part, track.Singer, [.. RenderPhrase.FromPart(project, track, part)],
                (p, _, _) => Offset(p, 150));
            var settings = SmartPitch.DefaultsFor(part) with { ModelMix = 100, ReplaceExisting = true };
            var job = Job(project, part, model, notes[0], notes[1], notes[2]);
            Assert.Equal(1, job.PreviewCount(false));
            Assert.Equal(2, job.PreviewCount(true));
            var result = job.WithSettings(settings).Generate();
            Assert.False(result.UsedDiffSinger);
            Assert.Equal(job.WithSettings(settings with { ModelMix = 0 }).Generate().Curve!.ys, result.Curve!.ys);
            result.CreateTakeCommand("local").Execute();
            Assert.False(PitchTakes.Active(part)!.TrySample(1300, out _));
            Assert.Same(manual, part.curves.Single(c => c.abbr == Expr.PITD));
            Assert.Equal(45, notes[0].vibrato.length);
            Assert.Equal(-95, notes[1].pitch.data[0].X);
        }

        [Fact]
        public void LiveSettingsSupportLegacyVectorsAndRoundTripModelMix() {
            var part = new UVoicePart();
            ClassicLivePitch.SetEnabled(part, true).Execute();
            var run = Assert.Single(Assert.Single(part.maskedCurves).runs);
            Assert.Equal(new float[] { 1 }, run.ys);
            run.ys = [1, 58, 8, -12, 6, 1, 26, 139];
            var legacy = ClassicLivePitch.GetSettings(part);
            Assert.Equal(85, legacy.ModelMix);
            Assert.Equal(58, legacy.Expression);
            foreach (int value in new[] { 0, 85, 100 }) {
                var settings = legacy with { ModelMix = value };
                ClassicLivePitch.SetSettings(part, settings).Execute();
                ClassicLivePitch.SetEnabled(part, false).Execute();
                var copy = Yaml.DefaultDeserializer.Deserialize<UVoicePart>(Yaml.DefaultSerializer.Serialize(part));
                Assert.False(ClassicLivePitch.IsEnabled(copy));
                ClassicLivePitch.SetEnabled(copy, true).Execute();
                Assert.Equal(settings, ClassicLivePitch.GetSettings(copy));
            }
            Assert.Throws<ArgumentException>(() => ClassicLivePitch.SetSettings(part, legacy with { ModelMix = 101 }));
        }

        [Fact]
        public void CacheKeyIgnoresPencilAndLiveButTracksEditsToOnePhrase() {
            var (project, track, part) = Score();
            ulong[] Keys() => [.. RenderPhrase.FromPart(project, track, part).Select(p => SmartPitchModel.InputKey(p, part.position))];
            var original = Keys();
            part.curves.Add(new UCurve(project.expressions[Expr.PITD]) { xs = [0, 390], ys = [35, -9] });
            ClassicLivePitch.SetSettings(part, SmartPitchSettings.Gentle).Execute();
            Assert.Equal(original, Keys());
            part.notes.First().tone++;
            var edit = Keys();
            Assert.NotEqual(original[0], edit[0]);
            Assert.Equal(original[1], edit[1]);
        }

        [Fact]
        public void PartialModelTakeInterpolatesAcrossLiveSeamOnShiftedRenderGrid() {
            var (project, track, part) = Score();
            var settings = SmartPitch.DefaultsFor(part) with { ModelMix = 100 };
            ClassicLivePitch.SetSettings(part, settings).Execute();
            var first = part.phonemes[0];
            first.preutterDelta = 23;
            first.Validate(new ValidateOptions(), project, track, part, first.Parent);
            var source = PhraseSource.FromPart(project, track, part, part.phraseGeneration);
            var initial = source.BuildPhrases();
            Assert.NotEqual(0, initial[0].leading % UCurve.interval);
            var model = new SmartPitchModel(part, track.Singer, initial, (p, _, _) => Offset(p));
            var job = Job(project, part, model, part.notes.ElementAt(1));
            var batch = Assert.Single(model.PredictLive(source, 0, default));
            var live = batch.Source.BuildPhrases();
            var change = job.Generate().CreateTakeCommand("local");
            change.Execute();
            var saved = PhraseSource.FromPart(project, track, part, 2).WithLivePitch(batch.Predictions).BuildPhrases();
            Assert.Equal(live[0].pitches, saved[0].pitches);
            Assert.Equal(live[1].pitches, saved[1].pitches);
            change.Unexecute();
            Assert.Null(PitchTakes.Active(part));
        }

        [Fact]
        public void ProgressiveBatchesStartNearPlayheadAndReuseUnchangedPhrases() {
            var (project, track, part) = Score();
            var notes = part.notes.ToArray();
            notes[0].ExtendedDuration = notes[0].duration = 320;
            part.phonemes[0].Validate(new ValidateOptions(), project, track, part, notes[0]);
            var source = PhraseSource.FromPart(project, track, part, part.phraseGeneration);
            var phrases = source.BuildPhrases();
            Assert.Equal(3, phrases.Length);
            int calls = 0;
            var model = new SmartPitchModel(part, track.Singer, phrases, (p, _, _) => { calls++; return Offset(p); });
            using var batches = model.PredictLive(source, phrases[1].position + 5, default).GetEnumerator();
            Assert.True(batches.MoveNext());
            Assert.Equal(1, calls);
            Assert.Equal(1, Assert.Single(batches.Current.Updated).Index);
            var first = batches.Current;
            Assert.True(batches.MoveNext());
            Assert.Equal(3, calls);
            Assert.Equal(3, batches.Current.Predictions.Phrases.Count);
            Assert.Single(first.Predictions.Phrases);
            Assert.False(batches.MoveNext());
            var same = new SmartPitchModel(part, track.Singer, phrases, (_, _, _) => throw new InvalidOperationException());
            Assert.False(same.Predict([notes[1].position], ClassicLivePitch.Seed, default).IsEmpty);
        }

        [Fact]
        public void CancellationDuringInferenceDoesNotPublishOrCachePartialResults() {
            var (project, track, part) = Score();
            var source = PhraseSource.FromPart(project, track, part, part.phraseGeneration);
            var original = source.BuildPhrases();
            part.renderPhrases.AddRange(original);
            using var cts = new CancellationTokenSource();
            int calls = 0;
            var model = new SmartPitchModel(part, track.Singer, original, (p, _, _) => {
                if (++calls == 1) cts.Cancel();
                return Offset(p);
            });
            Assert.Throws<OperationCanceledException>(() => model.PredictLive(source, 0, cts.Token).ToArray());
            var retry = Assert.Single(model.PredictLive(source, 0, default));
            Assert.Equal(3, calls);
            Assert.False(model.PublishLive(project, retry, cts.Token));
            Assert.Equal(original, part.renderPhrases);
            Assert.Null(SmartPitchModel.Current(part));
            Assert.Single(PitchTakes.List(part));
        }
    }
}
