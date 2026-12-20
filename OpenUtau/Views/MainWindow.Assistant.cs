using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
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

        void SizeDockedAssistant(double width) {
            if (tracking != null) return;
            bool overlay = width < 960;
            Grid.SetColumn(AssistantPanel, overlay ? 0 : 1);
            Grid.SetColumnSpan(AssistantPanel, overlay ? 2 : 1);
            AssistantPanel.Width = Math.Clamp(width - 12, 0, 460);
        }

        async void OnToggleAssistantSidebar(object? sender, RoutedEventArgs args) {
            if (tracking != null) {
                tracking.BringForward();
                return;
            }
            await SetAssistantSidebarVisibleAsync(!assistantOpen);
        }

        async void OnAssistantCloseRequested(object? sender, EventArgs args) {
            await SetAssistantSidebarVisibleAsync(false);
        }

        async void OnAssistantQuestionRequested(object? sender, EventArgs e) {
            await SetAssistantSidebarVisibleAsync(true);
            tracking?.BringForward();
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
            if (tracking != null) tracking.BringForward();
            else Activate();
            AssistantPanel.FocusInput();
        }

        async System.Threading.Tasks.Task SetAssistantSidebarVisibleAsync(bool show) {
            if ((show && viewModel.Page != 1) || assistantOpen == show) {
                return;
            }
            if (!show) StopTracking();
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
                    AssistantPanel.ViewModel.Chat.RefreshContext = RefreshAssistantContext;
                    AssistantPanel.ViewModel.Chat.RefreshModelStatus();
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
            StopTracking();
            assistantMotionCancellation?.Cancel();
            assistantContextPump?.Stop();
            assistantOpen = false;
            AssistantToggleButton.Classes.Set("active", false);
            AssistantPanel.IsVisible = false;
            AssistantPanel.Opacity = 0;
            if (AssistantPanel.HasContent) AssistantPanel.ViewModel.Transcribe.Cancel();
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
