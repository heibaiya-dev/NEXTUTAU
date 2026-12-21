using System;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Editing;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Test.Core.Editing {
    public sealed class SmartPitchTest {
        static (UProject, UVoicePart) Phrase() {
            var project = Expr.Create();
            project.tracks[0].RendererSettings.Renderer = new WorldlineRenderer(10);
            var part = new UVoicePart { Duration = 2400, trackNo = 0 };
            part.notes.Add(project.CreateNote(60, 0, 480));
            part.notes.Add(project.CreateNote(60, 480, 480));
            part.notes.Add(project.CreateNote(62, 960, 960));
            project.parts.Add(part);
            return (project, part);
        }

        [Fact]
        public void RepeatNotesHaveADistinctAttackAndPresetsIncreaseDepth() {
            var (project, part) = Phrase();
            var notes = part.notes.ToArray();
            var job = SmartPitch.Prepare(project, part, notes, new SmartPitchSettings(Seed: 42));
            int Attack(SmartPitch.Result pitch, int start) => Enumerable.Range(0, 24)
                .Max(i => Math.Abs(pitch.SampleDeviation(start + i * 5)));
            var gentle = job.WithSettings(SmartPitchSettings.Gentle).Generate();
            var natural = job.Generate();
            var strong = job.WithSettings(SmartPitchSettings.Strong).Generate();
            foreach (var n in notes) {
                Assert.True(Attack(gentle, n.position) < Attack(natural, n.position));
                Assert.True(Attack(natural, n.position) < Attack(strong, n.position));
                Assert.Equal(0, strong.SampleDeviation(n.position));
                Assert.Equal(0, strong.SampleDeviation(n.End - 1));
            }
            Assert.InRange(Attack(natural, 480), 16, 30);
            Assert.InRange(natural.PeakCents, 26, 60);
            Assert.True(natural.PointCount < 180);
            Assert.Equal(0, job.WithSettings(new SmartPitchSettings(Expression: 0)).Generate().GeneratedNotes);
            Assert.Empty(part.curves);
        }

        [Fact]
        public void SamePitchExtensionDoesNotRearticulate() {
            var (project, part) = Phrase();
            var notes = part.notes.ToArray();
            var settings = SmartPitchSettings.Natural with { Seed = 42 };
            int Attack() {
                var pitch = SmartPitch.Prepare(project, part, notes, settings).Generate();
                return Enumerable.Range(480, 45).Max(x => Math.Abs(pitch.SampleDeviation(x)));
            }
            Assert.InRange(Attack(), 14, 25);
            notes[1].lyric = "+~";
            Assert.InRange(Attack(), 0, 2);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(-2)]
        [InlineData(7)]
        [InlineData(-7)]
        public void ConnectedBendsSettlePromptlyInBothDirections(int semitones) {
            var (project, part) = Phrase();
            var notes = part.notes.ToArray();
            var right = notes[^1];
            right.tone = 60 + semitones;
            right.pitch.data[0].Y = -10 * semitones;
            right.PositionMs = project.timeAxis.TickPosToMsPos(right.position);
            var settings = new SmartPitchSettings(Seed: 42);
            var job = SmartPitch.Prepare(project, part, notes, settings);
            int center = right.position;
            double Remaining(SmartPitch.Result pitch, int tick) =>
                -(right.pitch.Sample(project, part, right, tick)!.Value + pitch.SampleDeviation(tick)) * Math.Sign(semitones);
            var natural = job.Generate();
            var slow = job.WithSettings(settings with { Transition = -100 }).Generate();
            var fast = job.WithSettings(settings with { Transition = 100 }).Generate();
            Assert.True(Remaining(fast, center + 15) < Remaining(natural, center + 15));
            Assert.True(Remaining(natural, center + 15) < Remaining(slow, center + 15));
            Assert.True(Remaining(fast, center - 15) > Remaining(natural, center - 15));
            Assert.Equal(0, natural.SampleDeviation(center));
            for (int tick = center + 40; tick <= center + 95; tick += 5)
                Assert.InRange(Remaining(natural, tick), -4, 4);
        }

        [Fact]
        public void SpeedSkipsCustomBendsAndRenderedPitchWithoutBends() {
            var (project, part) = Phrase();
            var notes = part.notes.ToArray();
            bool ChangesWithSpeed() {
                var settings = new SmartPitchSettings(Seed: 42);
                var job = SmartPitch.Prepare(project, part, notes, settings);
                var slow = job.WithSettings(settings with { Transition = -100 }).Generate();
                var fast = job.WithSettings(settings with { Transition = 100 }).Generate();
                return Enumerable.Range(910, 100).Any(tick => slow.SampleDeviation(tick) != fast.SampleDeviation(tick));
            }
            Assert.True(ChangesWithSpeed());
            var last = notes[^1];
            last.pitch.data[1].X = 75;
            Assert.False(ChangesWithSpeed());
            last.pitch.data[1].X = 40;
            last.pitch.snapFirst = false;
            Assert.False(ChangesWithSpeed());
            last.pitch.snapFirst = true;
            var track = project.tracks[0];
            track.RendererSettings.renderer = OpenUtau.Core.Render.Renderers.CLASSIC;
            var graph = ExpressionGraphEdits.CreateDefault("voice", "Voice", track.RendererSettings.renderer, rendersPitch: true);
            project.expressionGraphs = [graph];
            track.ExpressionGraph = graph.id;
            Assert.False(ChangesWithSpeed());
        }

        [Fact]
        public void PreviewMatchesAppliedSamplesAndSkipsProtectedNotes() {
            var (project, part) = Phrase();
            part.curves.Add(new UCurve(project.expressions[Expr.PITD]) { xs = { 0, 60, 479 }, ys = { 0, 7, 0 } });
            var settings = SmartPitchSettings.Strong with { Seed = 18 };
            var job = SmartPitch.Prepare(project, part, part.notes.ToArray(), settings);
            var preview = job.Preview(settings)!;
            var pitch = job.Generate();
            Assert.Equal(1, preview.NoteIndex);
            Assert.Equal(2, job.PreviewCount(false));
            Assert.Equal(3, job.PreviewCount(true));
            Assert.Equal(2, job.Preview(settings, 1)!.NoteIndex);
            Assert.Null(job.Preview(settings, 2));
            Assert.Equal(1, pitch.PreservedNotes);
            Assert.Equal(2, pitch.GeneratedNotes);
            Assert.Equal(7, pitch.SampleDeviation(60));
            Assert.All(preview.Points, p => Assert.Equal(p.Cents, pitch.SampleDeviation(p.Tick)));
            Assert.Equal(0, job.Preview(settings with { ReplaceExisting = true })!.NoteIndex);
            Assert.Equal(0, job.Preview(settings with { Expression = 0 })!.PeakCents);
            Assert.Equal(7, Assert.Single(part.curves).Sample(60));
        }

        [Fact]
        public void TensionConnectsTiesAndReleasesAtTheEndOfThePhrase() {
            var (project, part) = Phrase();
            var notes = part.notes.ToArray();
            var reattack = new SmartTension(project, part, notes).Generate(SmartTensionSettings.Natural);
            notes[1].lyric = "+";
            var job = new SmartTension(project, part, notes);
            var preview = job.Preview(SmartTensionSettings.Natural)!;
            var natural = job.Generate(SmartTensionSettings.Natural);
            var gentle = job.Generate(SmartTensionSettings.Gentle);
            var strong = job.Generate(SmartTensionSettings.Strong);
            Assert.Empty(part.curves);
            Assert.Equal(3, natural.GeneratedNotes);
            Assert.Equal(1, job.PreviewCount(false));
            Assert.Equal(0, natural.Sample(0));
            Assert.Equal(0, natural.Sample(1919));
            Assert.Equal(natural.Sample(479), natural.Sample(480));
            Assert.Equal(natural.Sample(959), natural.Sample(960));
            Assert.True(natural.Sample(525) + 5 < reattack.Sample(525));
            Assert.True(gentle.Sample(45) < natural.Sample(45));
            Assert.True(natural.Sample(45) < strong.Sample(45));
            Assert.True(natural.Sample(1845) < natural.Sample(1100));
            Assert.All(preview.Plot.Points, p => Assert.Equal(p.Cents, natural.Sample(p.Tick)));
            Assert.Throws<OperationCanceledException>(() =>
                job.Generate(SmartTensionSettings.Natural, new System.Threading.CancellationToken(true)));
            Assert.Equal(0, job.Generate(new SmartTensionSettings(Strength: 0)).GeneratedNotes);
        }

        [Fact]
        public void TensionProtectsExistingEditsAndDoesNotBridgeTheSelectionGap() {
            var (project, part) = Phrase();
            var notes = part.notes.ToArray();
            var original = new UCurve(project.expressions[Expr.TENC]) { xs = { 480, 500, 959 }, ys = { 0, 55, 0 } };
            part.curves.Add(original);
            var job = new SmartTension(project, part, notes);
            Assert.Equal(2, job.PreviewCount(false));
            Assert.Equal(1, job.PreviewCount(true));
            var natural = job.Generate(SmartTensionSettings.Natural);
            Assert.Equal(2, natural.GeneratedNotes);
            Assert.Equal(1, natural.PreservedNotes);
            var replace = SmartTensionSettings.Strong with { ReplaceExisting = true };
            Assert.NotEqual(55, job.Generate(replace).Sample(500));
            var selected = new SmartTension(project, part, [notes[0], notes[2]]).Generate(replace);
            for (int x = 480; x < 960; x++) {
                Assert.Equal(original.Sample(x), natural.Sample(x));
                Assert.Equal(original.Sample(x), selected.Sample(x));
            }
            Assert.Same(original, Assert.Single(part.curves));
        }

        [Fact]
        public void TensionUsesTrackDefaultAndRespectsNarrowRanges() {
            var (project, part) = Phrase();
            var desc = project.expressions[Expr.TENC];
            desc.min = -4;
            desc.max = 9;
            desc.defaultValue = 3;
            var job = new SmartTension(project, part, part.notes.ToArray());
            var pitch = job.Generate(SmartTensionSettings.Strong);
            Assert.Equal(3, pitch.Sample(0));
            Assert.Equal(3, pitch.Sample(1919));
            Assert.Equal(9, pitch.Sample(40));
            Assert.All(pitch.Curve!.ys, y => Assert.InRange(y, -4, 9));
        }

        [Fact]
        public void StrongRepeatedSyllablesShareAnArcWithoutPerNoteVibrato() {
            var (project, part) = Phrase();
            part.notes.Clear();
            part.position = 11520;
            int tick = 196;
            foreach (int duration in new[] { 217, 132, 190, 135, 212, 341, 349, 344, 135 }) {
                part.notes.Add(project.CreateNote(62, tick, duration));
                tick += duration;
            }
            var notes = part.notes.ToArray();
            var settings = SmartPitchSettings.Strong with { Seed = 1469248353, ReplaceExisting = true };
            var job = SmartPitch.Prepare(project, part, notes, settings);
            var pitch = job.Generate();
            var dry = job.WithSettings(settings with { Vibrato1 = -100, Vibrato2 = -100 }).Generate();
            Assert.Equal(dry.Curve!.xs, pitch.Curve!.xs);
            Assert.Equal(dry.Curve.ys, pitch.Curve.ys);
            for (int i = 0; i < notes.Length; i++) {
                var preview = job.Preview(settings, i)!;
                Assert.All(preview.Points, point => Assert.Equal(point.Cents, pitch.SampleDeviation(point.Tick)));
                if (i == 0) continue;
                int boundary = notes[i].position;
                Assert.Equal(pitch.SampleDeviation(boundary - 1), pitch.SampleDeviation(boundary));
            }
            Assert.InRange(pitch.PeakCents, 30, 50);
            // 保留起句和收尾，不在每个字上反复下探。排除起句、收尾后只允许一次重音下探。
            int previous = 0, dips = 0;
            for (int t = notes[1].position; t < notes[^1].position; t++) {
                int value = pitch.SampleDeviation(t);
                Assert.InRange(value, -15, 8);
                if (previous >= -2 && value < -2) dips++;
                previous = value;
            }
            Assert.InRange(dips, 0, 1);
            Assert.Empty(part.curves);
        }

        [Fact]
        public void OnlySustainedTailsRespondToVibratoAndTimingUsesMilliseconds() {
            var (project, part) = Phrase();
            part.notes.Clear();
            var note = project.CreateNote(62, 0, 480);
            part.notes.Add(note);
            var settings = new SmartPitchSettings(Seed: 42, Vibrato1: 100, Vibrato2: 100);
            int Difference(int start, int end) {
                var job = SmartPitch.Prepare(project, part, new[] { note }, settings);
                var wet = job.Generate();
                var dry = job.WithSettings(settings with { Vibrato1 = -100, Vibrato2 = -100 }).Generate();
                return Enumerable.Range(start, end - start)
                    .Max(tick => Math.Abs(wet.SampleDeviation(tick) - dry.SampleDeviation(tick)));
            }
            Assert.Equal(0, Difference(0, 480));
            project.tempos[0].bpm = 60;
            project.timeAxis.BuildSegments(project);
            Assert.InRange(Difference(0, 180), 0, 2);
            Assert.InRange(Difference(230, 400), 15, 25);
            Assert.InRange(Difference(440, 480), 0, 2);
            note.vibrato.length = 35;
            Assert.Equal(0, Difference(0, 480));
        }

        [Fact]
        public void ProtectedOrUnselectedSyllablesSplitTheSharedContour() {
            var (project, part) = Phrase();
            part.notes.Clear();
            for (int i = 0; i < 9; i++) part.notes.Add(project.CreateNote(62, 240 * i, 240));
            var notes = part.notes.ToArray();
            var original = new UCurve(project.expressions[Expr.PITD]) {
                xs = { 720, 840, 959 }, ys = { 0, 37, 0 },
            };
            part.curves.Add(original);
            var selected = notes.Where((_, i) => i != 5).ToArray();
            var job = SmartPitch.Prepare(project, part, selected, SmartPitchSettings.Strong with { Seed = 42 });
            var pitch = job.Generate();
            Assert.Equal(1, pitch.PreservedNotes);
            foreach (int i in new[] { 3, 5 }) {
                Assert.Equal(0, pitch.SampleDeviation(notes[i].position - 1));
                Assert.Equal(0, pitch.SampleDeviation(notes[i].End));
                for (int x = notes[i].position; x < notes[i].End; x++)
                    Assert.Equal(original.Sample(x), pitch.SampleDeviation(x));
            }
            Assert.Same(original, Assert.Single(part.curves));
        }

        [Fact]
        public void TinyNotesKeepTheOriginalSlideEvenAtMaximumSpeed() {
            var (project, part) = Phrase();
            part.notes.Clear();
            part.notes.Add(project.CreateNote(60, 0, 10));
            part.notes.Add(project.CreateNote(72, 10, 10));
            part.notes.Add(project.CreateNote(54, 20, 10));
            var settings = SmartPitchSettings.Strong with { Seed = 42, Transition = 100 };
            var pitch = SmartPitch.Prepare(project, part, part.notes.ToArray(), settings).Generate();
            Assert.Equal(0, pitch.GeneratedNotes);
            Assert.Equal(0, pitch.PeakCents);
            Assert.Empty(part.curves);
        }

        [Fact]
        public void LongNotePreviewMatchesSavedPointsAndCustomTailsStayClear() {
            var (project, part) = Phrase();
            part.Duration = 6000;
            var note = part.notes.Last();
            note.duration = 4800;
            var loud = new SmartPitchSettings(Seed: 24, Vibrato1: 100, Vibrato2: 100);
            var job = SmartPitch.Prepare(project, part, new[] { note }, loud);
            var preview = job.Preview(loud)!;
            var pitch = job.Generate();
            Assert.True(preview.Excerpt);
            Assert.All(preview.Points, p => Assert.Equal(p.Cents, pitch.SampleDeviation(p.Tick)));
            note.pitch.AddPoint(new PitchPoint(4400, 3));
            note.pitch.AddPoint(new PitchPoint(4900, 0));
            job = SmartPitch.Prepare(project, part, new[] { note }, loud);
            var preserved = job.Generate();
            var dry = job.WithSettings(loud with { Vibrato1 = -100, Vibrato2 = -100 }).Generate();
            Assert.Equal(dry.Curve!.xs, preserved.Curve!.xs);
            Assert.Equal(dry.Curve.ys, preserved.Curve.ys);
            Assert.Equal(4, note.pitch.data.Count);
        }

        [Fact]
        public void ZeroExpressionDoesNotEraseAuthoredDeviationsInReplaceMode() {
            var (project, part) = Phrase();
            var original = new UCurve(project.expressions[Expr.PITD]) {
                xs = { 0, 80, 479 }, ys = { 0, 40, 0 },
            };
            part.curves.Add(original);
            var pitch = SmartPitch.Prepare(project, part, part.notes.ToArray(),
                new SmartPitchSettings(Expression: 0, Seed: 12, ReplaceExisting: true)).Generate();
            Assert.Equal(0, pitch.GeneratedNotes);
            Assert.Equal(40, pitch.SampleDeviation(80));
            Assert.Null(pitch.Curve);
            Assert.Same(original, Assert.Single(part.curves));
        }

        [Fact]
        public void ExistingVibratoSuppressesBothGeneratedOscillators() {
            var (project, part) = Phrase();
            var note = part.notes.Last();
            note.vibrato.length = 45;
            var loud = new SmartPitchSettings(Seed: 24, Vibrato1: 100, Vibrato2: 100);
            var job = SmartPitch.Prepare(project, part, new[] { note }, loud);
            var a = job.Generate();
            var b = job.WithSettings(loud with { Vibrato1 = -100, Vibrato2 = -100 }).Generate();
            Assert.Equal(a.Curve!.xs, b.Curve!.xs);
            Assert.Equal(a.Curve.ys, b.Curve.ys);
        }

        [Fact]
        public void TrimmedErasedGapsAndUnselectedRestStayEmptyAcrossAdjacentShapes() {
            var (project, _) = Phrase();
            var desc = project.expressions[Expr.PITD];
            var original = new UCurve(desc) {
                xs = { 20, 160, 340, 380 }, ys = { 40, -14, -14, 35 }, breaks = { 60, 320 },
            };
            var result = ExpressionCurveEdit.OverlayShapes(desc, original, new[] {
                new ExpressionCurveShape(40, 80, new[] { (40, 1), (79, 26) }),
                new ExpressionCurveShape(80, 90, new[] { (80, -5), (89, 6) }),
                new ExpressionCurveShape(230, 253, new[] { (230, 9), (252, -2) }),
                new ExpressionCurveShape(490, 492, new[] { (490, 17), (491, 2) }),
            }, 0);
            Assert.Equal(26, result.Sample(79));
            Assert.Equal(-5, result.Sample(80));
            Assert.Equal(6, result.Sample(89));
            Assert.Equal(-2, result.Sample(252));
            Assert.Equal(result.xs.Count, result.xs.Distinct().Count());
            Assert.True(result.xs.SequenceEqual(result.xs.Order()));
            for (int x = -10; x < 530; x++) {
                if (x is >= 40 and < 90 or >= 230 and < 253 or >= 490 and < 492) continue;
                Assert.Equal(original.Sample(x), result.Sample(x));
            }
        }

        [Fact]
        public void ClippedRampsPreserveEveryOutsideTickAndSequentialReadsMatchTheEditor() {
            var (project, _) = Phrase();
            var desc = project.expressions[Expr.PITD];
            var original = new UCurve(desc) {
                xs = { 10, 123, 350, 3333, 4000 }, ys = { -33, 57, 21, 28, -25 }, breaks = { 220 },
            };
            var shapes = new[] {
                new ExpressionCurveShape(24, 39, new[] { (24, 8), (38, 1) }),
                new ExpressionCurveShape(45, 85, new[] { (45, 2), (84, 3) }),
                new ExpressionCurveShape(170, 225, new[] { (170, 0), (224, 4) }),
                new ExpressionCurveShape(871, 1910, new[] { (871, 15), (1909, 7) }),
            };
            var result = ExpressionCurveEdit.OverlayShapes(desc, original, shapes, 7);
            foreach (int start in new[] { -80, 12, 110, 241, 755, 3900, 4000 }) {
                foreach (var curve in new[] { original, result }) {
                    var reader = new PitchCurveReader(curve.xs.ToArray(), curve.ys.ToArray(), curve.breaks.ToArray(), 7, start);
                    for (int x = start; x < 4100; x += 5) Assert.Equal(curve.Sample(x, 7), reader.Sample(x));
                }
            }
            for (int x = -80; x < 4100; x++) {
                if (!shapes.Any(s => x >= s.Start && x < s.End)) Assert.Equal(original.Sample(x, 7), result.Sample(x, 7));
            }
            Assert.True(result.xs.Count < 150);
        }

        [Fact]
        public void ReportsOnlyActiveOverridesInTheSelectedRange() {
            var (project, part) = Phrase();
            var track = project.tracks[0];
            string renderer = OpenUtau.Core.Render.Renderers.CLASSIC;
            track.RendererSettings.renderer = renderer;
            var graph = ExpressionGraphEdits.CreateDefault("voice", "Voice", renderer, rendersPitch: false);
            project.expressionGraphs = [graph];
            track.ExpressionGraph = graph.id;
            var mask = new UMaskedCurve(Expr.PITO);
            mask.Set(0, 6000, 30, 6000);
            part.maskedCurves.Add(mask);
            PitchPlaybackHint Hint(UNote n) =>
                SmartPitch.Prepare(project, part, new[] { n }, new SmartPitchSettings()).PlaybackHint;
            Assert.Equal(PitchPlaybackHint.Override, Hint(part.notes.First()));
            Assert.Equal(PitchPlaybackHint.None, Hint(part.notes.Last()));
            graph.nodes.Single(n => n.GetString("abbr") == Expr.PITD).Set("abbr", Expr.DYN);
            Assert.Equal(PitchPlaybackHint.Disconnected, Hint(part.notes.First()));
        }

        [Theory]
        [InlineData("-2^2+2^3^2", 508)]
        [InlineData("p * 1.4", -28)]
        [InlineData("p + 30 * sin(tau * t)", 10)]
        [InlineData("clamp(lerp(-80,40,t),-40,40)", -40)]
        [InlineData("100 * smoothstep(0,.5,t)", 50)]
        [InlineData("ms + s + duration + tick + base", 273.25)]
        [InlineData("max(1e-2,min(3,abs(-5)))", 3)]
        public void FormulaMathAndUnits(string formula, double expected) {
            var sample = new PitchSample(.25, .25, 1, 20, -20, 2);
            Assert.Equal(expected, new PitchFormula(formula).Evaluate(sample), 8);
        }

        [Theory]
        [InlineData(0, 3, 60.25, 10.25)]
        [InlineData(1, 3, 60.5, 20.5)]
        [InlineData(2, 3, 63.0, 33)]
        [InlineData(0, 1, 62.0, 12)]
        public void FormulaCanShapeTheWholeSelection(int i, int n, double tone, double expected) {
            var formula = new PitchFormula("lerp(10,30,i/max(1,n-1)) + tone - 60");
            var sample = new PitchSample(.5, .25, .5, 100, 0, 0, i, n, tone);
            Assert.Equal(expected, formula.Evaluate(sample), 8);
            Assert.Throws<ArgumentException>(() => formula.Evaluate(sample with { Tone = null }));
        }

        [Theory]
        [InlineData("1/(t-.25)")]
        [InlineData("sqrt(-1)")]
        [InlineData("clamp(exp(1000),0,100)")]
        [InlineData("1e999")]
        [InlineData("System.Math.Sin(t)")]
        [InlineData("p; p = 30")]
        [InlineData("sin(t,7)")]
        [InlineData("t + ")]
        [InlineData("((((((((((((((((((((((((((((t))))))))))))))))))))))))))))")]
        public void RejectsInvalidOrUnboundedFormulas(string formula) {
            Assert.Throws<ArgumentException>(() => new PitchFormula(formula).Evaluate(new PitchSample(.25, 0, 1, 0, 0, 0)));
        }
    }
}
