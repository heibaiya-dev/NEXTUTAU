using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using Xunit;

namespace OpenUtau.UiTest {
    public class PianoRollLifetimeTest {
        [Fact]
        public void HideReopenAndRedockPreserveSelectionAndReleaseUnloadedEditors() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            bool detached = Preferences.Default.DetachPianoRoll;
            int scroll = Preferences.Default.PlaybackAutoScroll;
            var project = Core.Format.Ustx.Create();
            var first = new UVoicePart { trackNo = 0, name = "One", position = 0, Duration = 2400 };
            var second = new UVoicePart { trackNo = 0, name = "Two", position = 2400, Duration = 48000 };
            var note = project.CreateNote(60, 480, 120);
            second.notes.Add(note);
            second.notes.Add(project.CreateNote(62, 47000, 120));
            project.parts.Add(first);
            project.parts.Add(second);
            var window = new MainWindow { Width = 1200, Height = 800 };
            try {
                Preferences.Default.DetachPianoRoll = false;
                Preferences.Default.PlaybackAutoScroll = 1;
                window.Show();
                window.InitProject();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                ((MainWindowViewModel)window.DataContext!).Page = 1;
                var primary = window.OpenPianoRoll(first, first.position)!;
                var editor = window.OpenPianoRoll(second, second.position, detached: true)!;
                var floating = window.FindPianoRoll(second).Window!;
                var notes = editor.ViewModel.NotesViewModel;
                notes.SelectNote(note);
                HeadlessUi.Flush();
                Assert.True(notes.IsEditorVisible);
                Assert.False(notes.PianoRollRenderingActive);

                // A seek can start a smooth scroll even while audio is stopped.
                doc.ExecuteCmd(new SetPlayPosTickNotification(second.position + 46000));
                Assert.True(notes.PianoRollRenderingActive);
                floating.Close();
                HeadlessUi.Flush();
                Assert.False(notes.IsEditorVisible);
                Assert.False(notes.PianoRollRenderingActive);
                doc.ExecuteCmd(new SetPlayPosTickNotification(second.position + 120));
                Assert.Same(editor, window.OpenPianoRoll(second, second.position, detached: true));
                HeadlessUi.Flush();
                Assert.True(notes.IsEditorVisible);
                Assert.Equal(120, notes.PlayPosTick);
                Assert.Same(note, Assert.Single(notes.Selection));

                window.TogglePianoRollAttachment(editor);
                HeadlessUi.Flush();
                Assert.Same(editor, window.FindPianoRoll(second).Editor);
                Assert.Null(window.FindPianoRoll(second).Window);
                Assert.True(notes.IsEditorVisible);
                Assert.Same(note, Assert.Single(notes.Selection));
                Assert.Same(first, primary.ViewModel.NotesViewModel.Part);

                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
                Assert.Null(primary.MainWindow);
                Assert.False(notes.IsEditorVisible);
                Assert.Same(window, editor.MainWindow);
                window.Close();
                Assert.Null(editor.MainWindow);

                // Closed models must ignore both the shared bus and unscoped document loads.
                bool modern = notes.UseModernPlayhead;
                MessageBus.Current.SendMessage(new NotesViewModel.PlayheadModeChangedEvent(!modern));
                doc.ExecuteCmd(new LoadProjectNotification(project));
                doc.ExecuteCmd(new LoadPartNotification(second, project, second.position));
                HeadlessUi.Flush();
                Assert.Equal(modern, notes.UseModernPlayhead);
                Assert.Null(notes.Part);
                Assert.Null(primary.ViewModel.NotesViewModel.Part);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                if (window.IsVisible) window.Close();
                Preferences.Default.DetachPianoRoll = detached;
                Preferences.Default.PlaybackAutoScroll = scroll;
                MessageBus.Current.SendMessage(new NotesViewModel.PlayheadModeChangedEvent(Preferences.Default.UseModernPlayhead));
            }
        });
    }
}
