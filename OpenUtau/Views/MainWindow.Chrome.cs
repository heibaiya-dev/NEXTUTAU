using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Performance;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        private void InitializeIntegratedChrome() {
            IntegratedToolbar.SizeChanged += (_, e) => UpdateToolbarLayout(e.NewSize.Width);
            IntegratedWindowTitleBar.Attach(this, CaptionText);
            Opened += (_, _) => {
                RefreshPerformanceSchedule(PerformanceProfile.Level);
                PerformanceProfile.Changed += RefreshPerformanceSchedule;
            };
            Activated += (_, _) => RefreshPerformanceSchedule(PerformanceProfile.Level);
            Closed += (_, _) => PerformanceProfile.Changed -= RefreshPerformanceSchedule;
        }

        private void RefreshPerformanceSchedule(int _) {
            ScheduleTitle.Text = PerformanceUiText.SettingsTitle;
            ScheduleLevel.Text = PerformanceUiText.CurrentLevel;
            AutomationProperties.SetName(PerformanceScheduleButton, PerformanceUiText.Summary);
            ToolTip.SetTip(PerformanceScheduleButton, PerformanceUiText.Summary);
        }

        private async void OpenPerformanceSchedule(object? sender, RoutedEventArgs e) =>
            await PerformancePickerCoordinator.ShowFromSettingsAsync(this);

        private void UpdateToolbarLayout(double width) {
            bool compact = width < 900;
            Grid.SetColumnSpan(IntegratedMenuScroll, compact ? 2 : 1);
            Grid.SetColumn(IntegratedTransport, compact ? 0 : 1);
            Grid.SetColumnSpan(IntegratedTransport, compact ? 2 : 1);
            Grid.SetRow(IntegratedTransport, compact ? 1 : 0);
        }

        private string CaptionText() {
            var fileName = System.IO.Path.GetFileName(DocManager.Inst.Project?.FilePath);
            return string.IsNullOrEmpty(fileName)
                ? viewModel.AppVersion : $"{(DocManager.Inst.ChangesSaved ? "" : "*")}{fileName}  —  {viewModel.AppVersion}";
        }
    }
}
