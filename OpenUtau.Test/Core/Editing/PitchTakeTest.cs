using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Classic;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Test.Core.Editing {
    public sealed class PitchTakeTest {
        private static (UProject, UVoicePart) Score() {
            var project = Expr.Create();
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var part = new UVoicePart { trackNo = 0, position = 960, Duration = 2400 };
            project.parts.Add(part);
            for (int i = 0; i < 4; ++i) part.notes.Add(project.CreateNote(60 + i, i * 480, 480));
            return (project, part);
        }

        [Theory]
        [InlineData("worldline", true)]
        [InlineData("hifisampler", true)]
        [InlineData("external.exe", false)]
        public void ClassicChecksTheActualResampler(string name, bool expected) {
            var (project, part) = Score();
            var track = project.tracks[0];
            track.RendererSettings.Renderer = new ClassicRenderer();
            track.RendererSettings.resampler = name;
            var caps = PitchCapabilities.For(project, track);
            Assert.True(caps.SupportsPitd && caps.ClassicPreview);
            Assert.False(caps.ModelPitch);
            Assert.Equal(expected, caps.SupportsTenc);
            if (!expected) {
                var error = Assert.Throws<ArgumentException>(() => new SmartTension(project, part, part.notes.ToArray()));
                Assert.Equal(PitchCapabilities.ExternalHint, error.Message);
                Assert.Empty(part.curves);
            }
            track.RendererSettings.Renderer = new WorldlineRenderer(10);
            Assert.True(PitchCapabilities.For(project, track).SupportsTenc);
        }

        [Fact]
        public void LocalRetakeKeepsUnselectedNotesManualPitchAndOtherMasks() {
            var (project, part) = Score();
            var manual = new UCurve(project.expressions[Expr.PITD]) { xs = [0, 130, 1440], ys = [0, 43, 0], breaks = [300] };
            part.curves.Add(manual);
            var overridePitch = new UMaskedCurve(Expr.PITO);
            overridePitch.Set(240, 6010, 315, 6030);
            part.maskedCurves.Add(overridePitch);
            var notes = part.notes.ToArray();
            var original = SmartPitch.Prepare(project, part, notes,
                SmartPitchSettings.Gentle with { Seed = 3, ReplaceExisting = true }).Generate();
            Assert.Equal(4, original.GeneratedNotes);
            var first = original.CreateTakeCommand("local");
            first.Execute();
            var prior = PitchTakes.Active(part)!;
            var repeat = SmartPitch.Prepare(project, part, notes,
                SmartPitchSettings.Gentle with { Seed = 3, ReplaceExisting = true }).Generate();
            Assert.Equal(0, repeat.GeneratedNotes);
            var second = SmartPitch.Prepare(project, part, [notes[0], notes[2]],
                SmartPitchSettings.Strong with { Seed = 5, ReplaceExisting = true }).Generate().CreateTakeCommand("retake");
            second.Execute();
            var now = PitchTakes.Active(part)!;
            Assert.Equal(3, PitchTakes.List(part).Count);
            Assert.Equal(2, Assert.Single(PitchTakes.List(part).Where(t => t.Active)).Id);
            foreach (var note in new[] { notes[1], notes[3] }) {
                for (int tick = note.position; tick < note.End; ++tick) {
                    Assert.Equal(prior.TrySample(tick, out float old), now.TrySample(tick, out float current));
                    Assert.Equal(old, current);
                }
            }
            Assert.Contains(now.ToSteps(), p => p.Key is > 0 and < 480 && prior.TrySample(p.Key, out float old) && old != p.Value);
            Assert.Contains(now.ToSteps(), p => p.Key is > 960 and < 1440 && prior.TrySample(p.Key, out float old) && old != p.Value);
            Assert.Same(manual, Assert.Single(part.curves));
            Assert.Equal(43, manual.Sample(130));
            Assert.Same(overridePitch, part.maskedCurves[0]);
            second.Unexecute();
            Assert.Same(prior, PitchTakes.Active(part));
            first.Unexecute();
            Assert.Null(PitchTakes.Active(part));
            Assert.Same(overridePitch, Assert.Single(part.maskedCurves));
            first.Execute();
            second.Execute();
            Assert.Same(now, PitchTakes.Active(part));
        }

        [Fact]
        public void EdgesAreStableAtSubGridPositionsAndCancellationIsAtomic() {
            var basis = new UMaskedCurve();
            basis.Set(0, 17, 400, -12);
            var result = PitchTakes.Overlay(basis, [(117, 202), (21, 86), (51, 93)], _ => 88)!;
            for (int t = 0; t <= 400; ++t) {
                if (t is >= 21 and < 93 or >= 117 and < 202) continue;
                Assert.True(basis.TrySample(t, out float a) && result.TrySample(t, out _));
                result.TrySample(t, out float b);
                Assert.Equal(a, b);
            }
            Assert.True(result.TrySample(55, out float v));
            Assert.Equal(88, v);
            using var cancel = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() => PitchTakes.Overlay(basis, [(0, 400)], x => {
                if (x == 70) cancel.Cancel();
                return 80;
            }, cancel.Token));
            Assert.True(basis.TrySample(55, out float preserved));
            Assert.NotEqual(v, preserved);
        }

        [Fact]
        public void ReadOnlyPreviewFollowsRenderedVibratoBendsAndPencilWithoutWriting() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture(new ClassicRenderer());
            var manual = part.curves.Single(c => c.abbr == Expr.PITD);
            var phrase = RenderPhrase.FromPart(project, track, part)[0];
            Assert.True(part.notes.First().vibrato.length > 0);
            Assert.True(part.notes.First().pitch.data.Count > 1);
            var frozen = phrase.pitches.ToArray();
            var offsets = new UMaskedCurve();
            offsets.Set(0, 25.5f, 480, -11);
            var add = PitchTakes.Create(part, offsets, 5, "local", 0);
            float[] scratch = [];
            void CompareToRebuild() {
                var live = new ClassicPitchPreview(project, part);
                var expected = RenderPhrase.FromPart(project, track, part)[0];
                var samples = live.Read(phrase, 2, phrase.pitches.Length - 3, ref scratch);
                for (int i = 2; i < phrase.pitches.Length - 3; ++i) Assert.Equal(expected.pitches[i], samples[i]);
                Assert.Equal(frozen, phrase.pitches);
                Assert.Same(manual, part.curves.Single(c => c.abbr == Expr.PITD));
            }
            CompareToRebuild();
            add.Execute();
            CompareToRebuild();
            Assert.NotEqual(phrase.hash, RenderPhrase.FromPart(project, track, part)[0].hash);
            manual.ys[0] = 33;
            manual.breaks.Add(270);
            CompareToRebuild();
            Assert.Equal(33, manual.ys[0]);
            add.Unexecute();
            CompareToRebuild();
            Assert.Empty(part.maskedCurves);
        }

        [Fact]
        public void BorrowedAttackOnlyRepairsBriefExtremeDropsAtTheFirstVoicedEdge() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture(new ClassicRenderer());
            var phrase = RenderPhrase.FromPart(project, track, part)[0];
            int origin = phrase.position - part.position;
            float center = phrase.notes[0].adjustedTone * 100;
            var frames = Enumerable.Range(0, 45).Select(i => (x: i * 5, y: center - Math.Max(0, 1100 - 50 * i))).ToList();
            var normal = frames.Select(f => (f.x, y: Math.Max(f.y, center - 230))).ToList();
            var persistent = frames.Select(f => (f.x, y: center - 800)).ToList();
            var middle = frames.Select(f => (x: f.x + 120, f.y)).ToList();
            var gap = frames.Where(f => f.x != 45).ToList();
            foreach (var keep in new[] { normal, persistent, middle, gap }) {
                var expected = keep.ToArray();
                LoadRenderedPitch.RepairBorrowedAttack(phrase, origin, keep);
                Assert.Equal(expected, keep);
            }
            LoadRenderedPitch.RepairBorrowedAttack(phrase, origin, frames);
            Assert.All(frames, frame => Assert.InRange(frame.y, center - 90, center + 90));
            Assert.Equal(center, frames[^1].y);
        }

        [Fact]
        public void TrimAndNonGridSplitKeepAbsolutePositionAndAllowAnotherRetake() {
            var (project, part) = Score();
            var curve = new UMaskedCurve();
            curve.Set(0, 23, 960, -11);
            PitchTakes.Create(part, curve, 9, "local", 0).Execute();
            var trim = new OpenUtau.Core.ResizeVoicePartCommand(project, part, 17, true);
            trim.Execute();
            var shifted = PitchTakes.Active(part)!;
            Assert.True(shifted.TrySample(17, out float start));
            Assert.Equal(23f, start);
            var retaken = PitchTakes.Overlay(shifted, [(430, 550)], _ => 58)!;
            Assert.True(retaken.TrySample(443, out float changed));
            Assert.Equal(58f, changed);
            Assert.True(retaken.TrySample(17, out start));
            Assert.Equal(23f, start);
            trim.Unexecute();
            var left = new UVoicePart { position = part.position, Duration = 483, maskedCurves = PitchTakes.SplitMasks(part, 483, false) };
            var right = new UVoicePart { position = part.position + 483, Duration = 1437, maskedCurves = PitchTakes.SplitMasks(part, 483, true) };
            var merged = Assert.Single(PitchTakes.MergeVersions([left, right], left.position));
            for (int t = 0; t <= 960; ++t) {
                var half = PitchTakes.Active(t < 483 ? left : right)!;
                Assert.True(half.TrySample(t < 483 ? t : t - 483, out float cropped));
                Assert.True(curve.TrySample(t, out float expected));
                Assert.True(merged.TrySample(t, out float combined));
                Assert.Equal(expected, cropped);
                Assert.Equal(expected, combined);
            }
        }

        [Fact]
        public void MergeOfDifferentActiveTakesHasOneCurrentPerformance() {
            var left = new UVoicePart { position = 100, Duration = 480 };
            var right = new UVoicePart { position = 700, Duration = 480 };
            void Add(UVoicePart target, int seed, int amount) {
                var delta = new UMaskedCurve();
                delta.Set(0, amount, 475, amount);
                PitchTakes.Create(target, delta, seed, "local", 0).Execute();
            }
            Add(left, 34, 35);
            Add(right, 101, 38);
            Add(right, 90, -32);
            var merged = new UVoicePart { maskedCurves = PitchTakes.MergeVersions([right, left], left.position) };
            var current = Assert.Single(PitchTakes.List(merged), v => v.Active);
            Assert.Equal("mix", current.Source);
            Assert.Equal(3, current.Id);
            var active = PitchTakes.Active(merged)!;
            Assert.True(active.TrySample(440, out float a));
            Assert.True(active.TrySample(640, out float b));
            Assert.Equal(35, a);
            Assert.Equal(-32, b);
            Assert.False(active.TrySample(540, out _));
        }

        [Fact]
        public void ModelAbsolutePitchSubtractsOnlyTheOriginalBasis() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture(new ClassicRenderer());
            var offsets = new UMaskedCurve();
            offsets.Set(0, 53, 480, 53);
            PitchTakes.Create(part, offsets, 2, "local", 0).Execute();
            var phrase = RenderPhrase.FromPart(project, track, part)[0];
            int origin = phrase.position - part.position;
            int start = origin - phrase.leading;
            int index = (100 - start) / 5;
            int tick = start + index * 5;
            var values = new List<(int, float)> {
                (tick, phrase.pitchWithoutVersion[index] + 14), (tick + 5, float.NaN),
                (start - 40, 6300), (tick + 10, 50000)
            };
            var output = new Dictionary<int, float>();
            LoadRenderedPitch.CollectTakeOffsets(phrase, origin, values, 0, output, -1200, 1200);
            Assert.Equal(2, output.Count);
            Assert.Equal(14, output[tick]);
            Assert.Equal(1200, output[tick + 10]);
        }
    }
}
