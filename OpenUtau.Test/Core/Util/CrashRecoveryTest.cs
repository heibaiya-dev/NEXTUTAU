using System;
using System.IO;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Util {
    public class CrashRecoveryTest : IDisposable {
        readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("nextutau-recovery-");
        public void Dispose() => temp.Delete(recursive: true);

        [Fact]
        public void ReloadsUnsavedNotesAndPreservesTheOriginalAndEveryOlderCopy() {
            var original = Path.Combine(temp.FullName, "冬日 demo.ustx");
            var previous = Path.Combine(temp.FullName, "冬日 demo-Crashsave.ustx");
            File.WriteAllText(original, "original");
            File.WriteAllText(previous, "previous");
            var project = Format.Ustx.Create();
            project.FilePath = original;
            project.Saved = true;
            var part = new UVoicePart { name = "未保存的旋律", duration = 1920 };
            var note = UNote.Create();
            note.position = 120;
            note.tone = 68;
            note.duration = 240;
            note.lyric = "雪";
            note.pitch.AddPoint(new PitchPoint(-40, 0));
            note.pitch.AddPoint(new PitchPoint(40, 0));
            part.notes.Add(note);
            project.parts.Add(part);

            var saved = CrashRecovery.SaveProject(project, temp.FullName);
            Assert.Equal(CrashSaveState.Saved, saved.State);
            Assert.Equal(Path.Combine(temp.FullName, "冬日 demo-2-Crashsave.ustx"), saved.FilePath);
            note.lyric = "晴";
            var second = CrashRecovery.SaveProject(project, temp.FullName);
            Assert.Equal(Path.Combine(temp.FullName, "冬日 demo-3-Crashsave.ustx"), second.FilePath);
            Assert.Equal("original", File.ReadAllText(original));
            Assert.Equal("previous", File.ReadAllText(previous));
            Assert.Equal(original, project.FilePath);
            Assert.True(project.Saved);
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);

            var reloaded = Format.Ustx.Load(saved.FilePath);
            var recovered = Assert.IsType<UVoicePart>(Assert.Single(reloaded.parts));
            Assert.Equal(part.name, recovered.name);
            var restored = Assert.Single(recovered.notes);
            Assert.Equal("雪", restored.lyric);
            Assert.Equal(68, restored.tone);
            Assert.Equal(240, restored.duration);
            Assert.Equal(120, restored.position);
            Assert.Empty(temp.GetFiles("*.tmp"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RecomputesAudioPathsWhenWritingToBackupDirectory(bool untitled) {
            var original = untitled ? string.Empty : Path.Combine(temp.FullName, "gone", "project.ustx");
            var project = new UProject { FilePath = original, Saved = false };
            var audio = new UWavePart { FilePath = Path.Combine(temp.FullName, "伴奏.wav"), relativePath = "old.wav" };
            project.parts.Add(audio);
            var backups = Path.Combine(temp.FullName, "Backups");
            var result = CrashRecovery.SaveProject(project, backups);
            Assert.Equal(CrashSaveState.Saved, result.State);
            Assert.Equal(Path.Combine(backups, (untitled ? "Untitled" : "project") + CrashRecovery.Suffix), result.FilePath);
            var copy = Yaml.DefaultDeserializer.Deserialize<UProject>(File.ReadAllText(result.FilePath));
            Assert.Equal(audio.FilePath, Path.GetFullPath(Assert.Single(copy.waveParts).relativePath, backups));
            Assert.Equal("old.wav", audio.relativePath);
            Assert.Equal(original, project.FilePath);
            Assert.False(project.Saved);
        }

        [Fact]
        public void MissingProjectAndFailedWritesNeverClaimSuccessOrLeavePartialFiles() {
            var invalidDirectory = Path.Combine(temp.FullName, "file");
            File.WriteAllText(invalidDirectory, "unchanged");
            var none = CrashRecovery.SaveProject(null, invalidDirectory);
            Assert.Equal(CrashSaveState.NoProject, none.State);
            Assert.Null(none.FilePath);
            var failure = CrashRecovery.SaveProject(new UProject(), invalidDirectory);
            Assert.Equal(CrashSaveState.Failed, failure.State);
            Assert.Null(failure.FilePath);
            var damaged = new UProject();
            damaged.parts.Add(new UVoicePart { trackNo = 20 });
            var broken = CrashRecovery.SaveProject(damaged, temp.FullName);
            Assert.Equal(CrashSaveState.Failed, broken.State);
            Assert.Null(broken.FilePath);
            Assert.Equal(string.Empty, damaged.FilePath);
            Assert.Single(temp.GetFiles());
            Assert.Equal("unchanged", File.ReadAllText(invalidDirectory));
        }
    }
}
