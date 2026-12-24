using System.Linq;
using Xunit;

namespace OpenUtau.Core.Ustx {
    public class UMaskedCurveTest {
        [Fact]
        public void MaskedCurvesHaveValuesOnlyWhereSet() {
            var curve = new UMaskedCurve("pito");
            Assert.False(curve.TrySample(0, out _));
            // A line from 6000 at tick 0 to 6100 at tick 20: five grid values, one run.
            curve.Set(0, 6000, 20, 6100);
            Assert.Equal(new[] { 6000f, 6025f, 6050f, 6075f, 6100f }, Assert.Single(curve.runs).ys);
            Assert.True(curve.TrySample(7, out float y));
            Assert.Equal(6035f, y);
            Assert.False(curve.TrySample(21, out _));
            // A second line apart from the first is a second run, with no values between them.
            curve.Set(100, 6200, 100, 6200);
            Assert.Equal(2, curve.runs.Count);
            Assert.False(curve.TrySample(60, out _));
            // Clearing splits a run; setting values joins runs that become consecutive.
            curve.Clear(8, 12);
            Assert.Equal(new[] { (0, 2), (15, 2), (100, 1) }, curve.runs.Select(r => (r.x, r.ys.Length)));
            curve.SetValues(new[] { (10, 1f) });
            Assert.Equal(new[] { 6000f, 6025f, 1f, 6075f, 6100f }, curve.runs[0].ys);
        }

        [Fact]
        public void MaskedCurveCommandsAreUndoable() {
            var part = new UVoicePart();
            var set = new SetMaskedCurveCommand(part, "pito", 0, 6000, 10, 6000);
            set.Execute();
            Assert.Equal(3, part.maskedCurves.Single().runs.Single().ys.Length);
            var clear = new ClearMaskedCurveCommand(part, "pito", 0, 10);
            clear.Execute();
            // A curve without values isn't kept.
            Assert.Empty(part.maskedCurves);
            clear.Unexecute();
            Assert.Equal(3, part.maskedCurves.Single().runs.Single().ys.Length);
            set.Unexecute();
            Assert.Empty(part.maskedCurves);
        }

        [Fact]
        public void OverrideStrokeOnlyTouchesTheDrawnSamplesAndUndoesInReverse() {
            var part = new UVoicePart();
            var curve = new UMaskedCurve("pito");
            var samples = Enumerable.Repeat(6000f, 50000).ToArray();
            curve.runs.Add(new UMaskedRun { x = 0, ys = samples });
            part.maskedCurves.Add(curve);
            var commands = Enumerable.Range(0, 120)
                .Select(i => new SetMaskedCurveCommand(part, "pito", i * 5, 6100 + i, i * 5 + 5, 6200 + i))
                .ToArray();
            foreach (var command in commands) command.Execute();
            Assert.Same(samples, Assert.Single(curve.runs).ys);
            Assert.Equal(6101, samples[1]);
            Assert.Equal(6319, samples[120]);
            Assert.Equal(6000, samples[121]);
            foreach (var command in commands.Reverse()) command.Unexecute();
            Assert.Same(samples, Assert.Single(curve.runs).ys);
            Assert.Equal(Enumerable.Repeat(6000f, samples.Length), samples);
        }

        [Fact]
        public void OverrideStrokeRestoresGapsAfterClippingJoiningAndDoublingBack() {
            var part = new UVoicePart { Duration = 100 };
            var expected = new UMaskedCurve("pito");
            expected.SetValues([(0, 10f), (5, 15f), (15, 20f), (20, 25f), (45, 30f), (125, 35f)]);
            part.maskedCurves.Add(expected.Clone());
            var history = new System.Collections.Generic.List<(SetMaskedCurveCommand command, UMaskedCurve before)>();
            void Check(UMaskedCurve reference) {
                var actual = Assert.Single(part.maskedCurves);
                Assert.Equal(reference.runs.Select(r => r.x), actual.runs.Select(r => r.x));
                Assert.Equal(reference.runs.SelectMany(r => r.ys), actual.runs.SelectMany(r => r.ys));
            }
            void Draw(int x0, float y0, int x1, float y1) {
                var cmd = new SetMaskedCurveCommand(part, "pito", x0, y0, x1, y1, withinPart: true);
                history.Add((cmd, expected.Clone()));
                cmd.Execute();
                double a = y0, b = y1;
                if (part.ClipToPart(ref x0, ref a, ref x1, ref b)) expected.Set(x0, (float)a, x1, (float)b);
                Check(expected);
            }
            Draw(9, 55, 11, 56);   // A single grid point joins two runs. The last y wins.
            Draw(53, 38, 18, 42);  // Draw backwards through a gap and part of each run.
            Draw(-20, 5, 8, 90);
            Draw(120, 99, 79, 12);
            Draw(120, 1, 130, 2);  // Entirely outside. Preserve the old point at 125.
            var random = new System.Random(917);
            for (int i = 0; i < 100; ++i) {
                int x = random.Next(-20, 120);
                Draw(x, random.NextSingle(), x + random.Next(-18, 19), random.NextSingle());
            }
            for (int i = history.Count - 1; i >= 0; --i) {
                history[i].command.Unexecute();
                Check(history[i].before);
            }
            foreach (var (command, _) in history) command.Execute();
            Check(expected);
        }

