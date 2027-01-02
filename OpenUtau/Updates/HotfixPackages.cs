using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App.ViewModels;
using Velopack;
using Velopack.Exceptions;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.NuGet;

namespace OpenUtau.App.Updates {
    // The caller has already verified the manifest signature and selected a patch for this device.
    internal static class HotfixPackages {
        const string PackageId = UpdaterViewModel.VelopackPackId;
        const long MaxPackageBytes = 1024L * 1024 * 1024;
        static readonly FastMirrorDownload SharedDownload = new(UpdateChecks.Packages);

        internal static Task<UpdateOffer?> CreateOfferAsync(HotfixPatch patch, CancellationToken token) =>
            CreateOfferAsync(patch, OS.IsWindows() ? OS.GetUpdaterRid() : null,
                VelopackLocator.IsCurrentSet ? VelopackLocator.Current : null, UpdateChecks.Packages, token);

        internal static async Task<UpdateOffer?> CreateOfferAsync(HotfixPatch patch, string? windowsRid,
                IVelopackLocator? locator, HttpClient http, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var running = AppReleaseVersion.PackageVersion;
            if (windowsRid == null || locator == null || patch.Rid != windowsRid ||
                    (patch.From != "any" && patch.From != running) || patch.Package is not { } package ||
                    HotfixManifest.PackageTarget(patch) is not { } version ||
                    GetAsset(patch, false) is not { } full || (package.Delta != null && GetAsset(patch, true) == null)) return null;
            // An any-base bundle describes a minimum, not the actual installation. The manager
            // must independently match this running build before an offer can be accepted.
            var current = SemanticVersion.Parse(running);
            if (version <= current || (patch.MinVersion != null &&
                    (!SemanticVersion.TryParse(patch.MinVersion, out var minimum) || current < minimum))) return null;

            VelopackAsset Entry(HotfixAsset asset, VelopackAssetType type) => new() {
                PackageId = PackageId, Version = version, Type = type, FileName = asset.FileName,
                // Velopack 1.2.161 compares its uppercase SHA-256 string using Ordinal.
                Size = asset.Size, SHA256 = asset.Sha256.ToUpperInvariant(), NotesMarkdown = patch.Title,
            };
            var target = Entry(full, VelopackAssetType.Full);
            var delta = package.Delta == null ? null : Entry(package.Delta, VelopackAssetType.Delta);
            var source = new SignedSource(http, patch, current, target, delta);
            var channel = full.FileName.EndsWith("-beta-full.nupkg", StringComparison.Ordinal) ? windowsRid + "-beta" : windowsRid;
            var manager = new SignedManager(source, locator, current, target, channel);
            if (!manager.IsInstalled || manager.IsPortable || manager.AppId != PackageId || manager.CurrentVersion != current) return null;
            var info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return info != null && !info.IsDowngrade && info.TargetFullRelease == target
                ? new UpdateOffer(version, null, source, manager, info) : null;
        }

