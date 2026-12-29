using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.App.ViewModels;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace OpenUtau.App.Updates {
    /// <summary>Only the package transfer uses mirrors. Both the release catalog and
    /// the channel's package filenames, sizes and hashes come from the repository.</summary>
    internal class DesktopUpdateSource(HttpClient http, IReadOnlyList<ReleaseFile> files,
            CancellationToken checking) : IUpdateSource {
        readonly Dictionary<string, Uri> packages = new(StringComparer.OrdinalIgnoreCase);
        internal Action<string> SelectedHost { get; set; } = _ => { };

        public virtual async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId,
                string channel, Guid? stagingId, VelopackAsset? latestLocalRelease) {
            var feeds = files.Where(f => f.FileName == $"releases.{channel}.json").Take(3).ToList();
            var available = new List<VelopackAsset>();
            foreach (var feed in feeds) {
                var json = await http.GetStringAsync(feed.Url, checking).ConfigureAwait(false);
                var manifest = VelopackAssetFeed.FromJson(json);
                foreach (var asset in manifest.Assets) {
                    if (asset.Type != VelopackAssetType.Full || asset.PackageId != UpdaterViewModel.VelopackPackId ||
                            asset.Version == null || asset.Size <= 0 || asset.SHA256 is not { Length: 64 } ||
                            !asset.SHA256.All(Uri.IsHexDigit) || string.IsNullOrEmpty(asset.FileName) ||
                            !asset.FileName.EndsWith("-full.nupkg", StringComparison.OrdinalIgnoreCase) ||
                            asset.FileName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or '+'))) continue;
                    // Older entries in a generated feed may belong to another GitHub release.
                    var package = files.FirstOrDefault(f => string.Equals(f.FileName, asset.FileName, StringComparison.OrdinalIgnoreCase)
                        && new Uri(f.Url, ".") == new Uri(feed.Url, "."));
                    if (package == null || (package.Size > 0 && package.Size != asset.Size)) continue;
                    if (packages.TryAdd(asset.FileName, package.Url)) available.Add(asset);
                }
                if (available.Count > 0) break;
            }
            if (feeds.Count > 0 && available.Count == 0) throw new InvalidDataException("No verified full package for this channel.");
            return new VelopackAssetFeed { Assets = available.ToArray() };
        }

        public virtual Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
                Action<int> progress, CancellationToken cancelToken) =>
            new FastMirrorDownload(http).DownloadAsync(packages[releaseEntry.FileName], localFile,
                releaseEntry.Size, releaseEntry.SHA256, progress, SelectedHost, cancelToken);

        // Releases predating Velopack feeds use the human-readable release label.
        // Reproduce NextUtau.Version.props, including packed minor/patch/revision.
        internal static SemanticVersion? SetupVersion(string name, string rid, bool preview) {
            var suffix = "-" + rid + "-Setup.exe";
            if (!name.StartsWith("NEXTUTAU-", StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal)) return null;
            var match = Regex.Match(name[9..^suffix.Length],
                @"\A(?<year>[1-9]\d)\.(?<major>0|[1-9]\d{0,2})(?:\.(?<tail>0|[1-9]\d{0,2})){0,3}(?:(?:-(?<brand>[A-Za-z][A-Za-z0-9]{0,31}))?-(?<type>Alpha|Beta|Canary|Snapshot)V(?<n>[1-9]\d{0,8})(?:\.(?<fix>[1-9]\d{0,8}))?(?:-?(?<variant>Fast|Flash|LTSC))?)?\z",
                RegexOptions.CultureInvariant);
            if (!match.Success || (!preview && match.Groups["type"].Success)) return null;
            var tail = match.Groups["tail"].Captures.Select(c => c.Value.PadLeft(3,'0'));
            var patch = string.Concat(tail).PadRight(9,'0').TrimStart('0');
            string version = $"{match.Groups["year"].Value}.{match.Groups["major"].Value}.{(patch.Length == 0 ? "0" : patch)}";
            if (match.Groups["type"].Success) {
                version += "-" + match.Groups["type"].Value.ToLowerInvariant() + "." + match.Groups["n"].Value;
                if (match.Groups["brand"].Success) version += "." + match.Groups["brand"].Value.ToLowerInvariant();
                if (match.Groups["fix"].Success) version += "." + match.Groups["fix"].Value;
                if (match.Groups["variant"].Success) version += "." + match.Groups["variant"].Value.ToLowerInvariant();
            }
            return SemanticVersion.TryParse(version, out var parsed) ? parsed : null;
        }
    }
}
