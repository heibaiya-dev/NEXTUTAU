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
        [Theory]
        [InlineData(300, 400)]
        [InlineData(460, 720)]
        public void WelcomeAndTranscriptShareOneComposer(int width, int height) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var sidebar = new AssistantSidebar();
            var chat = sidebar.ViewModel.Chat;
            var window = new Window { Width = width, Height = height, Content = sidebar };
            try {
                window.Show();
                var welcome = sidebar.FindControl<StackPanel>("AgentWelcome")!;
                var composer = sidebar.FindControl<Border>("AgentComposer")!;
                var input = sidebar.FindControl<TextBox>("ChatInputBox")!;
                var shortcuts = sidebar.FindControl<WrapPanel>("AgentShortcuts")!;
                double Top(Control control) => control.TranslatePoint(default, window)!.Value.Y;
                HeadlessUi.Flush();
                Assert.True(welcome.IsEffectivelyVisible);
                Assert.InRange(Top(composer), height * 0.3, height * 0.65);
                foreach (var shortcut in shortcuts.Children) {
                    var p = shortcut.TranslatePoint(new Point(shortcut.Bounds.Width, shortcut.Bounds.Height), window)!.Value;
                    Assert.InRange(p.X, 1, width);
                    Assert.InRange(p.Y, Top(composer) + composer.Bounds.Height, height);
                }
                HeadlessUi.SaveScreenshot(window, $"AgentWelcome-{width}");

                input.Text = "先保留这份草稿";
                chat.Messages.Add(AssistantMessageViewModel.User("检查一下副歌里有没有重叠的音符。"));
                var steps = AssistantMessageViewModel.Assistant("");
                steps.AddToolStart("notes", "inspect_selection");
                steps.AddToolResult("notes", "已检查 16 个音符。", true);
                steps.IsExpanded = true;
                chat.Messages.Add(steps);
                chat.Messages.Add(AssistantMessageViewModel.Assistant("副歌里有 **2 处重叠**，分别在第 9 和第 11 小节。\n\n可以缩短前一个音符，保留后一个音符的起音位置。"));
                HeadlessUi.Flush();
                Assert.False(welcome.IsEffectivelyVisible);
                Assert.False(shortcuts.IsEffectivelyVisible);
                Assert.InRange(Top(composer) + composer.Bounds.Height, height - 24, height);
                Assert.Equal("先保留这份草稿", input.Text);
                HeadlessUi.SaveScreenshot(window, $"AgentConversation-{width}");
                chat.Messages.Clear();
                HeadlessUi.Flush();
                Assert.True(welcome.IsEffectivelyVisible);
                Assert.Equal("先保留这份草稿", chat.Input);
            } finally { window.Close(); }
        });

        [Fact]
        public void PitchShortcutFiltersToolsAndPreservesAnExistingDraft() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var sidebar = new AssistantSidebar();
            var chat = sidebar.ViewModel.Chat;
            var window = new Window { Width = 340, Height = 580, Content = sidebar };
            try {
                window.Show();
                HeadlessUi.Flush();
                var quick = sidebar.FindControl<Button>("AssistantPitchEntry")!;
                quick.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.True(chat.ShowTools);
                Assert.Equal("音高线", chat.ToolSearch);
                Assert.False(chat.HasLocalActions);
                var tools = chat.ToolGroups.SelectMany(g => g.Items).ToArray();
                foreach (var name in new[] { "inspect_pitch_curve", "generate_smart_pitch", "apply_pitch_formula", "draw_pitch_curve" })
                    Assert.Contains(tools, item => item.Name == name);
                var formula = tools.Single(item => item.Name == "apply_pitch_formula");
                formula.RunCommand.Execute(null);
                Assert.Contains("p * 1.4", chat.Input);
                Assert.False(chat.IsRunning);
                chat.Input = "只调整选中的两个音符，放大到 1.2 倍";
                formula.RunCommand.Execute(null);
                Assert.Contains("1.2", chat.Input);
                Assert.DoesNotContain("1.4", chat.Input);
                Assert.Contains("apply_pitch_formula", chat.Input);
                Assert.Empty(chat.Messages);
                chat.Input = "/公式";
                Assert.Same(formula, chat.ToolGroups.SelectMany(g => g.Items).Single(item => item.Name == "apply_pitch_formula"));
            } finally { window.Close(); }
        });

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
        public void SuccessfulToolEditFloatsTheAgentAndReusesOnlyTheTargetEditor() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            bool recovered = doc.Recovered;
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
                Assert.False(sidebar.HasContent);
                window.FindControl<Button>("AssistantToggleButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                var toggle = sidebar.FindControl<ToggleButton>("AgentTrackEditsToggle")!;
                AssistantToolRegistry.Context = new AssistantContext { Project = project, Part = second };
                AssistantToolResult Move(int delta) => AssistantToolRegistry.InvokeJson("move_notes", $$"""{"part":1,"note_indices":[0],"delta_ticks":{{delta}}}""");
                Assert.True(Move(120).Ok);
                HeadlessUi.Flush();
                Assert.Null(window.FindPianoRoll(second).Window);
                toggle.IsChecked = true;
                HeadlessUi.Flush();
                var agent = Assert.IsType<AgentTrackingWindow>(TopLevel.GetTopLevel(sidebar));
                Assert.True(agent.IsVisible && agent.Topmost);
                Assert.NotSame(window, agent);
                Assert.False(Move(0).Ok);
                HeadlessUi.Flush();
                Assert.Null(window.FindPianoRoll(second).Window);
                Assert.True(Move(120).Ok);
                HeadlessUi.Flush();
                var (editor, floating) = window.FindPianoRoll(second);
                Assert.NotNull(editor);
                Assert.NotNull(floating);
                Assert.Equal(WindowState.Normal, floating.WindowState);
                Assert.True(floating.IsTracked);
                Assert.Same(floating, TopLevel.GetTopLevel(editor));
                Assert.False(window.FindPianoRoll(first).Window!.IsTracked);
                Assert.Same(b, Assert.Single(editor.ViewModel.NotesViewModel.Selection));
                Assert.Same(first, firstEditor.ViewModel.NotesViewModel.Part);
                Assert.Same(a, Assert.Single(firstEditor.ViewModel.NotesViewModel.Selection));
                Assert.Same(editor, window.OpenPianoRoll(second, second.position, detached: true));
                Assert.Same(floating, window.FindPianoRoll(second).Window);
                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
                Assert.False(floating.IsVisible);
                Assert.True(agent.IsVisible && agent.Topmost);
                agent.Close();
                HeadlessUi.Flush();
                Assert.False(toggle.IsChecked);
                Assert.Same(window, TopLevel.GetTopLevel(sidebar));
            } finally {
                // Closing against another test's unsaved project would defer Close() and
                // leave this window's 400 ms context refresh running in the next test.
                doc.Recovered = false;
                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                window.Close();
                HeadlessUi.Flush();
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                doc.Recovered = recovered;
                AssistantToolRegistry.Context = context;
                Preferences.Default.DetachPianoRoll = detached;
            }
            Assert.False(window.IsVisible);
        });
    }
}
