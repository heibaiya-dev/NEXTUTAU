using System;
using System.IO;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;
using Ustx = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.UiTest {
    public class AutosaveCommitTest {
        static void WithProject(string name, Action<DocManager, string> test) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var prefs = Preferences.Default;
            var saved = (prefs.RecoveryPath, prefs.AutosaveEnabled, prefs.DeleteAutoSaveOnClose, doc.Recovered);
            var folder = Directory.CreateTempSubdirectory("nextutau-autosave-");
            try {
                prefs.AutosaveEnabled = true;
                prefs.DeleteAutoSaveOnClose = false;
                prefs.RecoveryPath = "";
                var project = Ustx.Create();
                project.FilePath = Path.Combine(folder.FullName, name);
                doc.ExecuteCmd(new LoadProjectNotification(project));
                AddPart(doc);
                test(doc, project.FilePath);
                Assert.Empty(folder.GetFiles("*.tmp"));
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                (prefs.RecoveryPath, prefs.AutosaveEnabled, prefs.DeleteAutoSaveOnClose, doc.Recovered) = saved;
                folder.Delete(recursive: true);
            }
        });

        static void AddPart(DocManager doc) {
            doc.StartUndoGroup();
            doc.ExecuteCmd(new AddPartCommand(doc.Project, new UVoicePart { Duration = 1920 }));
            doc.EndUndoGroup();
        }

        // Hold the UI callback after the worker has finished its write.
        static Action Pending(DocManager doc, Action<bool> onComplete) {
            Action? commit = null;
            Assert.True(doc.AutoSave(onComplete, action => Volatile.Write(ref commit, action)));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref commit) != null, TimeSpan.FromSeconds(10)));
            return commit!;
        }

        [Theory]
        [InlineData("song-autosave.ustx")]
        [InlineData("song-backup.ustx")]
        [InlineData("song.ustx")]
        public void ManualSaveWinsOverOlderAutosave(string name) => WithProject(name, (doc, path) => {
            var finish = Pending(doc, _ => Assert.Fail("Superseded autosave notified the user."));
            AddPart(doc);
            doc.ExecuteCmd(new SaveProjectNotification(path));
            finish();
            Assert.True(doc.ChangesSaved);
            Assert.Equal(2, Ustx.Load(path).parts.Count);
            Assert.Empty(Preferences.Default.RecoveryPath);
            if (name == "song.ustx") {
                Assert.Single(Ustx.Load(Path.Combine(Path.GetDirectoryName(path)!, "song-autosave.ustx")).parts);
            }
        });

        [Fact]
        public void SaveAsToBackupPathKeepsNewerContents() => WithProject("song.ustx", (doc, path) => {
            string backup = Path.Combine(Path.GetDirectoryName(path)!, "song-autosave.ustx");
            var finish = Pending(doc, _ => Assert.Fail("Superseded autosave notified the user."));
            AddPart(doc);
            doc.ExecuteCmd(new SaveProjectNotification(backup));
            finish();
            Assert.Equal(2, Ustx.Load(backup).parts.Count);
            Assert.Empty(Preferences.Default.RecoveryPath);
        });

        [Fact]
        public void EditAndUndoDuringAutosaveCannotMislabelSnapshot() => WithProject("song-backup.ustx", (doc, path) => {
            doc.StartUndoGroup();
            Assert.Null(doc.AutoSave());
            doc.EndUndoGroup();
            var finish = Pending(doc, _ => Assert.Fail("Invalidated autosave notified the user."));
            AddPart(doc);
            doc.Undo();
            finish();
            Assert.False(doc.ChangesSaved);
            Assert.False(File.Exists(path));
            Pending(doc, ok => Assert.True(ok))();
            Assert.True(doc.ChangesSaved);
            Assert.Single(Ustx.Load(path).parts);
        });

        [Fact]
        public void EditingDuringBackupKeepsSidecarAndAllowsAnotherBackup() => WithProject("song.ustx", (doc, path) => {
            string backup = Path.Combine(Path.GetDirectoryName(path)!, "song-autosave.ustx");
            var finish = Pending(doc, ok => Assert.True(ok));
            AddPart(doc);
            finish();
            Assert.False(doc.ChangesSaved);
            Assert.Single(Ustx.Load(backup).parts);
            Assert.Equal(backup, Preferences.Default.RecoveryPath);
            Pending(doc, ok => Assert.True(ok))();
            Assert.Equal(2, Ustx.Load(backup).parts.Count);
            Assert.Null(doc.AutoSave());
        });

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void UndoToPreviousBackupPointStillRetriesAfterReplacingIt(int previousParts) => WithProject("song.ustx", (doc, path) => {
            string backup = Path.Combine(Path.GetDirectoryName(path)!, "song-autosave.ustx");
            if (previousParts == 1) {
                Pending(doc, ok => Assert.True(ok))();
                AddPart(doc);
            }
            var finish = Pending(doc, ok => Assert.True(ok));
            doc.Undo();
            finish();
            Assert.Equal(previousParts + 1, Ustx.Load(backup).parts.Count);
            Pending(doc, ok => Assert.True(ok))();
            Assert.Equal(previousParts, Ustx.Load(backup).parts.Count);
            Assert.Null(doc.AutoSave());
        });

        [Fact]
        public void WorkerCanFinishWhileTheLiveProjectIsLockedForAnotherEdit() => WithProject("song.ustx", (doc, path) => {
            Action? commit = null;
            lock (doc.Project) {
                Assert.True(doc.AutoSave(ok => Assert.True(ok), action => Volatile.Write(ref commit, action)));
                AddPart(doc);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref commit) != null, TimeSpan.FromSeconds(10)));
            }
            commit!();
            Assert.Single(Ustx.Load(Preferences.Default.RecoveryPath).parts);
            Assert.Equal(2, doc.Project.parts.Count);
            Assert.False(doc.ChangesSaved);
            Pending(doc, ok => Assert.True(ok))();
            Assert.Equal(2, Ustx.Load(Preferences.Default.RecoveryPath).parts.Count);
        });

        [Fact]
        public void ProjectSwitchDiscardsOldBackup() => WithProject("song.ustx", (doc, path) => {
            var finish = Pending(doc, _ => Assert.Fail("Old project notified the user."));
            doc.ExecuteCmd(new LoadProjectNotification(Ustx.Create()));
            finish();
            Assert.Empty(Preferences.Default.RecoveryPath);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!));
            Assert.Null(doc.AutoSave());
        });

        [Fact]
        public void FailedRenameNotifiesAndRetriesTheSameEdit() => WithProject("song-backup.ustx", (doc, path) => {
            bool? completed = null;
            Directory.CreateDirectory(path);
            var finish = Pending(doc, ok => completed = ok);
            Assert.Null(completed);
            finish();
            Assert.False(completed);
            Assert.False(doc.ChangesSaved);
            Directory.Delete(path);
            Pending(doc, ok => completed = ok)();
            Assert.True(completed);
            Assert.True(doc.ChangesSaved);
            Assert.Single(Ustx.Load(path).parts);
            Assert.Null(doc.AutoSave());
        });
    }
}
