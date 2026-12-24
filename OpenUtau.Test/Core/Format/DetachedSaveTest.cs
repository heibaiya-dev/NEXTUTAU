using System.IO;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Format {
    public class DetachedSaveTest {
        [Fact]
        public void CapturedYamlMatchesNormalSaveAndIgnoresLaterEdits() {
            var project = Ustx.Create();
            var path = Path.Combine(Path.GetTempPath(), "song.ustx");
            var destination = Path.Combine(Path.GetTempPath(), "recovery", "backup.ustx");
            project.FilePath = path;
            project.expressionGraphs = new() { new UExpressionGraph {
                id = "graph", nodes = { new UGraphNode { parameters = { ["v"] = "12" } } },
            } };
            project.defaultExpressionGraphs = new() { ["default"] = "graph" };
            var track = project.tracks[0];
            track.MixFx = new UMixFx { Enabled = true };
            track.ExpressionDefaultOverrides["dyn"] = 4;
            var descriptor = new UExpressionDescriptor { abbr = "opt", options = new[] { "a", "b" },
                _customDefaultValue = 0 };
            track.TrackExpressions.Add(descriptor);
            project.RegisterExpression(descriptor);
            var part = new UVoicePart { duration = 1200 };
            var note = project.CreateNote(63, 0, 480);
            note.vibrato.@out = 100;
            note.vibrato.@in = .1f;
            note.phonemeOverrides.Add(new UPhonemeOverride { blendPhoneme = "a", blendWeight = 30 });
            note.phonemeExpressions.Add(new UExpression("unknown") { value = 500, index = 1 });
            note.phonemeExpressions.Add(new UExpression("opt") { value = 1, index = 0 });
            part.notes.Add(note);
            for (int i = 0; i < 12; i++) part.notes.Add(project.CreateNote(65 + i, 0, 120));
            var curve = new UCurve("pitd") { xs = { 0, 20 }, ys = { 4, 8 }, breaks = { 10 } };
            part.curves.Add(curve);
            var run = new UMaskedRun { ys = new float[] { 1, 2 } };
            part.maskedCurves.Add(new UMaskedCurve("custom") { runs = { run } });
            project.parts.Add(part);
            var wave = new UWavePart { FilePath = Path.ChangeExtension(path, ".wav"),
                name = "custom", fileDurationMs = 1234, skip = 13, fadeout = 11, trim = 20 };
            project.parts.Add(wave);

            var snapshot = project.CaptureForSave(destination);
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);
            Assert.Equal(path, project.FilePath);
            Assert.Equal("unknown", note.phonemeExpressions[0].abbr);
            string expected = Ustx.SerializeProject(project, destination);

            project.tempos[0].bpm = 75;
            project.timeSignatures[0].beatUnit = 8;
            project.expSelectors[0] = "changed";
            project.expressionGraphs[0].nodes[0].parameters.Clear();
            project.defaultExpressionGraphs.Clear();
            descriptor.options[0] = "changed";
            track.MixFx.EqPreset = "test";
            track.RendererSettings.renderer = "changed";
            track.ExpressionDefaultOverrides.Clear();
            note.lyric = "changed";
            note.vibrato.depth = 43;
            note.pitch.data[0].X = -123;
            note.phonemeOverrides[0].blendWeight = 60;
            note.phonemeExpressions[0].value = 2;
            curve.ys.Clear();
            curve.breaks.Clear();
            run.ys[0] = 3;
            wave.name = "changed";
            part.notes.Clear();
            project.parts.Clear();
            Assert.Equal(expected, Yaml.DefaultSerializer.Serialize(snapshot));
        }
    }
}
