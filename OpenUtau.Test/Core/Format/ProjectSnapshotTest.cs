using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.DawIntegration;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Format {
    public class ProjectSnapshotTest {
        sealed class ObservedPart : UVoicePart {
            internal Action<UProject> OnSave = _ => { };
            public override void BeforeSave(UProject project, UTrack track) {
                OnSave(project);
                base.BeforeSave(project, track);
            }
        }

        [Fact]
        public async Task BackupAndDawSnapshotKeepBothKindsOfParts() {
            using var temp = new TempFolder();
            var path = Path.Combine(temp.Path, "song.ustx");
            var project = Ustx.Create();
            project.FilePath = path;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var competing = new ManualResetEventSlim();
            int visits = 0, unlocked = 0;
            var part = new ObservedPart {
                OnSave = p => {
                    if (!Monitor.IsEntered(p)) Interlocked.Increment(ref unlocked);
                    if (Interlocked.Increment(ref visits) == 1) {
                        ready.SetResult();
                        Assert.True(competing.Wait(TimeSpan.FromSeconds(5)));
                    }
                }
            };
            part.notes.Add(project.CreateNote(60, 0, 240));
            project.parts.Add(part);
            project.parts.Add(new UWavePart { FilePath = Path.Combine(temp.Path, "vocals.wav") });

            var token = TestContext.Current.CancellationToken;
            var backup = Task.Run(() => Ustx.AutoSave(path, project), token);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            competing.Set();
            var daw = DawUstx.Serialize(project);
            await backup.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.Equal(2, visits);
            Assert.Equal(0, unlocked);
            Assert.Equal(daw, File.ReadAllText(path));
            var read = Yaml.DefaultDeserializer.Deserialize<UProject>(daw);
            Assert.Single(Assert.Single(read.voiceParts).notes);
            Assert.Equal("vocals.wav", Assert.Single(read.waveParts).relativePath);
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);
        }

        [Fact]
        public void BackupUsesItsOwnDirectoryWithoutMovingTheProject() {
            var project = Ustx.Create();
            var root = Path.GetTempPath();
            project.FilePath = Path.Combine(root, "song", "song.ustx");
            var backup = Path.Combine(root, "backups", "copy.ustx");
            var audio = Path.Combine(root, "song", "track.wav");
            project.parts.Add(new UWavePart { FilePath = audio });

            var copy = Yaml.DefaultDeserializer.Deserialize<UProject>(Ustx.SerializeProject(project, backup));
            Assert.Equal(Path.GetRelativePath(Path.GetDirectoryName(backup), audio), Assert.Single(copy.waveParts).relativePath);
            Assert.Equal(Path.Combine(root, "song", "song.ustx"), project.FilePath);
            var live = Yaml.DefaultDeserializer.Deserialize<UProject>(DawUstx.Serialize(project));
            Assert.Equal("track.wav", Assert.Single(live.waveParts).relativePath);
        }

        [Fact]
        public void FailedPreparationClearsTemporaryListsAndAllowsRetry() {
            var project = Ustx.Create();
            var part = new ObservedPart {
                OnSave = p => {
                    p.voiceParts = [];
                    p.waveParts = [];
                    throw new InvalidOperationException();
                }
            };
            project.parts.Add(part);
            Assert.Throws<InvalidOperationException>(() => Ustx.SerializeProject(project));
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);
            part.OnSave = _ => { };
            var retry = Yaml.DefaultDeserializer.Deserialize<UProject>(Ustx.SerializeProject(project));
            Assert.Single(retry.voiceParts);
        }

        sealed class CustomWavePart : UWavePart {
            internal int Visits;
            public override void BeforeSave(UProject project, UTrack track) {
                Visits++;
                base.BeforeSave(project, track);
            }
        }

        [Fact]
        public void WaveSubclassesStillReceiveBeforeSave() {
            var project = Ustx.Create();
            project.FilePath = Path.Combine(Path.GetTempPath(), "song.ustx");
            var wave = new CustomWavePart { FilePath = Path.Combine(Path.GetTempPath(), "input.wav") };
            project.parts.Add(wave);
            Ustx.SerializeProject(project);
            Ustx.SerializeProject(project, Path.Combine(Path.GetTempPath(), "backup", "copy.ustx"));
            Assert.Equal(2, wave.Visits);
        }

        sealed class TempFolder : IDisposable {
            readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("nextutau-snapshot-");
            public string Path => directory.FullName;
            public void Dispose() => directory.Delete(recursive: true);
        }
    }
}
