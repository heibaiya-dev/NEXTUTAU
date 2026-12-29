using System;
using Avalonia.Controls.Notifications;
using OpenUtau.App.Updates;
using OpenUtau.Core;
using ReactiveUI;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        readonly HotfixService hotfixes;
        HotfixSyncDialog? syncDialog;
        string? notifiedPackage;
        bool hotfixesStarted;

        void StartHotfixChecks(bool firstRun) {
            if (hotfixesStarted || !UpdaterDialog.CheckForUpdateEnabled || !IsVisible) return;
            hotfixesStarted = true;
            hotfixes.Changed += ApplyHotfixes;
            hotfixes.Progress += ReportHotfixProgress;
            hotfixes.Start(firstRun);
        }

        void ReportHotfixProgress(int done, int total) {
            if (!IsVisible || total < HotfixSyncDialog.Threshold) return;
            if (done == 0 && syncDialog == null) {
                var window = syncDialog = new HotfixSyncDialog();
                window.Closed += (_, _) => { if (syncDialog == window) syncDialog = null; };
                window.Show(this);
            }
            syncDialog?.Report(done, total);
        }

        void ApplyHotfixes() {
            if (!IsVisible) return;
            var plan = hotfixes.Plan;
            ProjectHomeView.SetRecentSearchEnabled(plan.Has("recent-search"));
            if (viewModel.CompactTitle != plan.Has("compact-title")) {
                viewModel.CompactTitle = !viewModel.CompactTitle;
                viewModel.RaisePropertyChanged(nameof(viewModel.Title));
            }
            if (hotfixes.Busy) return;
            syncDialog?.Finish(hotfixes.Failed);
            syncDialog = null;
            if (hotfixes.Offer != null && plan.Package is { } patch && patch.Id != notifiedPackage) {
                notifiedPackage = patch.Id;
                if (updateDialog == null) {
                    notificationManager.Show(new Notification(ThemeManager.GetString("hotfix.available"), patch.Title,
                        NotificationType.Information, TimeSpan.FromSeconds(10), () => {
                            ShowUpdate(null);
                            updateDialog?.ShowHotfixes();
                        }));
                }
            }
        }
    }
}
