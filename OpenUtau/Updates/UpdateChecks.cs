using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Velopack;

namespace OpenUtau.App.Updates {
    internal sealed record UpdateOffer(SemanticVersion Version, ReleaseFile? Installer,
            DesktopUpdateSource Source, UpdateManager? Manager, UpdateInfo? Info) {
        public async Task<string?> DownloadAsync(Action<int> progress, Action<string> selectedHost, CancellationToken token) {
            if (Installer != null) {
                if (Installer.Sha256 == null) throw new InvalidDataException("Missing SHA-256 digest.");
                var folder = Directory.CreateTempSubdirectory("NEXTUTAU-update-");
                string file = Path.Combine(folder.FullName, Installer.FileName);
                try {
                    await new FastMirrorDownload(UpdateChecks.Packages).DownloadAsync(Installer.Url, file,
                        Installer.Size, Installer.Sha256, progress, selectedHost, token).ConfigureAwait(false);
                    return folder.FullName;
                } catch {
                    try { folder.Delete(); } catch (IOException) { }
                    throw;
                }
            }
            Source.SelectedHost = selectedHost;
            try {
                await Manager!.DownloadUpdatesAsync(Info!, progress, token).ConfigureAwait(false);
                return null;
            } finally {
                Source.SelectedHost = _ => { };
            }
        }
    }

    internal static class UpdateChecks {
        internal static readonly HttpClient Metadata = CreateClient(false);
        internal static readonly HttpClient Packages = CreateClient(true);
        static HttpClient CreateClient(bool redirect) {
            var client = new HttpClient(new SocketsHttpHandler {
                AllowAutoRedirect = redirect, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(8),
                AutomaticDecompression = redirect ? System.Net.DecompressionMethods.None : System.Net.DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            }) { MaxResponseContentBufferSize = 2 * 1024 * 1024 };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("NEXTUTAU-Desktop/1.0");
            return client;
        }

        internal static async Task<UpdateOffer?> CheckAsync(CancellationToken token) {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            bool preview = AppReleaseVersion.IsPrerelease || Preferences.Default.Beta;
            var rid = OS.GetUpdaterRid();
            var channel = preview ? rid + "-beta" : rid;
            var files = await new ReleaseCatalog(Metadata).ListAsync(preview, timeout.Token).ConfigureAwait(false);
            Serilog.Log.Information("NEXTUTAU update check received {Count} release files for {Channel}.", files.Count, channel);
            var source = new DesktopUpdateSource(Packages, files, timeout.Token);
            var current = SemanticVersion.Parse(AppReleaseVersion.PackageVersion);
            var manager = new UpdateManager(source, new UpdateOptions {
                ExplicitChannel = channel, AllowVersionDowngrade = false,
            });
            UpdateInfo? info = null;
            if (manager.IsInstalled && files.Any(f => f.FileName == $"releases.{channel}.json")) {
                info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            }
            var setup = files.Select(f => (file: f, version: DesktopUpdateSource.SetupVersion(f.FileName, rid, preview)))
                .Where(x => x.version != null && x.version > current)
                .OrderByDescending(x => x.version).FirstOrDefault();
            if (info?.TargetFullRelease is { } asset && asset.Version > current &&
                    (setup.version == null || asset.Version >= setup.version)) {
                return new UpdateOffer(asset.Version, null, source, manager, info);
            }
            if (setup.version != null) {
                return new UpdateOffer(setup.version, setup.file, source, null, null);
            }
            return null;
        }
    }
}
