using System;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        bool showingGuide;

        internal void ShowFirstRunGuide() {
            // A recovery or a project opened from the file manager takes priority.
            if (Preferences.Default.WelcomeGuideCompleted || viewModel.HasRecovery || viewModel.Page != 0) return;
            Dispatcher.UIThread.Post(async () => {
                if (IsVisible && viewModel.Page == 0 && !viewModel.HasRecovery) await ShowGuideAsync();
            }, DispatcherPriority.Background);
        }

        async void OnWelcomeGuide(object? sender, RoutedEventArgs args) => await ShowGuideAsync();

        async void OnModelResources(object? sender, RoutedEventArgs args) {
            await ShowGuideAsync(resourcesOnly: true);
        }

        async Task ShowGuideAsync(bool resourcesOnly = false) {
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
                }
            } catch (Exception e) {
                Log.Error(e, "Could not show the getting started guide");
            } finally {
                showingGuide = false;
            }
        }
    }
}
