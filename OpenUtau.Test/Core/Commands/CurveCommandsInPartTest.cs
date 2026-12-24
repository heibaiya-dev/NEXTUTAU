using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;
using Ustx = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Test.Core.Commands {
    // The piano roll shows the track around the open part, so curve edits can be drawn outside it.
    public class CurveCommandsInPartTest {
        static (UProject project, UVoicePart part) Part() {
            var project = Ustx.Create();
            var part = new UVoicePart { trackNo = 0, position = 1920, Duration = 1920 };
            project.parts.Add(part);
            return (project, part);
        }

        [Fact]
        public void CurveLineOutsideThePartIsDropped() {
            var (project, part) = Part();
            new SetCurveCommand(project, part, Ustx.DYN, -480, 10, -960, 10, withinPart: true).Execute();
            new SetCurveCommand(project, part, Ustx.DYN, 2400, 10, 2880, 10, withinPart: true).Execute();
            var curve = part.curves.FirstOrDefault(c => c.abbr == Ustx.DYN);
            Assert.True(curve == null || curve.xs.Count == 0);
        }

        // Within the part, but for the point UCurve.Set keeps one step beside a value to hold its neighbours.
        static void AssertInPart(UCurve curve, UVoicePart part) =>
            Assert.All(curve.xs, x => Assert.InRange(x, -UCurve.interval, part.Duration + UCurve.interval));

        [Fact]
        public void CurveLineIsCutAtThePartEdges() {
            var (project, part) = Part();
            // From 20 at -480 to -20 at 480: it crosses the part start at 0 with value 0.
            new SetCurveCommand(project, part, Ustx.DYN, 480, -20, -480, 20, withinPart: true).Execute();
            var curve = part.curves.Single(c => c.abbr == Ustx.DYN);
            AssertInPart(curve, part);
            Assert.Equal(0, curve.Sample(0));
            Assert.Equal(-20, curve.Sample(480));

            new SetCurveCommand(project, part, Ustx.DYN, part.Duration + 480, 10, part.Duration - 480, 10, withinPart: true).Execute();
            AssertInPart(curve, part);
            Assert.Equal(10, curve.Sample(part.Duration));
        }

        [Fact]
        public void OtherWritersKeepWritingAnywhere() {
            var (project, part) = Part();
            new SetCurveCommand(project, part, Ustx.DYN, -480, 10, -960, 10).Execute();
            Assert.Contains(part.curves.Single(c => c.abbr == Ustx.DYN).xs, x => x < 0);
            new SetMaskedCurveCommand(part, Ustx.PITO, -960, 6000, -480, 6000).Execute();
            Assert.True(part.maskedCurves.Single(c => c.abbr == Ustx.PITO).TrySample(-720, out _));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BrushMatchesIndividualPointsBeforeAndAfterMerge(bool trackOverride) {
            var (project, part) = Part();
            var descriptor = project.expressions[Ustx.PITD];
            descriptor.min = -90;
            descriptor.max = 120;
            descriptor.CustomDefaultValue = 23;
            if (trackOverride) project.tracks[0].ExpressionDefaultOverrides = new() { [Ustx.PITD] = -33.75f };
            int baseline = trackOverride ? -34 : 23;
            var original = new UCurve(descriptor) { xs = [30, 80, 1800], ys = [25, 80, 20], breaks = [60, 900] };
            part.curves.Add(original.Clone());
            var reference = new UVoicePart { Duration = part.Duration, curves = [original.Clone()] };
            var group = new UCommandGroup("command.pitch.edit", false);
            var individual = new UCommandGroup("command.pitch.edit", false);
            void Check(UCurve expected) {
                var curve = Assert.Single(part.curves);
                Assert.Equal(expected.xs, curve.xs);
                Assert.Equal(expected.ys, curve.ys);
                Assert.Equal(expected.breaks, curve.breaks);
            }
            void Draw(params (int x, int y)[] points) {
                var brush = new SetCurveCommand(project, part, Ustx.PITD, points, withinPart: true);
                group.Commands.Add(brush);
                brush.Execute();
                foreach (var (x, y) in points) {
                    var point = new SetCurveCommand(project, reference, Ustx.PITD, x, y, x, y, withinPart: true);
                    individual.Commands.Add(point);
                    point.Execute();
                }
                Check(reference.curves.Single());
            }
            Draw((-5, 40), (0, -500), (5, 400), (60, 10));
            Assert.Equal(baseline, part.curves[0].Sample(-5));
            Assert.Equal(-90, part.curves[0].Sample(0));
            Assert.Equal(120, part.curves[0].Sample(5));
            Draw((65, 50), (60, 40), (55, 30), (60, 20));
            Draw((1915, 70), (1920, 80), (1925, 90));
            Assert.Equal(baseline, part.curves[0].Sample(1925));
            Assert.Equal(new[] { 900 }, part.curves[0].breaks);
            individual.Merge();
            group.Merge();
            var merged = Assert.IsType<MergedSetCurveCommand>(Assert.Single(group.Commands));
            Check(reference.curves.Single());
            merged.Unexecute();
            Check(original);
            merged.Execute();
            Check(reference.curves.Single());
        }

        [Fact]
        public void BrushOutsideThePartCreatesNoCurve() {
            var (project, part) = Part();
            var command = new SetCurveCommand(project, part, Ustx.PITD, [(-5, 10), (1925, 20)], withinPart: true);
            command.Execute();
            Assert.Empty(part.curves);
            command.Unexecute();
            Assert.Empty(part.curves);
        }

        [Fact]
        public void MaskedCurveEditsStayInThePart() {
            var (project, part) = Part();
            new SetMaskedCurveCommand(part, Ustx.PITO, -960, 6000, -480, 6000, withinPart: true).Execute();
            Assert.DoesNotContain(part.maskedCurves, c => c.abbr == Ustx.PITO);

            new SetMaskedCurveCommand(part, Ustx.PITO, -480, 6000, 480, 6000, withinPart: true).Execute();
            var curve = part.maskedCurves.Single(c => c.abbr == Ustx.PITO);
            Assert.False(curve.TrySample(-240, out _));
            Assert.True(curve.TrySample(240, out float value));
            Assert.Equal(6000, value);

            new SetMaskedCurveValuesCommand(part, Ustx.PITO, new[] { (-120, 5000f), (part.Duration + 120, 5000f) }, withinPart: true).Execute();
            Assert.False(curve.TrySample(-120, out _));
            Assert.False(curve.TrySample(part.Duration + 120, out _));
        }
    }
}