        // Validate both URL segments before Uri can normalize them, including on the transfer path.
        internal static HotfixAsset? GetAsset(HotfixPatch patch, bool delta) {
            if (patch.Action != "package" || patch.Kind is not ("fix" or "beta" or "feature") ||
                    !HotfixManifest.ValidId(patch.Id) || patch.Package is not { } package) return null;
            var asset = delta ? package.Delta : package.Full;
            if (asset == null || asset.Size is <= 0 or > MaxPackageBytes || asset.Sha256 is not { Length: 64 } ||
                    !asset.Sha256.All(Uri.IsHexDigit) || asset.FileName is not { Length: > 0 and <= 255 } ||
                    asset.FileName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or '+'))) return null;
            var prefix = $"{PackageId}-{package.Version}-{patch.Rid}";
            var suffix = delta ? "-delta.nupkg" : "-full.nupkg";
            return asset.FileName == prefix + suffix || asset.FileName == prefix + "-beta" + suffix ? asset : null;
        }

        sealed class SignedSource(HttpClient http, HotfixPatch patch, SemanticVersion current,
                VelopackAsset full, VelopackAsset? delta) : DesktopUpdateSource(http, [], default) {
            readonly FastMirrorDownload downloader = http == UpdateChecks.Packages ? SharedDownload : new(http);

            public override Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId,
                    string channel, Guid? stagingId, VelopackAsset? latestLocalRelease) {
                if (appId != PackageId || (latestLocalRelease != null && latestLocalRelease.Version > full.Version)) {
                    return Task.FromResult(new VelopackAssetFeed { Assets = [] });
                }
                // A one-step delta is valid only against the exact signed base, not any cached version.
                var useDelta = latestLocalRelease is { PackageId: PackageId, Type: VelopackAssetType.Full } &&
                    latestLocalRelease.Version == current && delta != null && delta.Size < full.Size;
                // VelopackAsset is mutable. Keep the trusted originals out of the returned feed.
                return Task.FromResult(new VelopackAssetFeed {
                    Assets = useDelta ? [full with { }, delta! with { }] : [full with { }],
                });
            }

            public override Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry,
                    string localFile, Action<int> progress, CancellationToken cancelToken) {
                if (releaseEntry != full && releaseEntry != delta) throw new InvalidDataException("Unknown hotfix asset.");
                return downloader.DownloadHotfixAsync(patch, releaseEntry.Type == VelopackAssetType.Delta,
                    localFile, progress, SelectedHost, cancelToken);
            }
        }

        sealed class SignedManager(SignedSource source, IVelopackLocator locator, SemanticVersion current,
                VelopackAsset full, string channel)
                : UpdateManager(source, new UpdateOptions { ExplicitChannel = channel, AllowVersionDowngrade = false }, locator) {
            public override async Task DownloadUpdatesAsync(UpdateInfo updates, Action<int>? progress = null,
                    CancellationToken cancelToken = default) {
                cancelToken.ThrowIfCancellationRequested();
                if (updates.IsDowngrade || updates.TargetFullRelease != full) throw new InvalidDataException("Unexpected hotfix target.");
                await base.DownloadUpdatesAsync(updates, progress, cancelToken).ConfigureAwait(false);
                cancelToken.ThrowIfCancellationRequested();
            }

            // Velopack 1.2.161 skips verification on a cache hit. Check under its own download lock.
            protected override async Task<IDisposable> AcquireUpdateLock() {
                var handle = await base.AcquireUpdateLock().ConfigureAwait(false);
                try {
                    if (CurrentVersion != current || (UpdatePendingRestart is { } pending && pending.Version > full.Version)) {
                        throw new InvalidOperationException("Hotfix offer superseded by another update.");
                    }
                    var path = Path.Combine(Locator.PackagesDir!, full.FileName);
                    if (File.Exists(path)) {
                        try {
                            await VerifyPackageChecksumAsync(full, path).ConfigureAwait(false);
                        } catch (ChecksumFailedException) {
                            File.Delete(path);
                        }
                    }
                    return handle;
                } catch {
                    handle.Dispose();
                    throw;
                }
            }

            // Verify the reconstruction before Velopack promotes it or extracts a new Update.exe.
            protected override async Task DownloadAndApplyDeltaUpdates(UpdateInfo updates, string targetFile,
                    Action<int> progress, CancellationToken cancelToken) {
                await base.DownloadAndApplyDeltaUpdates(updates, targetFile, progress, cancelToken).ConfigureAwait(false);
                await VerifyPackageChecksumAsync(full, targetFile).ConfigureAwait(false);
            }

            protected override async Task VerifyPackageChecksumAsync(VelopackAsset release, string? filePathOverride = null) {
                await base.VerifyPackageChecksumAsync(release, filePathOverride).ConfigureAwait(false);
                if (release.Type != VelopackAssetType.Full) return;
                var package = new ZipPackage(filePathOverride ?? Path.Combine(Locator.PackagesDir!, full.FileName), false);
                if (package.Id != PackageId || package.Version != full.Version || package.Channel != Channel) {
                    throw new InvalidDataException("Hotfix package identity does not match the signed target.");
                }
            }
        }
    }
}
