using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        TrackingSession? tracking;
        internal bool TrackingAnimationRunning => tracking?.Motion.Running == true;

        void OnTrackingChanged(object? sender, EventArgs args) {
            if (!AssistantPanel.TrackAssistantEdits) { StopTracking(); return; }
            if (tracking != null) return;
            if (!assistantOpen || viewModel.Page != 1 || !IsVisible) {
                AssistantPanel.TrackAssistantEdits = false;
                return;
            }
            assistantMotionCancellation?.Cancel();
            FluentMotion.SetTransform(AssistantPanel, 0);
            AssistantPanel.Opacity = 1;
            try {
                tracking = new TrackingSession(this);
                tracking.Start();
            } catch (Exception ex) {
                Log.Error(ex, "Could not start Agent tracking");
                StopTracking();
                AssistantPanel.TrackAssistantEdits = false;
                _ = MessageBox.ShowError(this, ex);
            }
        }

        void StopTracking(bool alreadyClosing = false) {
            if (tracking is not { } session) return;
            tracking = null;
            AssistantPanel.TrackAssistantEdits = false;
            session.Stop(alreadyClosing);
        }

        // One session owns only the windows it opened. Existing editors are borrowed, with
        // their original native geometry and docking state preserved for the end of tracking.
        sealed class TrackingSession(MainWindow main) {
            enum Origin { New, Docked, Floating }
            sealed record Roll(PianoRoll Editor, PianoRollDetachedWindow Window, Origin Origin,
                    bool WasVisible, bool WasFullscreen, WindowState State, PixelPoint Position, double Width, double Height) {
                public AssistantPartActivity Activity { get; set; } = null!;
                public AssistantPartActivity? LastEdit { get; set; }
                public bool NeedsShow { get; set; }
                public UNote[] AutomaticSelection { get; set; } = [];
                public double ZoomX { get; } = Editor.ViewModel.NotesViewModel.TickWidth;
                public double ZoomY { get; } = Editor.ViewModel.NotesViewModel.TrackHeight;
                public bool Visible => NeedsShow || (Window.IsVisible && Window.WindowState != WindowState.Minimized);
            }

            readonly AgentTrackingWindow agent = new();
            readonly AssistantSidebar panel = main.AssistantPanel;
            readonly List<Roll> rolls = new();
            readonly List<AssistantPartActivity> pending = new();
            internal readonly TrackingWindowMotion Motion = new();
            Roll? latest;
            bool arranging, queued;
            int generation;
            bool Active => ReferenceEquals(main.tracking, this);

            public void Start() {
                var layout = Layout(0, main);
                panel.ChangeHost(true, () => {
                    main.WorkspaceGrid.Children.Remove(panel);
                    main.UpdateLayout();
                    panel.HorizontalAlignment = HorizontalAlignment.Stretch;
                    panel.Margin = default;
                    panel.Width = double.NaN;
                    agent.PanelHost.Content = panel;
                    TrackingWindowMotion.Place(agent, Entrance(layout.Agent, layout.Scale), layout.Scale);
                    // No owner or modal relationship. This is an independent OS top-level,
                    // with its own taskbar entry, keyboard focus, and topmost z-order band.
                    agent.Show();
                });
                agent.Closing += Closing;
                agent.ArrangeRequested += Arrange;
                agent.Screens.Changed += ScreensChanged;
                AssistantToolRegistry.PartActivity += Follow;
                Motion.Arrange([(agent, layout.Agent)], layout.Scale, () => { });
                main.StartAssistantContextPump();
                panel.FocusInput();
            }

            void Closing(object? sender, WindowClosingEventArgs e) => main.StopTracking(alreadyClosing: true);
            void ScreensChanged(object? sender, EventArgs e) => QueueArrange();

            public void BringForward() {
                if (agent.WindowState == WindowState.Minimized) agent.WindowState = WindowState.Normal;
                agent.Activate();
                panel.FocusInput();
            }

            public void Stop(bool alreadyClosing) {
                AssistantToolRegistry.PartActivity -= Follow;
                agent.Closing -= Closing;
                agent.ArrangeRequested -= Arrange;
                agent.Screens.Changed -= ScreensChanged;
                Reset();
                panel.ChangeHost(false, () => {
                    agent.PanelHost.Content = null;
                    if (agent.IsVisible) agent.UpdateLayout();
                    panel.HorizontalAlignment = HorizontalAlignment.Right;
                    panel.Margin = new Thickness(0, 0, 12, 8);
                    if (!main.WorkspaceGrid.Children.Contains(panel)) main.WorkspaceGrid.Children.Add(panel);
                    main.SizeDockedAssistant(main.WorkspaceGrid.Bounds.Width);
                });
                agent.Topmost = false;
                if (!alreadyClosing) agent.Close();
                if (main.IsVisible && main.viewModel.Page == 1) {
                    main.StartAssistantContextPump();
                    main.RefreshAssistantContext();
                }
            }

            public void Reset() {
                generation++;
                pending.Clear();
                queued = false;
                Motion.Stop();
                latest = null;
                foreach (var roll in rolls.ToArray()) Release(roll);
                if (Active) agent.ShowActivity(null, 0);
            }

            void Release(Roll roll) {
                var (editor, window) = (roll.Editor, roll.Window);
                rolls.Remove(roll);
                window.PropertyChanged -= WindowChanged;
                if (latest == roll) latest = null;
                if (main.FindPianoRollWindow(editor) != window) return; // redocked by the user
                var selection = editor.ViewModel.NotesViewModel.Selection;
                if (roll.AutomaticSelection.Length > 0 && selection.SequenceEqual(roll.AutomaticSelection)) {
                    selection.SelectNone();
                    MessageBus.Current.SendMessage(new NotesSelectionEvent(selection));
                }
                if (roll.Origin == Origin.New && main.floatingEditors.Remove((editor, window))) {
                    if (main.activeEditor == editor) main.activeEditor = null;
                    window.ForceClose();
                    editor.Dispose();
                    return;
                }
                editor.ViewModel.NotesViewModel.TickWidth = roll.ZoomX;
                editor.ViewModel.NotesViewModel.TrackHeight = roll.ZoomY;
                if (roll.Origin == Origin.Docked && main.pianoRollWindow == window) {
                    window.ForceClose();
                    main.pianoRollWindow = null;
                    main.PianoRollContainer.Content = editor;
                    main.viewModel.ShowPianoRoll = roll.WasVisible && DocManager.Inst.Project.parts.Contains(roll.Activity.Part);
                    if (main.viewModel.ShowPianoRoll && roll.WasFullscreen) main.SetPianoRollFullscreen(true);
                    editor.NotifyDetachedLayoutChanged();
                    return;
                }
                if (!roll.WasVisible) window.Hide();
                window.WindowState = WindowState.Normal;
                window.Position = roll.Position;
                window.Width = roll.Width;
                window.Height = roll.Height;
                window.WindowState = roll.State;
                window.MarkTracking(null, false);
            }

            public void RemoveUnloaded() {
                bool changed = false;
                foreach (var roll in rolls.ToArray()) {
                    var part = roll.Editor.ViewModel.NotesViewModel.Part;
                    if (main.FindPianoRollWindow(roll.Editor) == roll.Window && part != null && DocManager.Inst.Project.parts.Contains(part)) {
                        if (roll.Activity.Part != part) {
                            roll.LastEdit = null;
                            roll.Activity = roll.Activity with { Part = part, Notes = [], Tick = null };
                        }
                        continue;
                    }
                    Release(roll);
                    changed = true;
                }
                if (changed) QueueArrange();
            }

            bool Accept(AssistantPartActivity activity) => Active && main.viewModel.Page == 1
                && (string.IsNullOrEmpty(activity.SessionId) || activity.SessionId == panel.ViewModel.Chat.SessionId)
                && ReferenceEquals(activity.Project, DocManager.Inst.Project) && activity.Project.parts.Contains(activity.Part);

            void Follow(AssistantPartActivity activity) {
                if (!Accept(activity)) return;
                // Deliver after the tool has restored its selection context and released its
                // undo group. A burst of operations on one part only needs its last viewport.
                pending.Add(activity);
                if (pending.Count != 1) return;
                int version = generation;
                Dispatcher.UIThread.Post(() => {
                    if (!Active || version != generation) return;
                    // A verification read in the same burst must not replace the actual edit.
                    var changes = pending.Where(Accept).Reverse().GroupBy(a => a.Part)
                        .Select(group => group.FirstOrDefault(a => a.IsEdit) ?? group.First()).Reverse().ToArray();
                    pending.Clear();
                    bool arrange = false;
                    foreach (var change in changes) {
                        try {
                            var roll = rolls.Find(r => ReferenceEquals(r.Editor.ViewModel.NotesViewModel.Part, change.Part)
                                && main.FindPianoRollWindow(r.Editor) == r.Window);
                            if (roll == null) {
                                roll = Borrow(change);
                                roll.Window.PropertyChanged += WindowChanged;
                                rolls.Add(roll);
                                arrange = true;
                            }
                            roll.Activity = change;
                            latest = roll;
                            if (roll.Window.WindowState != WindowState.Normal || !roll.Window.IsVisible) {
                                roll.NeedsShow = true;
                                arrange = true;
                            }
                            var vm = roll.Editor.ViewModel.NotesViewModel;
                            if (change.IsEdit && (change.Notes.Count > 0 || change.Tick.HasValue)) {
                                if (change.ToolName is "generate_smart_pitch" or "draw_pitch_curve" or "apply_pitch_formula")
                                    vm.ShowFinalPitch = true;
                                roll.LastEdit = change;
                                roll.Editor.HighlightAgentEdits(change.Part, change.Notes);
                                // Keep the original automatic selection in new rolls, but don't
                                // commandeer a user's selection in an existing editor.
                                if (roll.Origin == Origin.New && (vm.Selection.IsEmpty || vm.Selection.SequenceEqual(roll.AutomaticSelection))) {
                                    roll.AutomaticSelection = change.Notes.Where(change.Part.notes.Contains).ToArray();
                                    vm.Selection.Select(roll.AutomaticSelection);
                                    MessageBus.Current.SendMessage(new NotesSelectionEvent(vm.Selection));
                                }
                            }
                            Center(roll);
                        } catch (Exception error) {
                            Log.Warning(error, "Could not follow an Agent operation in the piano roll");
                        }
                    }
                    if (arrange) Arrange();
                    else if (changes.Length > 0) {
                        UpdateHighlights();
                        if (latest?.Window.IsVisible == true) TrackingWindowMotion.Reveal(latest.Window);
                    }
                }, DispatcherPriority.Normal);
            }

            Roll Borrow(AssistantPartActivity change) {
                var (editor, window) = main.FindPianoRoll(change.Part);
                bool fullscreen = main.viewModel.PianoRollFullscreen;
                bool visible = window?.IsVisible ?? main.viewModel.ShowPianoRoll;
                Origin origin;
                if (editor == null) {
                    origin = Origin.New;
                    (editor, window) = main.CreateAdditionalPianoRoll();
                    LoadEditor(editor, change.Part, change.Part.position + (change.Tick ?? 0));
                } else if (window == null) {
                    origin = Origin.Docked;
                    window = main.FloatDockedEditor(editor);
                } else {
                    origin = Origin.Floating;
                }
                var state = window.WindowState;
                window.WindowState = WindowState.Normal;
                return new Roll(editor, window, origin, visible, fullscreen, state, window.Position, window.Width, window.Height) { Activity = change };
            }

            void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
                if (arranging || !Active) return;
                if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty &&
                        (e.OldValue is WindowState.Minimized || e.NewValue is WindowState.Minimized)) QueueArrange();
            }

            void QueueArrange() {
                if (queued || !Active) return;
                queued = true;
                int version = generation;
                Dispatcher.UIThread.Post(() => {
                    if (!Active || version != generation) return;
                    RemoveUnloaded();
                    queued = false;
                    Arrange();
                }, DispatcherPriority.Background);
            }

            TrackingWindowLayout Layout(int count, Window anchor) {
                var screen = anchor.Screens.ScreenFromWindow(anchor) ?? anchor.Screens.Primary;
                return TrackingWindowLayout.Create(screen?.WorkingArea ?? TrackingWindowMotion.Frame(main),
                    screen?.Scaling ?? main.RenderScaling, count);
            }

            static PixelRect Entrance(PixelRect target, double scale) {
                int offset = (int)Math.Round(24 * scale);
                int dx = Math.Clamp(target.Width - (int)Math.Ceiling(310 * scale), 0, offset);
                int dy = Math.Clamp(target.Height - (int)Math.Ceiling(200 * scale), 0, offset);
                return new PixelRect(target.X + dx, target.Y + dy, target.Width - dx, target.Height - dy);
            }

            void UpdateHighlights() {
                if (latest?.Visible != true) latest = rolls.LastOrDefault(roll => roll.Visible);
                agent.ShowActivity(latest?.Activity, rolls.Count(roll => roll.Visible));
                foreach (var roll in rolls) roll.Window.MarkTracking(roll.Activity.AgentName, latest == roll);
            }

            void Arrange() {
                if (!Active || arranging) return;
                arranging = true;
                try {
                    if (agent.WindowState == WindowState.Maximized) agent.WindowState = WindowState.Normal;
                    UpdateHighlights();
                    var visible = rolls.Where(roll => roll.Visible).ToArray();
                    var layout = Layout(visible.Length, agent);
                    var targets = new List<(Window, PixelRect)> { (agent, layout.Agent) };
                    for (int i = 0; i < visible.Length; i++) {
                        var roll = visible[i];
                        var window = roll.Window;
                        var rect = layout.Editors[i];
                        window.WindowState = WindowState.Normal;
                        if (!window.IsVisible) {
                            TrackingWindowMotion.Place(window, Entrance(rect, layout.Scale), layout.Scale);
                            window.ShowActivated = false;
                            try { window.Show(); }
                            finally { window.ShowActivated = true; }
                            Center(roll);
                        }
                        roll.NeedsShow = false;
                        if (roll != latest) TrackingWindowMotion.Reveal(window);
                        targets.Add((window, rect));
                    }
                    if (latest != null) TrackingWindowMotion.Reveal(latest.Window);
                    int version = generation;
                    Motion.Arrange(targets, layout.Scale, () => Dispatcher.UIThread.Post(() => {
                        if (!Active || version != generation) return;
                        foreach (var roll in visible) Center(roll);
                    }, DispatcherPriority.Background));
                } finally { arranging = false; }
            }

            static void Center(Roll roll) {
                var vm = roll.Editor.ViewModel.NotesViewModel;
                var activity = roll.LastEdit ?? roll.Activity;
                if (vm.Part != activity.Part || !roll.Window.IsVisible) return;
                if (roll.LastEdit != null) {
                    var notes = activity.Notes.Where(activity.Part.notes.Contains).ToArray();
                    vm.FocusAgentEdits(notes, activity.Tick, roll.ZoomX, roll.ZoomY);
                } else if (activity.Notes.FirstOrDefault(activity.Part.notes.Contains) is { } note) vm.FocusNote(note);
                else if (activity.Tick is int tick) vm.TickOffset = vm.ClampTickOffset(tick - vm.ViewportTicks / 2);
            }
        }

        PianoRollDetachedWindow? FindPianoRollWindow(PianoRoll editor) => ReferenceEquals(editor, pianoRoll)
            ? pianoRollWindow : floatingEditors.FirstOrDefault(entry => ReferenceEquals(entry.Editor, editor)).Window;
    }
}
