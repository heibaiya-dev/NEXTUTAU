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
