using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using OpenUtau.App.Updates;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using ReactiveUI;
using Serilog;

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

        void TryShowSponsorThanks() {
            if (!IsVisible || showingStartupNotices || hotfixes.Busy || Preferences.Default.SponsorThanksShown ||
                    !Preferences.Default.WelcomeGuideCompleted || viewModel.HasRecovery ||
                    !hotfixes.Plan.Has("sponsor-thanks")) return;

            // A manual scan can finish inside the updater. Recheck eligibility after it closes.
            if (OwnedWindows.FirstOrDefault(w => w.IsVisible) is { } child) {
                child.Closed -= RetrySponsorThanks;
                child.Closed += RetrySponsorThanks;
                return;
            }
            if (WindowState == WindowState.Minimized) {
                Activated -= RetrySponsorThanks;
                Activated += RetrySponsorThanks;
                return;
            }
            try {
                var dialog = new SponsorThanksDialog();
                var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
                if (screen != null) {
                    dialog.FitToScreen(screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling);
                }
                dialog.Opened += (_, _) => {
                    Preferences.Default.SponsorThanksShown = true;
                    Preferences.Save();
                };
                _ = dialog.ShowDialog(this);
            } catch (Exception e) {
                Log.Warning(e, "Could not show sponsor thanks");
            }
        }

        void RetrySponsorThanks(object? sender, EventArgs e) {
            Activated -= RetrySponsorThanks;
            Dispatcher.UIThread.Post(TryShowSponsorThanks, DispatcherPriority.Background);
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
            TryShowSponsorThanks();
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
