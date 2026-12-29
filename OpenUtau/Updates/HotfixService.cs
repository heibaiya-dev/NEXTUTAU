using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App.Updates {
    // Owned by the main window. UI changes, first-run and periodic checks all use one queue.
    internal sealed class HotfixService : IDisposable {
        readonly HotfixStore store;
        readonly Func<HotfixEnvironment> environment;
        readonly SemaphoreSlim gate = new(1, 1);
        readonly CancellationTokenSource lifetime = new();
        CancellationTokenSource? checking;
        HotfixSnapshot? snapshot;
        HotfixEnvironment? device;
        DateTimeOffset retryAfter;
        bool started;
        IDisposable? networkRefresh;
        bool watchingNetwork;
        internal bool Busy { get; private set; }
        internal bool Failed { get; private set; }
        internal long Revision => snapshot?.Catalog.Revision ?? 0;
        internal string DeviceCode => device?.DeviceCode ?? HotfixDevice.Code.Value;
        internal HotfixPlan Plan { get; private set; } = HotfixPlan.Empty;
        internal UpdateOffer? Offer { get; private set; }
        internal event Action? Changed;
        internal event Action<int, int>? Progress;
        internal static HotfixSettings Settings => new(Preferences.Default.HotfixesEnabled ?? Preferences.Default.CheckForUpdatesOnStartup,
            Preferences.Default.HotfixFeatures, Preferences.Default.HotfixBeta);

        internal HotfixService() : this(new HotfixStore(new HotfixSource(UpdateChecks.Metadata),
            Path.Combine(PathManager.Inst.DataPath, "Hotfixes"), AppReleaseVersion.PackageVersion, OS.GetUpdaterRid()), HotfixDevice.Current) { }

        internal HotfixService(HotfixStore store, Func<HotfixEnvironment> environment) {
            this.store = store;
            this.environment = environment;
        }

        internal void Start(bool firstRun) {
            if (started) return;
            started = true;
            try {
                NetworkChange.NetworkAddressChanged += OnNetworkChange;
                watchingNetwork = true;
            } catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) {
                Log.Debug("Network change notifications unavailable; using periodic regional checks.");
            }
            _ = RunAsync(firstRun, lifetime.Token);
        }

        // Interface changes only invalidate eligibility; interface addresses are never used to infer location.
        void OnNetworkChange(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() => {
            if (lifetime.IsCancellationRequested || !Settings.Enabled || device == null || snapshot == null ||
                    store.RegionalRules(snapshot.Catalog, Settings, device, DateTimeOffset.Now).Length == 0) return;
            checking?.Cancel();
            snapshot = snapshot with { Location = null };
            Plan = store.Apply(snapshot, Settings, device, DateTimeOffset.Now);
            Offer = null;
            Changed?.Invoke();
            networkRefresh?.Dispose();
            networkRefresh = DispatcherTimer.RunOnce(() => _ = SyncAsync(false), TimeSpan.FromSeconds(3));
        });

        async Task RunAsync(bool firstRun, CancellationToken token) {
            try {
                await SyncAsync(firstRun);
                while (!token.IsCancellationRequested) {
                    await Task.Delay(NextDelay(snapshot, retryAfter, DateTimeOffset.Now), token);
                    await SyncAsync(false);
                }
            } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        // Base the timer on the start of the last check, including across restarts. Don't add
        // the download duration to every interval, or wait a whole interval for a nearly due cache.
        internal static TimeSpan NextDelay(HotfixSnapshot? cached, DateTimeOffset retry, DateTimeOffset now) {
            var interval = HotfixSnapshot.ScanInterval;
            var next = retry != default ? retry : (cached?.CheckedAt ?? now) + interval;
            if (retry == default && cached != null && cached.Catalog.ExpiresAt < next) next = cached.Catalog.ExpiresAt;
            return next <= now || next - now > interval ? interval : next - now;
        }

        internal void Reconfigure() {
            checking?.Cancel();
            Offer = null;
            if (snapshot != null) snapshot = snapshot with { Location = null };
            Plan = device == null ? HotfixPlan.Empty : store.Apply(snapshot, Settings, device, DateTimeOffset.UtcNow);
            Changed?.Invoke();
            if (Settings.Enabled) _ = SyncAsync(true);
        }

        internal async Task SyncAsync(bool force) {
            if (!Settings.Enabled || lifetime.IsCancellationRequested) return;
            var life = lifetime.Token;
            try {
                await gate.WaitAsync(life);
            } catch (OperationCanceledException) { return; }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(life);
            try {
                if (!Settings.Enabled || life.IsCancellationRequested) return;
                checking = cancel;
                var token = cancel.Token;
                var settings = Settings;
                var now = DateTimeOffset.Now;
                var local = await Task.Run(() => (Device: environment(), Snapshot: snapshot ?? store.Load()), token);
                token.ThrowIfCancellationRequested();
                device = local.Device;
                snapshot = local.Snapshot;
                Plan = store.Apply(snapshot, settings, device, now);
                bool refreshIndex = force || ((snapshot == null || snapshot.Due(now)) && now >= retryAfter);
                if (refreshIndex || (snapshot != null && store.RegionalRules(snapshot.Catalog, settings, device, now).Length > 0)) {
                    Busy = true;
                    Changed?.Invoke();
                    var progress = new Progress<(int Done, int Total)>(p => {
                        if (checking == cancel && !cancel.IsCancellationRequested) Progress?.Invoke(p.Done, p.Total);
                    });
                    try {
                        var result = await Task.Run(() => store.RefreshAsync(snapshot, settings, device, now, progress, token, refreshIndex), token);
                        token.ThrowIfCancellationRequested();
                        snapshot = result;
                        if (refreshIndex) retryAfter = default;
                        Failed = snapshot.Incomplete || retryAfter != default;
                    } catch (Exception e) when (HotfixSource.Recoverable(e) && !token.IsCancellationRequested) {
                        if (snapshot != null) snapshot = snapshot with { Location = null };
                        Failed = true;
                        if (refreshIndex) retryAfter = now + HotfixSnapshot.ScanInterval;
                        Log.Warning("Hotfix refresh failed, retaining verified local patches: {Reason}", e.GetType().Name);
                    }
                }
                token.ThrowIfCancellationRequested();
                Plan = store.Apply(snapshot, settings, device, DateTimeOffset.UtcNow);
                Offer = null;
                if (Plan.Package is { } package) {
                    var offer = await Task.Run(() => HotfixPackages.CreateOfferAsync(package, token), token);
                    token.ThrowIfCancellationRequested();
                    Offer = offer;
                }
            } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            } catch (Exception e) {
                Failed = true;
                Log.Warning("Could not prepare hotfixes: {Reason}", e.GetType().Name);
            } finally {
                checking = null;
                Busy = false;
                gate.Release();
                if (!life.IsCancellationRequested) Changed?.Invoke();
            }
        }

        internal bool CanInstall(HotfixPatch patch) => !Busy && device != null &&
            store.Apply(snapshot, Settings, device, DateTimeOffset.UtcNow).Package == patch;

        internal async Task<bool> ConfirmEligibilityAsync(HotfixPatch patch, CancellationToken token) {
            var current = snapshot;
            if (current == null || device == null || !CanInstall(patch)) return false;
            // A large download may outlive a dynamic address. Recheck only if the selected package
            // (or one of its prerequisites) actually depends on a regional rule.
            var now = DateTimeOffset.UtcNow;
            if (store.Apply(current with { Location = null }, Settings, device, now).Package == patch) return true;
            var rules = store.RegionalRules(current.Catalog, Settings, device, now);
            var location = await store.LocateAsync(rules, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(current, snapshot) || Busy) return false;
            snapshot = current with { Location = location };
            Plan = store.Apply(snapshot, Settings, device, DateTimeOffset.UtcNow);
            bool eligible = Plan.Package == patch;
            if (!eligible) Offer = null;
            Changed?.Invoke();
            return eligible;
        }

        public void Dispose() {
            if (watchingNetwork) NetworkChange.NetworkAddressChanged -= OnNetworkChange;
            networkRefresh?.Dispose();
            lifetime.Cancel();
            lifetime.Dispose();
        }
    }
}
