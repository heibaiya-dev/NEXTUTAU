using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.App.Updates;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using ReactiveUI.SourceGenerators;
using Serilog;

namespace OpenUtau.App.ViewModels {
    public partial class UpdaterViewModel : ViewModelBase {
        public const string NextUtauRepository = "heibaiya-dev/NEXTUTAU";
        public const string NextUtauReleasesUrl = NextUtauRepoUrl + "/releases";
        public const string NextUtauRepoUrl = "https://github.com/" + NextUtauRepository;
        public const string LunaiDiscordInviteUrl = "https://discord.gg/GKSxrSd7mB";
        public const string LunaiSupportEmail = "lunaiproject@gmail.com";
        public const string VelopackPackId = "NEXTUTAU.Local";

        [Reactive] public partial string UpdaterStatus { get; set; } = string.Empty;
        [Reactive] public partial string ReleaseNotes { get; set; } = string.Empty;
        [Reactive] public partial bool HasReleaseNotes { get; set; }
        [Reactive] public partial bool UpdateAvailable { get; set; }
        [Reactive] public partial string ActionLabel { get; set; } = ThemeManager.GetString("updater.update");
        [Reactive] public partial string Mirror { get; set; } = string.Empty;
        [Reactive] public partial bool HasOffer { get; set; }
        [Reactive] public partial bool SkipVersion { get; set; }
        public bool CanAutoCheck => OS.IsWindows();
        public bool AutoCheck {
            get => Preferences.Default.CheckForUpdatesOnStartup;
            set {
                if (value == AutoCheck) return;
                Preferences.Default.CheckForUpdatesOnStartup = value;
                Preferences.Save();
            }
        }
        public Action? CloseApplication { get; set; }
        readonly CancellationTokenSource lifetime = new();
        UpdateOffer? offer;
        bool downloading;
        bool finished;

        public UpdaterViewModel() : this(null) { }
        internal UpdaterViewModel(UpdateOffer? ready) {
            UpdaterStatus = ThemeManager.GetString("updater.status.checking");
            if (ready != null) ShowOffer(ready);
            else _ = InitAsync();
        }

        async Task InitAsync() {
            if (!OS.IsWindows()) {
                UpdaterStatus = ThemeManager.GetString("updater.status.manual");
                return;
            }
            try {
                var found = await Task.Run(() => UpdateChecks.CheckAsync(lifetime.Token));
                if (lifetime.IsCancellationRequested) return;
                if (found == null) UpdaterStatus = ThemeManager.GetString("updater.status.notavailable");
                else ShowOffer(found);
            } catch (Exception e) {
                if (lifetime.IsCancellationRequested) return;
                Log.Warning(e, "Manual update check failed");
                UpdaterStatus = ThemeManager.GetString("updater.status.unknown");
            }
        }

        void ShowOffer(UpdateOffer found) {
            offer = found;
            HasOffer = true;
            UpdaterStatus = string.Format(ThemeManager.GetString("updater.status.available"), found.Version);
            ReleaseNotes = found.Info?.TargetFullRelease.NotesMarkdown?.Trim() ?? "";
            HasReleaseNotes = ReleaseNotes.Length > 0;
            SkipVersion = Preferences.Default.SkipUpdate == found.Version.ToString();
            if (found.Installer != null) {
                ActionLabel = ThemeManager.GetString("updater.setup");
                if (found.Installer.Sha256 == null) {
                    UpdaterStatus = ThemeManager.GetString("updater.nodigest");
                    return;
                }
            } else ActionLabel = ThemeManager.GetString("updater.restart");
            UpdateAvailable = true;
        }

        public void OnGithub() {
            try { OS.OpenWeb(NextUtauReleasesUrl); }
            catch (Exception e) { DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e)); }
        }

        public async void OnUpdate() {
            if (offer == null || !UpdateAvailable || downloading || lifetime.IsCancellationRequested) return;
            if (!DocManager.Inst.ChangesSaved && offer.Installer == null) {
                UpdaterStatus = ThemeManager.GetString("updater.savefirst");
                return;
            }
            UpdateAvailable = false;
            downloading = true;
            UpdaterStatus = ThemeManager.GetString("updater.probing");
            var token = lifetime.Token;
            try {
                var folder = await offer.DownloadAsync(percent => Dispatcher.UIThread.Post(() => {
                    if (downloading && !token.IsCancellationRequested && percent > 0) UpdaterStatus = $"{percent}%";
                }), host => Dispatcher.UIThread.Post(() => {
                    if (!token.IsCancellationRequested) Mirror = string.Format(ThemeManager.GetString("updater.source"), host);
                }), token);
                downloading = false;
                token.ThrowIfCancellationRequested();
                if (folder != null) {
                    // A legacy Setup may install into a different location than portable mode.
                    OS.OpenFolder(folder);
                    finished = true;
                    UpdaterStatus = ThemeManager.GetString("updater.downloaded");
                    return;
                }
                if (!DocManager.Inst.ChangesSaved) {
                    UpdaterStatus = ThemeManager.GetString("updater.savefirst");
                    UpdateAvailable = true;
                    return;
                }
                UpdaterStatus = ThemeManager.GetString("updater.status.installing");
                offer.Manager!.WaitExitThenApplyUpdates(offer.Info!.TargetFullRelease, silent: false, restart: true);
                finished = true;
                CloseApplication?.Invoke();
            } catch (Exception e) {
                if (token.IsCancellationRequested) return;
                Log.Warning(e, "Update download failed");
                UpdateAvailable = true;
                Mirror = string.Empty;
                UpdaterStatus = ThemeManager.GetString("updater.failed");
            } finally {
                downloading = false;
            }
        }

        public void OnClosing() {
            lifetime.Cancel();
            if (finished || offer == null) return;
            string version = offer.Version.ToString();
            if (!SkipVersion && Preferences.Default.SkipUpdate != version) return;
            Preferences.Default.SkipUpdate = SkipVersion ? version : "";
            Preferences.Save();
        }
    }
}
