using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.App.Updates;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class UpdaterDialog : Window {
        public readonly UpdaterViewModel ViewModel;
        public UpdaterDialog() : this(null) { }
        internal UpdaterDialog(UpdateOffer? available) {
            InitializeComponent();
            DataContext = ViewModel = new UpdaterViewModel(available);
        }

        void OnClosing(object sender, WindowClosingEventArgs e) => ViewModel.OnClosing();
        public static bool CheckForUpdateEnabled { get; set; } = true;

        internal static async Task CheckOnStartupAsync(Action<UpdateOffer> show, CancellationToken token) {
            if (!CheckForUpdateEnabled || !OS.IsWindows() || !Preferences.Default.CheckForUpdatesOnStartup) return;
            try {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                if (!Preferences.Default.CheckForUpdatesOnStartup) return;
                var result = await Task.Run(() => UpdateChecks.CheckAsync(token), token);
                if (result == null) Log.Information("No newer NEXTUTAU update was found.");
                if (!token.IsCancellationRequested && result != null && Preferences.Default.CheckForUpdatesOnStartup
                        && result.Version.ToString() != Preferences.Default.SkipUpdate) show(result);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            } catch (Exception ex) {
                Log.Warning(ex, "Background update check failed");
            }
        }
    }
}
