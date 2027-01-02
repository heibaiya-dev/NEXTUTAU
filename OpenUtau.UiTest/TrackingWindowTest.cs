using System;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class TrackingWindowTest {
        [Theory]
        [InlineData(1920, 1040, 1, 5)]
        [InlineData(1280, 680, 1, 4)]
        [InlineData(2560, 1392, 1.5, 6)]
        [InlineData(2160, 3750, 2, 5)]
        [InlineData(1200, 1800, 2, 2)]
        public void TilesRespectWorkingAreaAndDpi(int width, int height, double scale, int count) {
            var area = new PixelRect(-width, -280, width, height);
            var layout = TrackingWindowLayout.Create(area, scale, count);
            Assert.Equal(count, layout.Editors.Length);
            var frames = layout.Editors.Append(layout.Agent).ToArray();
            foreach (var rect in frames) {
                Assert.True(area.Contains(rect), $"{area} does not contain {rect}");
                Assert.True(rect.Width / scale >= 300 && rect.Height / scale >= 200);
            }
            for (int i = 0; i < frames.Length; i++) {
                foreach (var other in frames.Skip(i + 1))
                    Assert.False(frames[i].Intersects(other), $"{frames[i]} overlaps {other}");
            }
        }

        [Fact]
        public void AllRollsStayOnScreenWhenThereIsOnlySpaceToStaggerRows() {
            var work = new PixelRect(-1280, 0, 1280, 680);
            var layout = TrackingWindowLayout.Create(work, 1.25, 10);
            Assert.Equal(10, layout.Editors.Select(r => r.Position).Distinct().Count());
            Assert.All(layout.Editors, frame => {
                Assert.True(work.Contains(frame));
                Assert.False(layout.Agent.Intersects(frame));
            });
        }

        [Fact]
        public void InterpolatedNativeBoundsMoveAndResizeAcrossMonitorOrigins() {
            var a = new PixelRect(-1300, 20, 900, 760);
            var b = new PixelRect(120, -20, 640, 420);
            Assert.Equal(a, TrackingWindowMotion.Interpolate(a, b, 0));
            var middle = TrackingWindowMotion.Interpolate(a, b, .3);
            Assert.InRange(middle.X, a.X + 1, b.X - 1);
            Assert.InRange(middle.Height, b.Height + 1, a.Height - 1);
            Assert.Equal(b, TrackingWindowMotion.Interpolate(a, b, 1));
        }

        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        static void WithProject(Action<MainWindow, AssistantSidebar, UVoicePart[]> run) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var doc = DocManager.Inst;
            var previous = (doc.Project, doc.Recovered, AssistantToolRegistry.Context, Preferences.Default);
            MainWindow? main = null;
            try {
                Preferences.Default = new Preferences.SerializablePreferences {
                    ReduceAnimations = true, ThemeHubCatalogUrl = "about:blank", AutosaveEnabled = false,
                    DetachPianoRoll = false,
                };
                var project = Core.Format.Ustx.Create();
                var parts = new[] { "主歌", "副歌", "尾声" }.Select((name, i) => {
                    var part = new UVoicePart { trackNo = 0, name = name, position = 3840 * i, Duration = 3840 };
                    for (int n = 0; n < 10; n++) {
                        var note = project.CreateNote(62 + (n + i) % 5, 240 + 240 * n, 180);
                        note.lyric = "la";
                        part.notes.Add(note);
                    }
                    project.parts.Add(part);
                    return part;
                }).ToArray();
                main = new MainWindow { Width = 1440, Height = 880 };
                main.Show();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                ((MainWindowViewModel)main.DataContext!).Page = 1;
                var panel = main.FindControl<AssistantSidebar>("AssistantPanel")!;
                Click(main.FindControl<Button>("AssistantToggleButton")!);
                HeadlessUi.Flush();
                run(main, panel, parts);
                HeadlessUi.Flush();
                var errors = HeadlessUi.Errors.Snapshot();
                Assert.True(errors.Count == 0, string.Join("\n", errors.Distinct().Take(15)));
            } finally {
                doc.Recovered = false;
                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                if (main?.IsVisible == true) main.Close();
                HeadlessUi.Flush();
                doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
                doc.Recovered = previous.Recovered;
                AssistantToolRegistry.Context = previous.Context;
                Preferences.Default = previous.Default;
                Preferences.Save();
            }
        });

        static AgentTrackingWindow Start(AssistantSidebar panel) {
            panel.FindControl<ToggleButton>("AgentTrackEditsToggle")!.IsChecked = true;
            HeadlessUi.Flush();
            var agent = Assert.IsType<AgentTrackingWindow>(TopLevel.GetTopLevel(panel));
            Assert.True(agent.IsVisible && agent.Topmost && agent.ShowInTaskbar);
            Assert.Null(agent.Owner);
            return agent;
        }

        static void Inspect(int part, bool flush = true) {
            var result = AssistantToolRegistry.InvokeJson("inspect_selection", $$"""{"part":{{part}},"limit":3}""");
            Assert.True(result.Ok, result.Summary);
            if (flush) HeadlessUi.Flush();
        }

        [Fact]
        public void ReparentingPreservesTheDraftAndRestoresBorrowedEditors() => WithProject((main, panel, parts) => {
            var chat = panel.ViewModel.Chat;
            chat.Input = "先调整主歌，再看副歌";
            var id = chat.SessionId;
            var docked = main.OpenPianoRoll(parts[0], 0)!;
            var selected = parts[0].notes.Last();
            docked.ViewModel.NotesViewModel.SelectNote(selected);
            var existing = main.OpenPianoRoll(parts[1], parts[1].position, detached: true)!;
            var manual = main.FindPianoRoll(parts[1]).Window!;
            manual.WindowState = WindowState.Normal;
            manual.Position = new PixelPoint(120, 135);
            manual.Width = 820;
            manual.Height = 495;
            HeadlessUi.Flush();
            var before = (manual.Position, manual.Width, manual.Height);
            panel.InvalidateArrange();
            var agent = Start(panel);
            Assert.Same(chat, panel.ViewModel.Chat);
            // Force pending layout at the old host before moving between native roots.
            docked.InvalidateArrange();
            docked.FindControl<NotesCanvas>("NotesCanvas")!.InvalidateMeasure();
            Inspect(0, false);
            Inspect(1, false);
            Inspect(2);
            var windows = parts.Select(part => main.FindPianoRoll(part).Window!).ToArray();
            Assert.Equal(3, windows.Distinct().Count());
            Assert.All(windows, w => Assert.True(w.IsVisible && w.IsTracked && w.WindowState == WindowState.Normal));
            Assert.Same(manual, windows[1]);
            Assert.Same(docked, main.FindPianoRoll(parts[0]).Editor);
            Assert.Same(existing, main.FindPianoRoll(parts[1]).Editor);
            Assert.Same(selected, Assert.Single(docked.ViewModel.NotesViewModel.Selection));
            Assert.False(main.TrackingAnimationRunning);
            HeadlessUi.SaveScreenshot(agent, "Tracking-Agent");
            HeadlessUi.SaveScreenshot(windows[0], "Tracking-CompactEditor");
            HeadlessUi.SaveScreenshot(windows[2], "Tracking-Editor");
            Assert.Contains("尾声", agent.FindControl<TextBlock>("Target")!.Text);
            Assert.True(windows[2].FindControl<Border>("TrackingHighlight")!.IsVisible);
            Inspect(1);
            Assert.Same(manual, main.FindPianoRoll(parts[1]).Window);
            Assert.False(windows[2].FindControl<Border>("TrackingHighlight")!.IsVisible);
            Assert.True(manual.FindControl<Border>("TrackingHighlight")!.IsVisible);
            panel.InvalidateArrange();
            docked.InvalidateArrange();
            Click(agent.FindControl<Button>("DockButton")!);
            HeadlessUi.Flush();
            Assert.Same(main, TopLevel.GetTopLevel(panel));
            Assert.Same(chat, panel.ViewModel.Chat);
            Assert.Equal("先调整主歌，再看副歌", chat.Input);
            Assert.Equal(id, chat.SessionId);
            Assert.False(agent.IsVisible || panel.TrackAssistantEdits);
            Assert.Null(main.FindPianoRoll(parts[0]).Window);
            Assert.Same(main, TopLevel.GetTopLevel(docked));
            Assert.Same(selected, Assert.Single(docked.ViewModel.NotesViewModel.Selection));
            Assert.True(manual.IsVisible && !manual.IsTracked);
            Assert.Equal(before, (manual.Position, manual.Width, manual.Height));
            Assert.False(windows[2].IsVisible);
            Assert.Null(main.FindPianoRoll(parts[2]).Editor);
            Assert.False(Preferences.Default.DetachPianoRoll);
            Inspect(2);
            Assert.Null(main.FindPianoRoll(parts[2]).Window);
        });

        [Fact]
        public void EditedBlocksStayInViewAcrossReflowAndAreIndependentOfManualSelection() => WithProject((main, panel, parts) => {
            var part = parts[2];
            part.Duration = 48000;
            var high = DocManager.Inst.Project.CreateNote(89, 24000, 360);
            var low = DocManager.Inst.Project.CreateNote(80, 25200, 480);
            part.notes.Add(high);
            part.notes.Add(low);
            var borrowed = main.OpenPianoRoll(part, part.position, detached: true)!;
            var vm = borrowed.ViewModel.NotesViewModel;
            var manual = part.notes.First();
            vm.SelectNote(manual);
            var canvas = borrowed.FindControl<NotesCanvas>("NotesCanvas")!;
            var agent = Start(panel);
            void Edit(string json) {
                var result = AssistantToolRegistry.InvokeJson("move_notes", json);
                Assert.True(result.Ok, result.Summary);
                HeadlessUi.Flush();
                HeadlessUi.Flush();
            }
            void CheckVisible(UNote note) {
                Assert.True(canvas.IsTrackedNote(note));
                var top = vm.TickToneToPoint(note.position, note.AdjustedTone);
                var bottom = vm.TickToneToPoint(note.End, note.AdjustedTone - 1);
                Assert.InRange(top.X, 0, canvas.Bounds.Width);
                Assert.InRange(top.Y, 0, canvas.Bounds.Height);
                Assert.InRange(bottom.X, 0, canvas.Bounds.Width);
                Assert.InRange(bottom.Y, 0, canvas.Bounds.Height);
            }
            Edit("""{"part":2,"note_indices":[10,11],"delta_ticks":120,"delta_semitones":2}""");
            CheckVisible(high);
            CheckVisible(low);
            Assert.Same(manual, Assert.Single(vm.Selection));
            Assert.False(canvas.IsTrackedNote(manual));
            Inspect(0, false);
            Inspect(1);
            HeadlessUi.Flush();
            CheckVisible(high);
            CheckVisible(low);
            Assert.True(vm.NotePropsHidden);
            var floating = main.FindPianoRoll(part).Window!;
            HeadlessUi.SaveScreenshot(floating, "Tracking-Batch");
            Edit("""{"part":2,"note_indices":[3,4,5],"delta_semitones":1}""");
            Assert.Contains("3 个音符", agent.FindControl<TextBlock>("Target")!.Text);
            Assert.False(canvas.IsTrackedNote(high));
            Assert.False(canvas.IsTrackedNote(low));
            foreach (var note in part.notes.Skip(3).Take(3)) CheckVisible(note);
            Assert.Same(manual, Assert.Single(vm.Selection));
            HeadlessUi.SaveScreenshot(floating, "Tracking-Highlights");
            HeadlessUi.SaveScreenshot(agent, "Tracking-AgentEdit");
            agent.Close();
            HeadlessUi.Flush();
            Assert.DoesNotContain(part.notes, canvas.IsTrackedNote);
            Assert.Same(manual, Assert.Single(vm.Selection));
            Assert.Equal(!vm.ShowNoteParams, vm.NotePropsHidden);
        });

        [Fact]
        public void ClosedRollReflowsAndReopensAndAnOldQueuedEventCannotCrossSessions() => WithProject((main, panel, parts) => {
            var agent = Start(panel);
            Inspect(0);
            var first = main.FindPianoRoll(parts[0]).Window!;
            var solo = (first.Width, first.Height);
            Inspect(1);
            var second = main.FindPianoRoll(parts[1]).Window!;
            Assert.NotEqual(first.Position, second.Position);
            Assert.NotEqual(solo, (first.Width, first.Height));
            second.Close();
            HeadlessUi.Flush();
            Assert.False(second.IsVisible);
            Assert.Equal(solo, (first.Width, first.Height));
            Inspect(1);
            Assert.Same(second, main.FindPianoRoll(parts[1]).Window);
            Assert.True(second.IsVisible);
            Inspect(2, false);
            panel.TrackAssistantEdits = false;
            Assert.False(agent.IsVisible);
            var next = Start(panel);
            Assert.All(parts, part => Assert.Null(main.FindPianoRoll(part).Window));
            Inspect(0);
            var current = main.FindPianoRoll(parts[0]).Window!;
            ((MainWindowViewModel)main.DataContext!).Page = 0;
            HeadlessUi.Flush();
            Assert.False(next.IsVisible || current.IsVisible || panel.IsVisible || panel.TrackAssistantEdits);
            Assert.Same(main, TopLevel.GetTopLevel(panel));
        });

        static void WaitForReflow(MainWindow main, Window agent, Window first, string phase) {
            bool WindowsVisible() => main.IsVisible && agent.IsVisible && first.IsVisible;
            if (WindowsVisible() && !main.TrackingAnimationRunning) return;

            // RunJobs alone doesn't advance the headless platform's dispatcher timers.
            var frame = new DispatcherFrame();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var stop = timeout.Token.Register(() => frame.Continue = false);
            using var poll = DispatcherTimer.Run(() => {
                if (WindowsVisible() && main.TrackingAnimationRunning) return true;
                frame.Continue = false;
                return false;
            }, TimeSpan.FromMilliseconds(16), DispatcherPriority.Render);
            Dispatcher.UIThread.PushFrame(frame);
            Assert.True(!timeout.IsCancellationRequested && WindowsVisible() && !main.TrackingAnimationRunning,
                $"{phase}: timed out={timeout.IsCancellationRequested}, position={first.Position}, " +
                $"TrackingAnimationRunning={main.TrackingAnimationRunning}, windows visible={WindowsVisible()}, " +
                $"reduced motion={FluentMotion.ReducedMotion}");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnimatedReflowCanBeRetargetedAndExitStopsItsClock(bool reduceAnimations) => WithProject((main, panel, parts) => {
            Preferences.Default.ReduceAnimations = reduceAnimations;
            var agent = Start(panel);
            Inspect(0);
            Inspect(1);
            Inspect(2);
            var first = main.FindPianoRoll(parts[0]).Window!;
            WaitForReflow(main, agent, first, "Initial reflow");
            var position = first.Position;
            first.Position = new PixelPoint(position.X + 90, position.Y + 65);
            Click(agent.FindControl<Button>("ArrangeButton")!);
            Assert.Equal(!FluentMotion.ReducedMotion, main.TrackingAnimationRunning);
            WaitForReflow(main, agent, first, "Retargeted reflow");
            Assert.Equal(position, first.Position);
            main.FindPianoRoll(parts[1]).Window!.Close();
            HeadlessUi.Flush();
            panel.TrackAssistantEdits = false;
            Assert.False(main.TrackingAnimationRunning || agent.IsVisible || first.IsVisible);
        });
    }
}
