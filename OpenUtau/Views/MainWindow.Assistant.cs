using System;
using System.Collections.Generic;
using System.Linq;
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

        async void OnToggleAssistantSidebar(object? sender, RoutedEventArgs args) {
            await SetAssistantSidebarVisibleAsync(!assistantOpen);
        }

        async void OnAssistantCloseRequested(object? sender, EventArgs args) {
            await SetAssistantSidebarVisibleAsync(false);
        }

        async System.Threading.Tasks.Task SetAssistantSidebarVisibleAsync(bool show) {
            if (assistantOpen == show && assistantMotionCancellation == null) {
                return;
            }
            assistantOpen = show;
            assistantMotionCancellation?.Cancel();
            var cancellation = new CancellationTokenSource();
            assistantMotionCancellation = cancellation;
            try {
                if (show) {
                    AssistantPanel.IsVisible = true;
                    RefreshAssistantContext();
                    StartAssistantContextPump();
                    await FluentMotion.SlideAsync(AssistantPanel, 28, 0, 0, 1, 260,
                        FluentMotion.Enter, cancellation.Token);
                    AssistantPanel.FocusInput();
                    Log.Information("NEXTUTAU assistant sidebar opened.");
                } else {
                    assistantContextPump?.Stop();
                    await FluentMotion.SlideAsync(AssistantPanel, 0, 28, 1, 0, 170,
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
                if (!AssistantPanel.IsVisible) {
                    assistantContextPump?.Stop();
                    return;
                }
                RefreshAssistantContext();
            };
            assistantContextPump.Start();
        }

        void RefreshAssistantContext() {
            var project = DocManager.Inst.Project;
            if (project == null) {
                // 没有工程时不写 Registry.Context（为 null 时工具会自行推断并给出中文失败）。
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
                SelectedNotes = notes,
            };
            AssistantPanel.UpdateContext(context);
            AssistantToolRegistry.Context = context;
        }

        UVoicePart? SelectedVoicePartForAssistant() {
            var project = DocManager.Inst.Project;
            var pianoPart = pianoRoll?.ViewModel?.NotesViewModel?.Part;
            if (pianoPart != null && project.parts.Contains(pianoPart)) {
                return pianoPart;
            }
            return viewModel.TracksViewModel.SelectedParts
                .OfType<UVoicePart>()
                .FirstOrDefault(part => project.parts.Contains(part));
        }

        List<UNote> SelectedNotesForAssistant(UVoicePart part) {
            var selection = pianoRoll?.ViewModel?.NotesViewModel?.Selection;
            return selection == null
                ? new List<UNote>()
                : selection.Where(part.notes.Contains).ToList();
        }
    }
}
