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
                Preferences.Default.HotfixesEnabled ??= HotfixService.Settings.Enabled;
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
        internal UpdaterViewModel(UpdateOffer? ready, HotfixService? service = null) {
            hotfixes = service ?? new HotfixService();
            ownsHotfixes = service == null;
            hotfixes.Changed += RefreshHotfixStatus;
            RefreshHotfixStatus();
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
            if (offer != null && UpdateAvailable) await InstallAsync(offer, null);
        }

        async Task InstallAsync(UpdateOffer selected, HotfixPatch? patch) {
            if (downloading || finished || lifetime.IsCancellationRequested) return;
            void Status(string text) {
                if (patch == null) UpdaterStatus = text;
                else HotfixStatus = text;
            }
            if (!DocManager.Inst.ChangesSaved && selected.Installer == null) {
                Status(ThemeManager.GetString("updater.savefirst"));
                return;
            }
            bool restore = UpdateAvailable;
            UpdateAvailable = false;
            downloading = true;
            CanInstallHotfix = CanCheckHotfix = false;
            Status(ThemeManager.GetString("updater.probing"));
            var token = lifetime.Token;
            try {
                if (patch != null && !await hotfixes.ConfirmEligibilityAsync(patch, token)) {
                    Status(ThemeManager.GetString("hotfix.withdrawn"));
                    return;
                }
                var folder = await selected.DownloadAsync(percent => Dispatcher.UIThread.Post(() => {
                    if (downloading && !token.IsCancellationRequested && percent > 0) Status($"{percent}%");
                }), host => Dispatcher.UIThread.Post(() => {
                    if (!token.IsCancellationRequested) Mirror = string.Format(ThemeManager.GetString("updater.source"), host);
                }), token);
                token.ThrowIfCancellationRequested();
                if (folder != null) {
                    // A legacy Setup may install into a different location than portable mode.
                    OS.OpenFolder(folder);
                    finished = true;
                    UpdaterStatus = ThemeManager.GetString("updater.downloaded");
                    return;
                }
                if (patch != null && !await hotfixes.ConfirmEligibilityAsync(patch, token)) {
                    Status(ThemeManager.GetString("hotfix.withdrawn"));
                    return;
                }
                token.ThrowIfCancellationRequested();
                if (!DocManager.Inst.ChangesSaved) {
                    Status(ThemeManager.GetString("updater.savefirst"));
                    return;
                }
                Status(ThemeManager.GetString("updater.status.installing"));
                selected.Manager!.WaitExitThenApplyUpdates(selected.Info!.TargetFullRelease, silent: false, restart: true);
                finished = true;
                CloseApplication?.Invoke();
            } catch (Exception e) {
                if (token.IsCancellationRequested) return;
                Log.Warning(e, "Update download failed");
                Mirror = string.Empty;
                Status(ThemeManager.GetString("updater.failed"));
            } finally {
                downloading = false;
                if (!finished && !token.IsCancellationRequested) {
                    UpdateAvailable |= restore;
                    UpdateHotfixButtons();
                }
            }
        }

        public void OnClosing() {
            hotfixes.Changed -= RefreshHotfixStatus;
            if (ownsHotfixes) hotfixes.Dispose();
            lifetime.Cancel();
            if (finished || offer == null) return;
            string version = offer.Version.ToString();
            if (!SkipVersion && Preferences.Default.SkipUpdate != version) return;
            Preferences.Default.SkipUpdate = SkipVersion ? version : "";
            Preferences.Save();
        }
    }
}
