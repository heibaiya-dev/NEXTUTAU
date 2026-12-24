using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Views;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;
using Ustx = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.UiTest {
    public class ProjectSaveTest {
        sealed class SaveEvents : ICmdSubscriber {
            public int Saves;
            public int Errors;
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is SaveProjectNotification) Saves++;
                if (cmd is ErrorMessageNotification) Errors++;
            }
        }

        [Fact]
        public void CancelledSaveAsStopsThePendingProjectSwitch() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var project = Ustx.Create();
            project.parts.Add(new UVoicePart { Duration = 1920 });
            var host = new MainWindow();
            try {
                host.Show();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                var vm = Assert.IsType<MainWindowViewModel>(host.DataContext);
                var decision = vm.AskIfSaveAndContinue!();
                HeadlessUi.Flush();
                var prompt = Assert.Single(host.OwnedWindows.OfType<MessageBox>());
                var yes = prompt.GetLogicalButtons().Single(b => b.Classes.Contains("dialogPrimary"));
                // Headless storage returns no file for Save As.
                yes.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.True(decision.IsCompleted);
                Assert.False(decision.GetAwaiter().GetResult());
                Assert.Same(project, doc.Project);
                Assert.False(doc.ChangesSaved);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                host.Close();
            }
        });

        [Fact]
        public void FailedSaveAsPreservesDirtyStateAndOriginalTargetUntilRetry() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var recovered = doc.Recovered;
            var recoveryPath = Preferences.Default.RecoveryPath;
            var folder = Directory.CreateTempSubdirectory("nextutau-save-");
            string file = Path.Combine(folder.FullName, "song.ustx");
            var events = new SaveEvents();
            try {
                var project = Ustx.Create();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                doc.AddSubscriber(events);
                using var vm = new MainWindowViewModel();
                Assert.True(vm.SaveProject(file));
                doc.StartUndoGroup();
                doc.ExecuteCmd(new AddPartCommand(project, new UVoicePart { Duration = 1920 }));
                doc.EndUndoGroup();
                Assert.False(doc.ChangesSaved);

                // Writing over a directory fails on every supported platform.
                Assert.False(vm.SaveProject(folder.FullName));
                Assert.False(doc.ChangesSaved);
                Assert.Equal(file, project.FilePath);
                Assert.Null(project.voiceParts);
                Assert.Null(project.waveParts);
                Assert.Single(project.parts);
                Assert.Empty(Ustx.Load(file).parts);
                Assert.Equal(1, events.Errors);
                Assert.Equal(1, events.Saves);

                Assert.True(vm.SaveProject());
                Assert.True(doc.ChangesSaved);
                Assert.Single(Ustx.Load(file).parts);
                Assert.Equal(2, events.Saves);

                // Saving after undoing the first edit must clear the old save point.
                doc.Undo();
                Assert.False(doc.ChangesSaved);
                Assert.True(vm.SaveProject());
                Assert.True(doc.ChangesSaved);
                Assert.Empty(Ustx.Load(file).parts);
                doc.Redo();
                Assert.False(doc.ChangesSaved);
            } finally {
                doc.RemoveSubscriber(events);
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                doc.Recovered = recovered;
                Preferences.Default.RecoveryPath = recoveryPath;
                HeadlessUi.Errors.Clear();
                folder.Delete(recursive: true);
            }
        });
    }
}
