using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Performance;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        const string CanaryV5Notice = "将暂时移除接入野狗 API 的大模型服务，已有充值不影响，余额用完后将无法再次使用，正在与模型提供方协商";
        bool showingGuide;
        bool showingStartupNotices;
        Task? guideTask;

        /// <summary>更新到新版本后先弹出公告，再按需显示首次使用教程和性能选择。</summary>
        internal void ShowStartupNotices() {
            if (showingStartupNotices) return;
            showingStartupNotices = true;
            Dispatcher.UIThread.Post(async () => {
                try {
                    if (!CanShowStartupNotices()) return;
                    await ShowUpdateNoticeAsync();
                    if (!CanShowStartupNotices()) return;
                    if (Preferences.Default.WelcomeGuideCompleted) {
                        await PerformancePickerCoordinator.ShowIfNeededAsync(this);
                    } else {
                        await ShowFirstRunGuideAsync();
                    }
                } catch (Exception error) {
                    Log.Error(error, "Could not show startup performance setup");
                } finally {
                    showingStartupNotices = false;
                    // A project or another dialog can preempt the first-run guide.
                    StartHotfixChecks(firstRun: false);
                    TryShowSponsorThanks();
                }
            }, DispatcherPriority.Background);
        }

        async Task ShowUpdateNoticeAsync() {
            if (Preferences.Default.CanaryV5NoticeShown) return;
            try {
                await MessageBox.Show(this, CanaryV5Notice, "NEXTUTAU · 模型服务提示", MessageBox.MessageBoxButtons.Ok);
                Preferences.Default.CanaryV5NoticeShown = true;
                Preferences.Save();
            } catch (Exception e) {
                Log.Error(e, "Could not show the update notice");
            }
        }

        internal void ShowFirstRunGuide() {
            Dispatcher.UIThread.Post(() => _ = ShowFirstRunGuideAsync(), DispatcherPriority.Background);
        }

        // Recovery and projects opened from the file manager take priority over first-run dialogs.
        bool CanShowStartupNotices() => IsVisible && viewModel.Page == 0 && !viewModel.HasRecovery &&
            !OwnedWindows.Any(window => window.IsVisible);

        async Task ShowFirstRunGuideAsync() {
            if (!Preferences.Default.WelcomeGuideCompleted && CanShowStartupNotices()) await ShowGuideAsync();
        }

        async void OnWelcomeGuide(object? sender, RoutedEventArgs args) => await ShowGuideAsync();

        async void OnModelResources(object? sender, RoutedEventArgs args) {
            await ShowGuideAsync(resourcesOnly: true);
        }

        async Task ShowGuideAsync(bool resourcesOnly = false) {
            if (guideTask != null) {
                await guideTask;
                return;
            }
            var current = ShowGuideCoreAsync(resourcesOnly);
            guideTask = current;
            try {
                await current;
            } finally {
                if (ReferenceEquals(guideTask, current)) guideTask = null;
            }
        }

        async Task ShowGuideCoreAsync(bool resourcesOnly) {
            if (showingGuide) return;
            showingGuide = true;
            try {
                var guide = new WelcomeGuide(resourcesOnly);
                await guide.ShowDialog(this);
                if (!IsVisible) return;
                // A manual retry may repair an offline project's failed phonemizers or renderer.
                // Revalidate once after the whole batch, including partial successes on cancel.
                if (guide.ProjectModelsAdded && DocManager.Inst.Project.parts.Count > 0) {
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                }
                if (AssistantPanel.HasContent) {
                    if (!resourcesOnly) AssistantPanel.ViewModel.Chat.RefreshModelStatus();
                    AssistantPanel.ViewModel.Transcribe.RefreshEngineStatus();
                }
                if (!resourcesOnly && !Preferences.Default.WelcomeGuideCompleted) {
                    Preferences.Default.WelcomeGuideCompleted = true;
                    Preferences.Save();
                    StartHotfixChecks(firstRun: true);
                }
            } catch (Exception e) {
                Log.Error(e, "Could not show the getting started guide");
            } finally {
                showingGuide = false;
            }
        }
    }
}
