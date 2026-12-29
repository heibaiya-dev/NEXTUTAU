using System;
using System.Collections.Generic;
using OpenUtau.App.Updates;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class UpdaterViewModel {
        readonly HotfixService hotfixes;
        readonly bool ownsHotfixes;
        [Reactive] public partial string HotfixStatus { get; set; } = "";
        [Reactive] public partial string HotfixDetails { get; set; } = "";
        [Reactive] public partial bool CanInstallHotfix { get; set; }
        [Reactive] public partial bool CanCheckHotfix { get; set; }
        [Reactive] public partial bool HasHotfixOffer { get; set; }

        public string DeviceCode {
            get {
                try { return hotfixes.DeviceCode; }
                catch (Exception) { return ""; }
            }
        }
        public bool HotfixEnabled {
            get => HotfixService.Settings.Enabled;
            set {
                if (value == HotfixEnabled) return;
                Preferences.Default.HotfixesEnabled = value;
                this.RaisePropertyChanged();
                SaveHotfixSettings();
            }
        }
        public bool HotfixFeatures {
            get => Preferences.Default.HotfixFeatures;
            set {
                if (value == HotfixFeatures) return;
                Preferences.Default.HotfixFeatures = value;
                SaveHotfixSettings();
            }
        }
        public bool HotfixBeta {
            get => Preferences.Default.HotfixBeta;
            set {
                if (value == HotfixBeta) return;
                Preferences.Default.HotfixBeta = value;
                SaveHotfixSettings();
            }
        }

        void SaveHotfixSettings() {
            Preferences.Save();
            hotfixes.Reconfigure();
        }

        void RefreshHotfixStatus() {
            UpdateHotfixButtons();
            if (downloading || finished) return;
            var plan = hotfixes.Plan;
            string Text(string key, params object[] args) => string.Format(ThemeManager.GetString("hotfix." + key), args);
            var lines = new List<string>();
            if (plan.Package is { } patch) {
                lines.Add(Text(hotfixes.Offer == null ? "unsupported" : "package", patch.Title, patch.Package!.Version));
            }
            foreach (var active in plan.Active) lines.Add($"{active.Id} · {active.Title}");
            foreach (var gate in plan.Blocked) {
                if (gate.NeedsVersion) lines.Add(Text("minimum", gate.Patch.Title, gate.Patch.MinVersion!));
                if (gate.Missing.Length > 0) lines.Add(Text("requires", gate.Patch.Title, string.Join(", ", gate.Missing)));
            }
            HotfixDetails = string.Join(Environment.NewLine, lines);
            HotfixStatus = !HotfixEnabled ? Text("disabled") : hotfixes.Busy ? Text("checking") :
                hotfixes.Failed ? Text("failed", plan.Active.Length) : hotfixes.Revision == 0 ? Text("idle") :
                Text("active", plan.Active.Length, hotfixes.Revision);
        }

        void UpdateHotfixButtons() {
            CanCheckHotfix = HotfixEnabled && !hotfixes.Busy && !downloading && !finished;
            HasHotfixOffer = hotfixes.Offer != null;
            CanInstallHotfix = CanCheckHotfix && HasHotfixOffer;
        }

        public async void OnCheckHotfix() {
            if (CanCheckHotfix) await hotfixes.SyncAsync(true);
        }

        public async void OnInstallHotfix() {
            if (CanInstallHotfix && hotfixes.Offer is { } ready && hotfixes.Plan.Package is { } patch && hotfixes.CanInstall(patch)) {
                await InstallAsync(ready, patch);
            }
        }
    }
}