        [Fact]
        public void OverrideUndoRestoresAnExistingEmptyCurveAndUnsortedRuns() {
            var part = new UVoicePart();
            var original = new UMaskedCurve("pito");
            part.maskedCurves.Add(original);
            var command = new SetMaskedCurveCommand(part, "pito", 0, 6000, 20, 6200);
            command.Execute();
            command.Unexecute();
            Assert.Empty(Assert.Single(part.maskedCurves).runs);
            original.runs.Add(new UMaskedRun { x = 15, ys = [6500] });
            original.runs.Add(new UMaskedRun { x = 5, ys = [6400] });
            command.Execute();
            Assert.Equal(5, Assert.Single(original.runs).ys.Length);
            command.Unexecute();
            Assert.Equal(new[] { 15, 5 }, original.runs.Select(r => r.x));
            Assert.Equal(new[] { 6500f, 6400f }, original.runs.SelectMany(r => r.ys));
        }

        [Fact]
        public void OverrideOnAnOffGridSplitKeepsOriginalTicksThroughUndoAndRedo() {
            var source = new UVoicePart();
            var initial = new UMaskedCurve("pito");
            initial.Set(0, 6000, 15, 6300);
            source.maskedCurves.Add(initial);
            var right = new UVoicePart { Duration = 100, maskedCurves = Editing.PitchTakes.SplitMasks(source, 3, true) };
            var expected = Assert.Single(right.maskedCurves).Clone();
            Assert.Equal(-3, Assert.Single(expected.runs).x);

            var point = new SetMaskedCurveCommand(right, "pito", 5, 6100, 5, 6400, withinPart: true);
            point.Execute();
            var single = Assert.Single(right.maskedCurves).ToSteps();
            Assert.Equal(new[] { -3, 2, 5, 7, 12 }, single.Keys);
            Assert.Equal(6100, single[2]);
            Assert.Equal(6400, single[5]);
            var back = new SetMaskedCurveCommand(right, "pito", 11, 6500, 0, 5990, withinPart: true);
            back.Execute();
            expected.Set(5, 6100, 5, 6400);
            expected.Set(11, 6500, 0, 5990);
            Assert.Equal(expected.ToSteps(), Assert.Single(right.maskedCurves).ToSteps());
            back.Unexecute();
            Assert.Equal(single, Assert.Single(right.maskedCurves).ToSteps());
            point.Unexecute();
            var restored = Assert.Single(Assert.Single(right.maskedCurves).runs);
            Assert.Equal(-3, restored.x);
            Assert.Equal(new[] { 6000f, 6100f, 6200f, 6300f }, restored.ys);
            point.Execute();
            back.Execute();
            Assert.Equal(expected.ToSteps(), Assert.Single(right.maskedCurves).ToSteps());
        }

        [Fact]
        public void PartsKeepTheirMaskedCurves() {
            var part = new UVoicePart();
            part.maskedCurves.Add(new UMaskedCurve("rpit"));
            part.maskedCurves[0].SetValues(new[] { (960, 6000.25f), (965, 6010.5f) });
            var yaml = Yaml.DefaultSerializer.Serialize(part);
            Assert.Contains("{x: 960, ys: [6000.25, 6010.5]}", yaml);
            var read = Yaml.DefaultDeserializer.Deserialize<UVoicePart>(yaml).maskedCurves.Single();
            Assert.Equal("rpit", read.abbr);
            Assert.Equal(new[] { 6000.25f, 6010.5f }, read.runs.Single().ys);
            Assert.Equal(1, part.Clone() is UVoicePart copy ? copy.maskedCurves.Count : 0);
        }
    }
}
