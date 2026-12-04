using System.IO;
using System.Text.Json;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    public class VocalAlignmentWorkflowTest {
        [Fact]
        public void ExplicitCuesMoveOnlyTheVocalPartAndCanBeUndone() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var project = Core.Format.Ustx.Create();
            var previous = doc.Project;
            var folder = Directory.CreateTempSubdirectory("nextutau-align-cues-");
            try {
                doc.ExecuteCmd(new LoadProjectNotification(project));
                project.tracks.Add(new UTrack("Lead") { TrackNo = 1 });
                string path = Path.Combine(folder.FullName, "backing.wav");
                Core.Format.Wave.WriteMono16Wav(path, new float[44100 * 3]);
                var backing = new UWavePart { FilePath = path, position = 240, trackNo = 0 };
                backing.Load(project);
                backing.Peaks.GetAwaiter().GetResult();
                backing.Validate(new ValidateOptions(), project, project.tracks[0]);
                var vocal = new UVoicePart { position = 960, Duration = 1920, trackNo = 1 };
                var note = project.CreateNote(64, 480, 240);
                vocal.notes.Add(note);
                project.parts.Add(backing);
                project.parts.Add(vocal);

                var context = new AssistantContext { Project = project };
                using var scope = AssistantToolRegistryPort.Shared.PushContext(context);
                using var args = JsonDocument.Parse("""
                    {"accompaniment_part":0,"vocal_part":1,"accompaniment_anchor_ms":1250,"vocal_anchor_ms":1500}
                    """);
                var compare = AssistantToolRegistryPort.Shared.PrepareBackground("compare_audio_timing", args.RootElement, context);
                var result = compare!(CancellationToken.None);
                Assert.True(result.Ok, result.Summary);
                Assert.Equal(960, vocal.position);
                using var json = JsonDocument.Parse(result.Detail!);
                var move = json.RootElement.GetProperty("alignment").GetProperty("move_args");

                var blocked = new UVoicePart { position = 720, Duration = 240, trackNo = 1 };
                project.parts.Add(blocked);
                Assert.False(AssistantToolRegistry.Invoke("move_voice_part", move).Ok);
                Assert.Equal(960, vocal.position);
                project.parts.Remove(blocked);

                var applied = AssistantToolRegistry.Invoke("move_voice_part", move);
                Assert.True(applied.Ok, applied.Summary);
                Assert.Equal(720, vocal.position);
                Assert.Equal(240, backing.position);
                Assert.Equal(480, note.position);
                Assert.False(AssistantToolRegistry.Invoke("move_voice_part", move).Ok);
                doc.Undo();
                Assert.Equal(960, vocal.position);
                Assert.Equal(240, backing.position);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous ?? Core.Format.Ustx.Create()));
                folder.Delete(true);
            }
        });
    }
}
