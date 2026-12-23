using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Test.Core.Editing {
    public sealed class SingingControlsTest {
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void OffGridTargetsSurviveDifferentTakesAndKeepNeighbourNotes(int phase) {
            var shape = new SingingShape(200, 960, 6010, 1000, false, new(72, 94, true),
                [new(35, 12), new(47, -32), new(502, 25), new(943, -45)]);
            foreach (int amplitude in new[] { 0, 30, -90 }) {
                float[] basis = [.. Enumerable.Range(0, 300).Select(i => 6010f + (float)Math.Sin(i * .34) * 27)];
                float[] pitch = [.. basis.Select((v, i) => v + amplitude * (float)Math.Sin(i * .13))];
                float[] old = [.. pitch];
                shape.Apply(pitch, basis, phase);
                foreach (var point in shape.Anchors) {
                    double sample = (shape.Start + point.Tick - phase) / 5d;
                    int i = (int)sample;
                    double target = pitch[i] + (pitch[i + 1] - pitch[i]) * (sample - i);
                    Assert.InRange(Math.Abs(target - shape.Center - point.Cents), 0, .002);
                }
                for (int i = 0; i < pitch.Length; i++)
                    if (phase + i * 5 < shape.Start || phase + i * 5 >= shape.End) Assert.Equal(old[i], pitch[i]);
            }
        }

        [Fact]
        public void NeutralPadIsBitExactAndActiveStyleRespectsManualVibrato() {
            var shape = new SingingShape(0, 1440, 6200, 1550, true, SingingStyle.Neutral, []);
            float[] original = [.. Enumerable.Range(0, 289).Select(i => 6200 + 15 * (float)Math.Sin(i * .18))];
            float[] input = [.. original.Select(v => v + 25)];
            float[] test = [.. input];
            shape.Apply(test, original, 0);
            Assert.Equal(input, test);
            float[] precise = [.. input], free = [.. input];
            (shape with { Style = new(100, 0, true) }).Apply(precise, original, 0);
            (shape with { Style = new(-100, 0, false) }).Apply(free, original, 0);
            Assert.True(Math.Abs(precise[140] - original[140]) < Math.Abs(free[140] - original[140]));
            Assert.Equal(input[^1], precise[^1]);
            var rich = shape with { Style = new(0, 100, true) };
            var dry = rich with { HasVibrato = false };
            float[] a = [.. original], b = [.. original];
            rich.Apply(a, original, 0);
            dry.Apply(b, original, 0);
            Assert.Contains(Enumerable.Range(180, 85), i => Math.Abs(a[i] - b[i]) > 2);
            Assert.Equal(16, rich.Style.Tension);
            Assert.Equal(-11, rich.Style.Breath);
            Assert.Equal(0, (rich.Style with { LinkTone = false }).Tension);
        }

        [Fact]
        public void ClassicRenderAndLivePreviewAgreeIncludingPitdAndToneLink() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture(new ClassicRenderer());
            track.RendererSettings.resampler = "worldline";
            project.RegisterExpression(new UExpressionDescriptor("breath", Expr.BREC, -100, 100, 0) {
                type = UExpressionType.Curve,
            });
            var untouched = RenderPhrase.FromPart(project, track, part);
            var pitd = part.curves.Single(c => c.abbr == Expr.PITD);
            var tension = part.curves.Single(c => c.abbr == Expr.TENC);
            var first = part.notes.First();
            var shape = new SingingStore(part).Read(project, part, first) with {
                Style = new(0, 100, true), Anchors = [new(240, 48)],
            };
            var command = SingingStore.Build(part, [shape]);
            command.Execute();
            var edited = RenderPhrase.FromPart(project, track, part);
            var phrase = edited[0];
            int origin = phrase.position - part.position - phrase.leading;
            int middle = (240 - origin) / UCurve.interval;
            Assert.Equal(first.AdjustedTone * 100 + 48, phrase.pitchesBeforeDeviation[middle], 2);
            Assert.Equal(phrase.pitchesBeforeDeviation[middle] + pitd.Sample(240), phrase.pitches[middle], 3);
            Assert.Equal(untouched[0].tension[middle] + 16, phrase.tension[middle], 3);
            Assert.Equal(-11f, phrase.breathiness[middle], 3);
            Assert.Same(tension, part.curves.Single(c => c.abbr == Expr.TENC));
            Assert.Same(pitd, part.curves.Single(c => c.abbr == Expr.PITD));
            Assert.Equal(untouched[1].hash, edited[1].hash);
            Assert.NotEqual(untouched[0].hash, phrase.hash);
            Assert.Equal(untouched[0].pitches, phrase.PitchForBaking(project, part));
            float[] buffer = [];
            var live = new ClassicPitchPreview(project, part).Read(phrase, 0, phrase.pitches.Length, ref buffer);
            for (int i = 0; i < phrase.pitches.Length; i++) Assert.Equal(phrase.pitches[i], live[i]);
            track.RendererSettings.resampler = "external.exe";
            var external = RenderPhrase.FromPart(project, track, part)[0];
            Assert.Equal(untouched[0].tension, external.tension);
            Assert.Equal(untouched[0].breathiness, external.breathiness);
            Assert.Equal(phrase.pitches, external.pitches);
            track.RendererSettings.resampler = "worldline";
            command.Unexecute();
            Assert.Equal(untouched[0].hash, RenderPhrase.FromPart(project, track, part)[0].hash);
        }

        [Fact]
        public void PointEditingAndStyleCopyDoNotMutateTheProjectBeforeApply() {
            var project = Expr.Create();
            var part = new UVoicePart { Duration = 2000, trackNo = 0 };
            for (int i = 0; i < 3; i++) part.notes.Add(project.CreateNote(60 + i, i * 480, 480));
            project.parts.Add(part);
            var notes = part.notes.ToArray();
            var session = new SingingSession(project, part, [notes[2], notes[0]]);
            session.AddAnchor(150, 20);
            session.AddAnchor(150, 70);
            session.AddAnchor(155, -12);
            Assert.Equal(70, Assert.Single(session.Anchors).Cents);
            session.AddAnchor(200, 18);
            session.MoveAnchor(0, 1600);
            Assert.Equal(new SingingAnchor(160, 1200), session.Anchors[1]);
            session.DeleteAnchor();
            session.SetPad(-58, 93);
            session.CopyStyleToSelection();
            Assert.Equal(2, session.ChangedNotes);
            session.Index = 1;
            Assert.Equal(-58, session.Precision);
            Assert.Equal(93, session.Energy);
            Assert.Empty(session.Anchors);
            Assert.True(session.Preview().Estimated);
            Assert.Same(session.Preview(), session.Preview());
            session.Index = 0;
            Assert.Single(session.Anchors);
            Assert.Equal(70, session.Preview().Points.Single(s => s.Tick == 150).Guided, 2);
            session.ResetSelection();
            Assert.False(session.HasChanges);
            Assert.Empty(part.maskedCurves);
            Assert.Empty(part.curves);
        }

        [Fact]
        public void MovingAndResizingNotesRetimesOnlyTheirTargetsAndCanUndo() {
            var project = Expr.Create();
            var part = new UVoicePart { Duration = 1920 };
            project.parts.Add(part);
            var note = project.CreateNote(62, 200, 480);
            var other = project.CreateNote(65, 1200, 480);
            part.notes.Add(note);
            part.notes.Add(other);
            var bank = new SingingStore(part);
            var first = bank.Read(project, part, note) with { Anchors = [new(125, -23)], Style = new(8, 73, false) };
            var last = bank.Read(project, part, other) with { Anchors = [new(250, 15)] };
            SingingStore.Build(part, [first, last]).Execute();
            var move = SingingStore.Retime(part, [note], move: 87)!;
            move.Execute();
            note.position += 87;
            var resize = SingingStore.Retime(part, [note], resize: 479)!;
            resize.Execute();
            note.duration += 479;
            var changed = new SingingStore(part).Read(project, part, note);
            Assert.Equal(first.Style, changed.Style);
            Assert.Equal(new SingingAnchor(250, -23), Assert.Single(changed.Anchors));
            Assert.Equal(last.Anchors, new SingingStore(part).Read(project, part, other).Anchors);
            var remove = SingingStore.Retime(part, [note], remove: true)!;
            remove.Execute();
            Assert.True(new SingingStore(part).Read(project, part, note).IsEmpty);
            remove.Unexecute();
            resize.Unexecute();
            note.duration -= 479;
            move.Unexecute();
            note.position -= 87;
            var restored = new SingingStore(part).Read(project, part, note);
            Assert.Equal(first.Anchors, restored.Anchors);
            Assert.Equal(first.Style, restored.Style);
            List<SingingTarget> markers = [];
            SingingTarget.Collect(part, 281, 550, markers);
            Assert.Equal(325, Assert.Single(markers).Tick);
        }
    }
}
