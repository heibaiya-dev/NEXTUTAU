using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.App.Views {
    /// <summary>
    /// NEXTUTAU 的 AI 侧边栏接线：开关面板，并把「当前工程 / 当前片段 / 选中音符」
    /// 同步给工具层。工具层所有调用都在 UI 线程上执行（它直接下 UCommand）。
    /// </summary>
    public partial class MainWindow {
        DispatcherTimer? assistantContextPump;
        CancellationTokenSource? assistantMotionCancellation;
        bool assistantOpen;

        void OnAssistantEditCompleted(IReadOnlyList<UCommand> commands, JsonElement arguments) {
            if (!AssistantPanel.TrackAssistantEdits || viewModel.Page != 1) return;
            var project = DocManager.Inst.Project;
            int? requestedTick = arguments.ValueKind == JsonValueKind.Object
                && arguments.TryGetProperty("start_tick", out var tick) && tick.ValueKind == JsonValueKind.Number
                && tick.TryGetInt32(out int start) ? start : null;
            var targets = commands.Select(command => {
                var part = command is ReplacePartCommand replacement ? replacement.newPart as UVoicePart
                    : (command.Impact.Part ?? (command as PartCommand)?.part) as UVoicePart;
                IEnumerable<UNote> notes = command switch {
                    NoteCommand edit => edit.Notes,
                    SetNotesSameExpressionCommand edit => edit.notes,
                    SetPhonemeExpressionCommand edit => edit.phoneme.Parent is UNote parent ? new[] { parent } : Array.Empty<UNote>(),
                    ExpCommand { Note: UNote note } => new[] { note },
                    _ => Array.Empty<UNote>(),
                };
                return (Part: part, Notes: notes, Tick: (command as ExpCommand)?.EditStartTick);
            }).Where(edit => edit.Part != null && project.parts.Contains(edit.Part))
                .GroupBy(edit => edit.Part!).Select(group => {
                    // Keep the position of deleted notes too, so we can show their former location.
                    var editedNotes = group.SelectMany(edit => edit.Notes).OrderBy(n => n.position).ToArray();
                    int? editTick = group.Select(edit => edit.Tick).Min();
                    int targetTick = editedNotes.FirstOrDefault()?.position ?? editTick ?? requestedTick ?? 0;
                    var note = editedNotes.FirstOrDefault(group.Key.notes.Contains);
                    if (note == null && (editedNotes.Length != 0 || editTick != null || requestedTick != null)) {
                        note = group.Key.notes.FirstOrDefault(n => n.position <= targetTick && targetTick < n.End)
                            ?? group.Key.notes.MinBy(n => Math.Abs((long)n.position - targetTick));
                    }
                    return (Part: group.Key, Tick: targetTick, Note: note);
                }).ToArray();
            if (targets.Length == 0) return;
            Dispatcher.UIThread.Post(() => {
                if (!AssistantPanel.TrackAssistantEdits || viewModel.Page != 1 || !ReferenceEquals(project, DocManager.Inst.Project)) return;
                for (int i = 0; i < targets.Length; i++) {
                    var (part, at, note) = targets[i];
                    var notes = OpenPianoRoll(part, part.position + at, detached: true, maximize: true,
                        activate: i == targets.Length - 1)?.ViewModel.NotesViewModel;
                    if (notes == null) continue;
                    // Wait for maximized bounds before centering in the editor viewport.
                    Dispatcher.UIThread.Post(() => {
                        if (!ReferenceEquals(notes.Part, part)) return;
                        if (note != null && part.notes.Contains(note)) {
                            notes.SelectNote(note);
                            notes.FocusNote(note);
                        } else {
                            notes.TickOffset = notes.ClampTickOffset(at - notes.ViewportTicks / 2);
                        }
                    }, DispatcherPriority.Background);
                }
            }, DispatcherPriority.Normal);
        }

        async void OnToggleAssistantSidebar(object? sender, RoutedEventArgs args) {
            await SetAssistantSidebarVisibleAsync(!assistantOpen);
        }

        async void OnAssistantCloseRequested(object? sender, EventArgs args) {
            await SetAssistantSidebarVisibleAsync(false);
        }

        async void OnAssistantQuestionRequested(object? sender, EventArgs e) {
            await SetAssistantSidebarVisibleAsync(true);
        }

        public async void AddPianoRollNotesToAssistant(UVoicePart part, IReadOnlyList<UNote> notes) {
            var project = DocManager.Inst.Project;
            if (viewModel.Page != 1 || project == null || !project.parts.Contains(part)) return;
            var selected = notes.Where(part.notes.Contains).Distinct().OrderBy(note => note.position).ToArray();
            if (selected.Length == 0) return;
            AssistantPanel.ViewModel.SelectedTab = ViewModels.Assistant.AssistantSidebarTab.Operate;
            AssistantPanel.ViewModel.IsTaskCenterOpen = false;
            await SetAssistantSidebarVisibleAsync(true);
            if (!assistantOpen || !ReferenceEquals(project, DocManager.Inst.Project) || !project.parts.Contains(part)) return;
            AssistantPanel.ViewModel.Chat.AttachNotes(new AssistantContext { Project = project, Part = part, SelectedNotes = selected });
            Activate();
            AssistantPanel.FocusInput();
        }

        async System.Threading.Tasks.Task SetAssistantSidebarVisibleAsync(bool show) {
            if ((show && viewModel.Page != 1) || assistantOpen == show) {
                return;
            }
            assistantOpen = show;
            AssistantToggleButton.Classes.Set("active", show);
            double x = AssistantPanel.IsVisible ? FluentMotion.EnsureTransform(AssistantPanel).X : 20;
            double opacity = AssistantPanel.IsVisible ? AssistantPanel.Opacity : 0;
            assistantMotionCancellation?.Cancel();
            FluentMotion.SetTransform(AssistantPanel, x);
            AssistantPanel.Opacity = opacity;
            var cancellation = new CancellationTokenSource();
            assistantMotionCancellation = cancellation;
            try {
                if (show) {
                    AssistantPanel.IsVisible = true;
                    RefreshAssistantContext();
                    StartAssistantContextPump();
                    await FluentMotion.SlideAsync(AssistantPanel, x, 0, opacity, 1, 200,
                        FluentMotion.Enter, cancellation.Token);
                    AssistantPanel.FocusInput();
                    Log.Information("NEXTUTAU assistant sidebar opened.");
                } else {
                    assistantContextPump?.Stop();
                    await FluentMotion.SlideAsync(AssistantPanel, x, 20, opacity, 0, 140,
                        FluentMotion.Exit, cancellation.Token);
                    AssistantPanel.IsVisible = false;
                }
            } catch (OperationCanceledException) {
                // 中途反向时保留当前屏幕值，由新动画接管。
            } finally {
                if (ReferenceEquals(assistantMotionCancellation, cancellation)) {
                    assistantMotionCancellation = null;
                }
                cancellation.Dispose();
            }
        }

        void CloseAssistantOnWelcomePage() {
            HideAssistantImmediately();
            AssistantPanel.UpdateContext(AssistantContext.Empty);
        }

        void HideAssistantImmediately() {
            assistantMotionCancellation?.Cancel();
            assistantContextPump?.Stop();
            assistantOpen = false;
            AssistantToggleButton.Classes.Set("active", false);
            AssistantPanel.IsVisible = false;
            AssistantPanel.Opacity = 0;
            AssistantPanel.ViewModel.Transcribe.Cancel();
        }

        /// <summary>
        /// 侧边栏可见期间每 400ms 同步一次上下文。比订阅每条命令通知便宜，
        /// 也不会漏掉键盘操作或外部改动导致的选择变化。
        /// </summary>
        void StartAssistantContextPump() {
            if (assistantContextPump != null) {
                if (!assistantContextPump.IsEnabled) {
                    assistantContextPump.Start();
                }
                return;
            }
            assistantContextPump = new DispatcherTimer {
                Interval = TimeSpan.FromMilliseconds(400),
            };
            assistantContextPump.Tick += (_, _) => {
                if (!AssistantPanel.IsEffectivelyVisible) {
                    assistantContextPump?.Stop();
                    return;
                }
                RefreshAssistantContext();
            };
            assistantContextPump.Start();
        }

        void RefreshAssistantContext() {
            var project = DocManager.Inst.Project;
            if (viewModel.Page != 1 || project == null) {
                // Clear the prior project selection in the view model and tool registry.
                AssistantPanel.UpdateContext(AssistantContext.Empty);
                return;
            }
            var part = SelectedVoicePartForAssistant();
            IReadOnlyList<UNote> notes = part != null
                ? SelectedNotesForAssistant(part)
                : Array.Empty<UNote>();
            var context = new AssistantContext {
                Project = project,
                Part = part,
                SelectedTrack = viewModel.TracksViewModel.SelectedTracks.Count == 1 ? viewModel.TracksViewModel.SelectedTracks[0] : null,
                SelectedNotes = notes,
            };
            AssistantPanel.UpdateContext(context);
            AssistantToolRegistry.Context = context;
        }

        UVoicePart? SelectedVoicePartForAssistant() {
            var project = DocManager.Inst.Project;
            var selected = viewModel.TracksViewModel.SelectedParts.OfType<UVoicePart>()
                .Where(part => project.parts.Contains(part)).Take(2).ToArray();
            if (selected.Length != 0) return selected.Length == 1 ? selected[0] : null;
            var editor = activeEditor?.IsEffectivelyVisible == true ? activeEditor : pianoRoll;
            var pianoPart = editor?.ViewModel.NotesViewModel.Part;
            if (editor?.IsEffectivelyVisible == true && pianoPart != null && project.parts.Contains(pianoPart)
                    && viewModel.TracksViewModel.SelectedTracks.Count == 0) return pianoPart;
            return null;
        }

        List<UNote> SelectedNotesForAssistant(UVoicePart part) {
            var editor = FindPianoRoll(part).Editor;
            var selection = editor?.IsEffectivelyVisible == true ? editor.ViewModel.NotesViewModel.Selection : null;
            return selection == null
                ? new List<UNote>()
                : selection.Where(part.notes.Contains).ToList();
        }
    }
}
