using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;
using Ustx = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.UiTest {
    public class BackgroundSaveTest {
        static bool Finish(Task<bool> task) {
            Assert.True(SpinWait.SpinUntil(() => {
                HeadlessUi.Flush();
                return task.IsCompleted;
            }, TimeSpan.FromSeconds(10)));
            return task.GetAwaiter().GetResult();
        }

        static void WithProject(Action<DocManager, string> test) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var prefs = Preferences.Default;
            var saved = (prefs.RecentFiles, prefs.RecoveryPath, prefs.DeleteAutoSaveOnClose, doc.Recovered);
            var folder = Directory.CreateTempSubdirectory("nextutau-write-");
            try {
                prefs.RecentFiles = [];
                prefs.DeleteAutoSaveOnClose = false;
                doc.ExecuteCmd(new LoadProjectNotification(Ustx.Create()));
                doc.Recovered = false;
                AddPart(doc);
                test(doc, Path.Combine(folder.FullName, "song.ustx"));
                Assert.Null(doc.PendingSave);
                Assert.Empty(folder.GetFiles("*.tmp"));
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                if (doc.PendingSave is { } pending) Finish(pending);
                (prefs.RecentFiles, prefs.RecoveryPath, prefs.DeleteAutoSaveOnClose, doc.Recovered) = saved;
                folder.Delete(recursive: true);
            }
        });

        static void AddPart(DocManager doc) {
            doc.StartUndoGroup();
            doc.ExecuteCmd(new AddPartCommand(doc.Project, new UVoicePart { Duration = 1920 }));
            doc.EndUndoGroup();
        }

        [Fact]
        public void SaveAsLeavesTheNextEditDirtyAndUndoFindsTheWrittenVersion() => WithProject((doc, path) => {
            var task = doc.SaveProjectAsync(path);
            Assert.False(task.IsCompleted);
            Assert.False(File.Exists(path));
            Assert.False(doc.ChangesSaved);
            AddPart(doc);
            Assert.False(Finish(task));
            Assert.Equal(path, doc.Project.FilePath);
            Assert.False(doc.ChangesSaved);
            Assert.Single(Ustx.Load(path).parts);
            Assert.Equal(2, doc.Project.parts.Count);
            doc.Undo();
            Assert.True(doc.ChangesSaved);
            doc.Redo();
            Assert.False(doc.ChangesSaved);
            Assert.True(Finish(doc.SaveProjectAsync()));
            Assert.Equal(2, Ustx.Load(path).parts.Count);
        });

        [Fact]
        public void ConsecutiveSavesIncludeTheLatestEdit() => WithProject((doc, path) => {
            var first = doc.SaveProjectAsync(path);
            AddPart(doc);
            var second = doc.SaveProjectAsync(path);
            Assert.False(Finish(first));
            Assert.True(Finish(second));
            Assert.True(doc.ChangesSaved);
            Assert.Equal(2, Ustx.Load(path).parts.Count);
        });

        [Theory]
        [InlineData("cancel")]
        [InlineData("load")]
        [InlineData("sync")]
        [InlineData("transient")]
        [InlineData("automatic")]
        public void SupersededWriteCannotReplaceTheTarget(string action) => WithProject((doc, path) => {
            File.WriteAllText(path, "original");
            using var cancel = new CancellationTokenSource();
            var task = doc.SaveProjectAsync(path, action == "automatic", cancel.Token);
            switch (action) {
                case "cancel": cancel.Cancel(); break;
                case "load": doc.ExecuteCmd(new LoadProjectNotification(Ustx.Create())); break;
                case "automatic": AddPart(doc); break;
                case "transient":
                    doc.ApplyTransient([new AddPartCommand(doc.Project, new UVoicePart { Duration = 1920 })]);
                    break;
                case "sync":
                    AddPart(doc);
                    doc.ExecuteCmd(new SaveProjectNotification(path));
                    break;
            }
            Assert.False(Finish(task));
            if (action == "sync") {
                Assert.Equal(2, Ustx.Load(path).parts.Count);
                Assert.True(doc.ChangesSaved);
            } else {
                Assert.Equal("original", File.ReadAllText(path));
                Assert.NotEqual(path, doc.Project.FilePath);
            }
        });

        [Fact]
        public void FailedSaveAsKeepsOldPathAndRecoveryUntilRetry() => WithProject((doc, path) => {
            Assert.True(Finish(doc.SaveProjectAsync(path)));
            AddPart(doc);
            Preferences.Default.RecoveryPath = path + ".recovery";
            doc.Recovered = true;
            Assert.False(Finish(doc.SaveProjectAsync(Path.GetDirectoryName(path)!)));
            Assert.True(doc.Recovered);
            Assert.Equal(path + ".recovery", Preferences.Default.RecoveryPath);
            Assert.Equal(path, doc.Project.FilePath);
            Assert.False(doc.ChangesSaved);
            Assert.True(Finish(doc.SaveProjectAsync()));
            Assert.False(doc.Recovered);
            Assert.Empty(Preferences.Default.RecoveryPath);
            Assert.Equal(2, Ustx.Load(path).parts.Count);
        });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AltF4HonorsCancelledPromptOrPendingSave(bool saving) => WithProject((doc, path) => {
            var project = doc.Project;
            var window = new MainWindow();
            using var cancel = new CancellationTokenSource();
            try {
                window.Show();
                window.Focus();
                int attempts = 0;
                window.Closing += (_, _) => attempts++;
                var write = saving ? doc.SaveProjectAsync(path, false, cancel.Token) : null;
                window.RaiseEvent(new KeyEventArgs {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.F4, KeyModifiers = KeyModifiers.Alt,
                });
                Assert.Equal(1, attempts);
                Assert.True(window.IsVisible);
                if (write != null) {
                    cancel.Cancel();
                    Assert.False(Finish(write));
                } else {
                    Assert.Single(window.OwnedWindows.OfType<MessageBox>()).Close();
                }
                HeadlessUi.Flush();
                Assert.True(window.IsVisible);
                Assert.Same(project, doc.Project);
                Assert.False(doc.ChangesSaved);
                Assert.False(File.Exists(path));
                // Cancelling must also release the guard for the next close request.
                window.Close();
                Assert.Single(window.OwnedWindows.OfType<MessageBox>()).Close();
                HeadlessUi.Flush();
                Assert.True(window.IsVisible);
            } finally {
                window.Closing -= window.WindowClosing;
                window.Close();
            }
        });

        [Fact]
        public void CloseWaitsForTheMainWindowSaveAndStaysOpenAfterNewEdits() => WithProject((doc, path) => {
            var window = new MainWindow();
            try {
                window.Show();
                Assert.True(Finish(doc.SaveProjectAsync(path)));
                AddPart(doc);
                var saving = window.Save();
                window.Close();
                Assert.True(window.IsVisible);
                AddPart(doc);
                Assert.False(Finish(saving));
                Assert.True(window.IsVisible);
                Assert.Equal(2, Ustx.Load(path).parts.Count);
                Assert.True(Finish(window.Save()));
                Assert.Equal(3, Ustx.Load(path).parts.Count);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(Ustx.Create()));
                window.Close();
            }
        });
    }
}
