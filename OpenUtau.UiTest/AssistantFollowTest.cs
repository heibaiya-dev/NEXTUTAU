using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using Xunit;

namespace OpenUtau.UiTest {
    public class AssistantFollowTest {
        [Fact]
        public void TranscriptFollowsGrowthOnlyWhilePinnedToEnd() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var sidebar = new AssistantSidebar();
            var chat = sidebar.ViewModel.Chat;
            var window = new Window { Width = 380, Height = 620, Content = sidebar };
            try {
                chat.Messages.Clear();
                var answer = AssistantMessageViewModel.Assistant("## Streaming");
                chat.Messages.Add(answer);
                window.Show();
                var scroll = sidebar.FindControl<ScrollViewer>("ChatScroller")!;
                void Grow() {
                    answer.AppendText(string.Concat(Enumerable.Repeat("\n\n- A line long enough to make this answer scroll.", 30)));
                    HeadlessUi.Flush();
                    HeadlessUi.Flush();
                }
                double Bottom() => scroll.Extent.Height - scroll.Viewport.Height;
                Grow();
                Assert.True(Bottom() > 200);
                Assert.InRange(Bottom() - scroll.Offset.Y, -1, 1);
                scroll.Offset = new Vector(0, 100);
                HeadlessUi.Flush();
                Grow();
                Assert.Equal(100, scroll.Offset.Y);
                scroll.ScrollToEnd();
                HeadlessUi.Flush();
                Grow();
                Assert.InRange(Bottom() - scroll.Offset.Y, -1, 1);
            } finally { window.Close(); }
        });

        [Fact]
        public void PlanToggleUsesTheAnimatedFold() => HeadlessUi.Run(() => {
            var sidebar = new AssistantSidebar();
            var chat = sidebar.ViewModel.Chat;
            chat.PlanItems.Clear();
            chat.PlanItems.Add(new AssistantPlanItemViewModel(new AgentPlanItem("1", "Inspect notes")));
            chat.RaisePropertyChanged(nameof(chat.HasPlan));
            chat.ShowPlan = false;
            var window = new Window { Width = 380, Height = 620, Content = sidebar };
            try {
                window.Show();
                HeadlessUi.Flush();
                var fold = sidebar.FindControl<ToolActivityFold>("AgentPlanFold")!;
                var toggle = sidebar.FindControl<ToggleButton>("AgentPlanToggle")!;
                Assert.True(fold.IsEffectivelyVisible, "The populated plan should be shown.");
                Assert.False(fold.Child!.IsVisible);
                toggle.IsChecked = true;
                HeadlessUi.Flush();
                Assert.True(chat.ShowPlan, "The plan toggle should update the view model.");
                Assert.True(fold.Child.IsVisible, "The fold needs a visible child while it animates.");
                toggle.IsChecked = false;
                HeadlessUi.Flush();
                Assert.False(fold.IsExpanded);
                Assert.False(fold.IsHitTestVisible);
            } finally { window.Close(); }
        });

        [Fact]
        public void SuccessfulToolEditReusesAndMaximizesOnlyTheTargetEditor() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var context = AssistantToolRegistry.Context;
            bool detached = Preferences.Default.DetachPianoRoll;
            var project = Core.Format.Ustx.Create();
            var first = new UVoicePart { trackNo = 0, name = "One", position = 0, Duration = 2400 };
            var second = new UVoicePart { trackNo = 0, name = "Two", position = 2400, Duration = 2400 };
            var a = project.CreateNote(60, 480, 120);
            var b = project.CreateNote(72, 960, 120);
            first.notes.Add(a);
            second.notes.Add(b);
            project.parts.Add(first);
            project.parts.Add(second);
            var window = new MainWindow { Width = 1000, Height = 640 };
            try {
                Preferences.Default.DetachPianoRoll = false;
                window.Show();
                window.InitProject();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                ((MainWindowViewModel)window.DataContext!).Page = 1;
                var firstEditor = window.OpenPianoRoll(first, first.position, detached: true)!;
                firstEditor.ViewModel.NotesViewModel.SelectNote(a);
                var sidebar = window.FindControl<AssistantSidebar>("AssistantPanel")!;
                var toggle = sidebar.FindControl<ToggleButton>("AgentTrackEditsToggle")!;
                AssistantToolRegistry.Context = new AssistantContext { Project = project, Part = second };
                AssistantToolResult Move(int delta) => AssistantToolRegistry.InvokeJson("move_notes", $$"""{"part":1,"note_indices":[0],"delta_ticks":{{delta}}}""");
                Assert.True(Move(120).Ok);
                HeadlessUi.Flush();
                Assert.Null(window.FindPianoRoll(second).Window);
                toggle.IsChecked = true;
                Assert.False(Move(0).Ok);
                HeadlessUi.Flush();
                Assert.Null(window.FindPianoRoll(second).Window);
                Assert.True(Move(120).Ok);
                HeadlessUi.Flush();
                var (editor, floating) = window.FindPianoRoll(second);
                Assert.NotNull(editor);
                Assert.NotNull(floating);
                Assert.Equal(WindowState.Maximized, floating.WindowState);
                Assert.Same(b, Assert.Single(editor.ViewModel.NotesViewModel.Selection));
                Assert.Same(first, firstEditor.ViewModel.NotesViewModel.Part);
                Assert.Same(a, Assert.Single(firstEditor.ViewModel.NotesViewModel.Selection));
                Assert.Same(editor, window.OpenPianoRoll(second, second.position, detached: true));
                Assert.Same(floating, window.FindPianoRoll(second).Window);
                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
                Assert.False(floating.IsVisible);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                window.Close();
                AssistantToolRegistry.Context = context;
                Preferences.Default.DetachPianoRoll = detached;
            }
        });
    }
}
