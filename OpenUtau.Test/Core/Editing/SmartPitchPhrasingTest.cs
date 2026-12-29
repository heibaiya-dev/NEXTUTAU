using System;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using Xunit;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Test.Core.Editing {
    public sealed class SmartPitchPhrasingTest {
        static readonly SmartPitchSettings Local = SmartPitchSettings.Natural with { Seed = 42, ModelMix = 0 };

        static (UProject, UVoicePart, UNote[]) Line(int ticks, params int[] tones) {
            var project = Expr.Create();
            project.tracks[0].RendererSettings.Renderer = new ClassicRenderer();
            var part = new UVoicePart { trackNo = 0, Duration = tones.Length * ticks };
            project.parts.Add(part);
            for (int i = 0; i < tones.Length; i++) {
                var note = project.CreateNote(tones[i], i * ticks, ticks);
                note.PositionMs = project.timeAxis.TickPosToMsPos(note.position);
                if (i > 0) note.pitch.data[0].Y = (tones[i - 1] - tones[i]) * 10;
                part.notes.Add(note);
            }
            return (project, part, part.notes.ToArray());
        }

        [Fact]
        public void ShortRestsBreakTheSlideWithoutTriggeringAFullBreath() {
            var (project, part, notes) = Line(480, 60, 67);
            notes[0].duration = 432;
            notes[1].pitch.data[0].Y = 0;
            SmartPitch.Result Generate() => SmartPitch.Prepare(project, part, part.notes.ToArray(), Local).Generate();
            int Scoop(SmartPitch.Result result) => Enumerable.Range(480, 90).Max(t => -result.SampleDeviation(t));
            var gap = Generate();
            var sp = project.CreateNote(84, 432, 24);
            var ap = project.CreateNote(36, 456, 24);
            sp.lyric = "SP";
            ap.lyric = "AP";
            part.notes.Add(sp);
            part.notes.Add(ap);
            var pause = Generate();
            Assert.Equal(2, pause.GeneratedNotes);
            Assert.Equal(gap.Curve!.xs, pause.Curve!.xs);
            Assert.Equal(gap.Curve.ys, pause.Curve.ys);
            Assert.InRange(Scoop(pause), 3, 15);
            notes[0].duration = 240;
            Assert.True(Scoop(Generate()) > Scoop(pause) + 35);
        }

        [Fact]
        public void LocalSelectionHearsTheWholeLineButNotAcrossSilence() {
            var (project, part, notes) = Line(480, 60, 62, 64, 66, 68);
            int Body() => SmartPitch.Prepare(project, part, [notes[2]], Local with {
                VibratoStart = 100, PitchCorrection = false,
            }).Generate().SampleDeviation(notes[2].position + 240);
            int center = Body();
            notes[4].tone = 76;
            Assert.True(Body() < center - 3);
            notes[3].lyric = "SP";
            int separated = Body();
            notes[4].tone = 50;
            Assert.Equal(separated, Body());
        }

        [Fact]
        public void PassingStepsLandQuietlyAndDoNotRestartVibrato() {
            var (project, part, notes) = Line(480, 60, 62, 64);
            var job = SmartPitch.Prepare(project, part, [notes[1]], Local);
            var step = job.Generate();
            var dry = job.WithSettings(Local with { VibratoStart = 100 }).Generate();
            Assert.Equal(dry.Curve!.ys, step.Curve!.ys);
            notes[2].tone = 60;
            var turn = SmartPitch.Prepare(project, part, [notes[1]], Local).Generate();
            Assert.True(turn.SampleDeviation(525) > step.SampleDeviation(525) + 10);
        }

        [Fact]
        public void RearticulationLeadsIntoTheNextDirection() {
            var (project, part, notes) = Line(480, 60, 60, 62);
            int Attack() => SmartPitch.Prepare(project, part, notes, Local).Generate().SampleDeviation(495);
            Assert.True(Attack() < -20);
            notes[2].tone = 58;
            Assert.True(Attack() > 7);
        }

        [Theory]
        [InlineData(12)]
        [InlineData(-12)]
        public void AnOctaveGlideSoftensTheNativeSlopeInBothDirections(int interval) {
            var (project, part, notes) = Line(480, 60, 60 + interval);
            var result = SmartPitch.Prepare(project, part, notes, Local).Generate();
            double Native(int tick) => notes[1].pitch.Sample(project, part, notes[1], tick)!.Value;
            double before = Native(485) - Native(475);
            double after = before + result.SampleDeviation(485) - result.SampleDeviation(475);
            Assert.InRange(after / before, .6, .95);
        }

        [Fact]
        public void HeldVibratoVariesReproduciblyAndYieldsToTheRelease() {
            var (project, part, notes) = Line(1920, 62);
            var job = SmartPitch.Prepare(project, part, notes, Local);
            int[] Vibrato(int seed) {
                var wet = job.WithSettings(Local with { Seed = seed }).Generate();
                var dry = job.WithSettings(Local with { Seed = seed, VibratoStart = 100 }).Generate();
                return Enumerable.Range(0, 384).Select(i => wet.SampleDeviation(i * 5) - dry.SampleDeviation(i * 5)).ToArray();
            }
            var a = Vibrato(42);
            var b = Vibrato(35791);
            Assert.Equal(a, Vibrato(42));
            Assert.True(Enumerable.Range(140, 180).Any(i => Math.Abs(a[i] - b[i]) > 4));
            Assert.InRange(a.Max(v => Math.Abs(v)), 20, 40);
            Assert.All(a[^10..], value => Assert.InRange(value, -3, 3));
            notes[0].pitch.AddPoint(new PitchPoint(1800, -5));
            notes[0].pitch.AddPoint(new PitchPoint(1990, 0));
            var manual = SmartPitch.Prepare(project, part, notes, Local).Generate();
            Assert.InRange(manual.SampleDeviation(1870), -2, 2);
        }

        [Fact]
        public void SavingOneOffGridSyllableKeepsTheLiveLineOnThePartGrid() {
            var (project, part, notes) = Line(451, 60, 62, 64, 65, 72);
            var track = project.tracks[0];
            track.Singer = PhraseSourceHashTest.BuildFixture().track.Singer;
            ClassicLivePitch.SetSettings(part, Local).Execute();
            var before = new float[part.Duration / UCurve.interval];
            ClassicLivePitch.Capture(project, track, part)!.Apply(before, 0);
            var local = SmartPitch.Prepare(project, part, [notes[2]]).Generate();
            local.CreateTakeCommand("local").Execute();
            var take = PitchTakes.Active(part)!;
            var after = new float[before.Length];
            for (int i = 0; i < after.Length; i++) take.TrySample(i * UCurve.interval, out after[i]);
            ClassicLivePitch.Capture(project, track, part)!.Apply(after, 0);
            Assert.Equal(before, after);
        }
    }
}
