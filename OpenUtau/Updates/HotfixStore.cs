using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.App.Updates {
    internal sealed record HotfixSettings(bool Enabled, bool Features, bool Beta);
    internal sealed record HotfixSnapshot(SignedCatalog Signed, Dictionary<string, byte[]> Files,
            DateTimeOffset CheckedAt, bool Incomplete, HotfixLocation? Location = null) {
        internal HotfixCatalog Catalog => Signed.Catalog;
        internal static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(10);
        internal bool Due(DateTimeOffset now) => CheckedAt > now || now - CheckedAt >= ScanInterval || now >= Catalog.ExpiresAt;
    }

    // One replaceable snapshot keeps the signed routing rules and corresponding verified bytes together.
    // In particular, a missing new payload must not resurrect an entry removed by a newer deny list.
    internal sealed class HotfixStore(HotfixSource source, string folder, string version, string rid) {
        sealed record Cache(byte[] Envelope, Dictionary<string, byte[]> Files, DateTimeOffset CheckedAt, bool Incomplete);
        readonly string path = Path.Combine(folder, "snapshot.json");

        internal HotfixSnapshot? Load() {
            try {
                if (!File.Exists(path)) return null;
                using var stream = File.OpenRead(path);
                if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("Oversized hotfix cache.");
                var cache = JsonSerializer.Deserialize<Cache>(stream, HotfixManifest.Json);
                if (cache == null) return null;
                var signed = source.Verify(cache.Envelope);
                var files = Reuse(signed.Catalog, cache.Files);
                return new(signed, files, cache.CheckedAt, cache.Incomplete || files.Count != cache.Files.Count);
            } catch (Exception e) when (HotfixSource.Recoverable(e)) {
                Log.Warning("Ignoring invalid hotfix cache: {Reason}", e.GetType().Name);
                return null;
            }
        }

        static Dictionary<string, byte[]> Reuse(HotfixCatalog catalog, Dictionary<string, byte[]>? previous) {
            var files = new Dictionary<string, byte[]>();
            if (previous == null) return files;
            foreach (var entry in catalog.Patches) {
                if (!previous.TryGetValue(entry.Id, out var bytes) || bytes == null) continue;
                try {
                    HotfixManifest.ReadBundle(entry, bytes);
                    files.Add(entry.Id, bytes);
                } catch (Exception e) when (HotfixSource.Recoverable(e)) {
                    // Changed or damaged previously installed bundles will be fetched again.
                }
            }
            return files;
        }

        internal HotfixPlan Apply(HotfixSnapshot? snapshot, HotfixSettings settings, HotfixEnvironment device, DateTimeOffset now) {
            if (snapshot == null || !settings.Enabled) return HotfixPlan.Empty;
            var patches = snapshot.Catalog.Patches.Select(p => snapshot.Files.TryGetValue(p.Id, out var bytes)
                ? HotfixManifest.ReadBundle(p, bytes) : p).ToArray();
            return HotfixPlan.Select(snapshot.Catalog with { Patches = patches }, version, rid,
                device with { Location = snapshot.Location }, settings.Features, settings.Beta, now);
        }

        // Only contact the public IP service for an otherwise eligible rule in a verified catalog.
        internal HotfixRollout[] RegionalRules(HotfixCatalog catalog, HotfixSettings settings, HotfixEnvironment device, DateTimeOffset now) {
            if (!settings.Enabled || !catalog.Patches.Any(p => p.Rollout?.UsesLocation == true)) return [];
            return HotfixPlan.Select(catalog, version, rid, device, settings.Features, settings.Beta, now,
                preview: true, ignoreLocation: true).Active.Select(p => p.Rollout).OfType<HotfixRollout>()
                .Where(rule => rule.UsesLocation).ToArray();
        }

        internal Task<HotfixLocation?> LocateAsync(HotfixRollout[] rules, CancellationToken token) => rules.Length == 0
            ? Task.FromResult<HotfixLocation?>(null)
            : source.LocateAsync(rules.Any(r => r.Countries != null), rules.Any(r => r.Regions != null), token);

        internal async Task<HotfixSnapshot> RefreshAsync(HotfixSnapshot? previous, HotfixSettings settings, HotfixEnvironment device,
                DateTimeOffset now, IProgress<(int Done, int Total)> progress, CancellationToken token, bool refreshIndex = true) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var signed = refreshIndex || previous == null
                ? await source.LatestAsync(previous?.Catalog.Revision ?? 0, now, deadline.Token).ConfigureAwait(false)
                : previous.Signed;
            if (signed.Catalog.Revision == previous?.Catalog.Revision && !signed.Envelope.AsSpan().SequenceEqual(previous.Signed.Envelope)) {
                throw new InvalidDataException("Hotfix revision reused with different content.");
            }
            var rules = RegionalRules(signed.Catalog, settings, device, now);
            var location = await LocateAsync(rules, deadline.Token).ConfigureAwait(false);
            var allowed = HotfixPlan.Select(signed.Catalog, version, rid, device with { Location = location },
                settings.Features, settings.Beta, now, preview: true);
            var files = new ConcurrentDictionary<string, byte[]>(Reuse(signed.Catalog, previous?.Files));
            var missing = allowed.Active.Where(p => !files.ContainsKey(p.Id)).ToArray();
            // A change of region can enable a previously skipped bundle between scans. A location-only
            // refresh does not change the last index check or persist IPs.
            if (!refreshIndex && previous != null && missing.Length == 0) return previous with { Location = location };
            int done = 0;
            if (missing.Length > 0) progress.Report((0, missing.Length));
            await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = deadline.Token },
                async (entry, cancel) => {
                    try {
                        files[entry.Id] = await source.BundleAsync(entry, signed.Source, cancel).ConfigureAwait(false);
                    } catch (Exception e) when (HotfixSource.Recoverable(e)) {
                        cancel.ThrowIfCancellationRequested();
                        Log.Warning("Hotfix {Id} not installed: {Reason}", entry.Id, e.GetType().Name);
                    }
                    progress.Report((Interlocked.Increment(ref done), missing.Length));
                }).ConfigureAwait(false);
            bool incomplete = missing.Any(p => !files.ContainsKey(p.Id));
            var cache = new Cache(signed.Envelope, new(files), refreshIndex || previous == null ? now : previous.CheckedAt, incomplete);
            Directory.CreateDirectory(folder);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true)) {
                    await JsonSerializer.SerializeAsync(stream, cache, HotfixManifest.Json, deadline.Token).ConfigureAwait(false);
                }
                deadline.Token.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite: true);
            } finally {
                File.Delete(temp);
            }
            return new(signed, cache.Files, cache.CheckedAt, incomplete, location);
        }
    }
}
