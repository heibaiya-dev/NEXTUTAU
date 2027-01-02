using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.App.Updates {
    /// <summary>Only public package bytes come from mirrors. The digest always comes
    /// from the trusted release feed. Supply a dedicated anonymous HTTP client.</summary>
    internal sealed class FastMirrorDownload(HttpClient http) {
        // Keep regular release downloads independent of the signed hotfix mirror pool.
        readonly record struct Policy(int Parallelism, int SampleBytes, int ProbeSeconds, int WindowBytes, int WindowSeconds);
        static readonly Policy Release = new(4, 64 * 1024, 8, 64 * 1024, 15);
        static readonly Policy Hotfix = new(2, 128 * 1024, 8, 512 * 1024, 8);
        static readonly Policy Slow = new(1, 32 * 1024, 30, 32 * 1024, 30);
        volatile string? preferredHotfixHost;
        const long MaxLegacySetupBytes = 1024L * 1024 * 1024;
        const string ReleasePath = "/heibaiya-dev/NEXTUTAU/releases/download/";

        public async Task DownloadAsync(Uri origin, string destination, long size, string sha256,
                Action<int> progress, Action<string> selectedHost, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            static bool SafeSegment(string segment) {
                string decoded = Uri.UnescapeDataString(segment);
                if (decoded is "" or "." or "..") return false;
                foreach (var rune in decoded.EnumerateRunes()) {
                    if (!Rune.IsLetterOrDigit(rune) && rune.Value is not ('.' or '_' or '-' or '+')) return false;
                }
                return true;
            }

            if (!origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttps || !origin.IsDefaultPort ||
                    origin.IdnHost != "github.com" || origin.UserInfo.Length != 0 ||
                    origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
                    !origin.AbsolutePath.StartsWith(ReleasePath, StringComparison.OrdinalIgnoreCase) ||
                    origin.AbsolutePath[ReleasePath.Length..].Split('/') is not [var tag, var file] ||
                    !SafeSegment(tag) || !SafeSegment(file)) {
                throw new ArgumentException("Expected a public NEXTUTAU release asset.", nameof(origin));
            }
            await DownloadCoreAsync(origin, destination, size, sha256, progress, selectedHost, token).ConfigureAwait(false);
        }

        // The hotfix path never accepts a caller-supplied URI or an unsigned size/digest override.
        internal Task DownloadHotfixAsync(HotfixPatch patch, bool delta, string destination,
                Action<int> progress, Action<string> selectedHost, CancellationToken token) {
            var asset = HotfixPackages.GetAsset(patch, delta) ?? throw new InvalidDataException("Invalid hotfix package.");
            var origin = new Uri($"https://github.com/{HotfixManifest.Repository}/releases/download/{patch.Id}/{asset.FileName}");
            return DownloadCoreAsync(origin, destination, asset.Size, asset.Sha256, progress, selectedHost, token, hotfix: true);
        }

        async Task DownloadCoreAsync(Uri origin, string destination, long size, string sha256,
                Action<int> progress, Action<string> selectedHost, CancellationToken token, bool hotfix = false) {
            token.ThrowIfCancellationRequested();
            List<Uri> sources = [
                origin,
                new Uri("https://ghfast.top/" + origin.AbsoluteUri),
                new Uri("https://gh-proxy.com/" + origin.AbsoluteUri),
                new Uri("https://ghproxy.net/" + origin.AbsoluteUri),
            ];
            var headers = http.DefaultRequestHeaders;
            if (headers.Authorization != null || headers.ProxyAuthorization != null || headers.Contains("Cookie")) {
                throw new InvalidOperationException("Update downloads require an anonymous client.");
            }
            // Older GitHub release pages round sizes to MiB. Only legacy installers
            // may use a bounded Content-Length in place of an exact manifest size.
            string asset = Uri.UnescapeDataString(origin.Segments[^1]);
            bool legacySetup = asset.Equals("Setup.exe", StringComparison.OrdinalIgnoreCase) ||
                asset.StartsWith("NEXTUTAU-", StringComparison.OrdinalIgnoreCase) &&
                asset.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase);
            if (size != -1 || !legacySetup) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
            ArgumentException.ThrowIfNullOrEmpty(sha256);
            if (sha256.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha256 = sha256[7..];
            if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)) {
                throw new ArgumentException("Missing or malformed release SHA-256.", nameof(sha256));
            }

            destination = Path.GetFullPath(destination);
            var directory = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".partial");
            if (hotfix && preferredHotfixHost is { } preferred) {
                sources = [.. sources.OrderByDescending(uri => uri.Host == preferred)];
            }
            List<Uri> slow = [];
            int highWater = 0;
            progress(0);
            try {
                while (sources.Count > 0 || slow.Count > 0) {
                    // Only timed-out hotfix routes get a second, more lenient attempt.
                    var policy = !hotfix ? Release : sources.Count > 0 ? Hotfix : Slow;
                    var pending = policy == Slow ? slow : sources;
                    using var transfer = await RaceAsync(pending, size, policy, policy == Hotfix ? slow : null, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (transfer == null) continue;
                    selectedHost(transfer.Source.Host);
                    try {
                        await SaveAsync(transfer, temp, policy, sha256, percent => {
                            if (percent > highWater) progress(highWater = percent);
                        }, token).ConfigureAwait(false);
                    } catch (Exception error) when (Retryable(error)) {
                        token.ThrowIfCancellationRequested();
                        if (policy == Hotfix && error is OperationCanceledException or TimeoutException) slow.Add(transfer.Source);
                        Log.Warning("Update download from {Host} failed ({Reason})", transfer.Source.Host, error.GetType().Name);
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, destination, overwrite: true);
                    if (hotfix) preferredHotfixHost = transfer.Source.Host;
                    progress(100);
                    return;
                }
                throw new IOException("No update source supplied a complete, verified package.");
            } finally {
                File.Delete(temp);
            }
        }

        static bool Retryable(Exception error) =>
            error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or TimeoutException;

        sealed record Transfer(Uri Source, HttpResponseMessage Response, Stream Stream, byte[] Sample, long Size) : IDisposable {
            public void Dispose() => Response.Dispose();
        }

        // First source to deliver a full sample wins. Continue that exact stream so
        // servers without range support work and a fast response header alone cannot win.
        async Task<Transfer?> RaceAsync(List<Uri> sources, long size, Policy policy, List<Uri>? slow, CancellationToken token) {
            using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
            Transfer? winner = null;
            async Task<(Uri? Used, bool TimedOut)> Probe(Uri url) {
                if (race.IsCancellationRequested) return default;
                HttpResponseMessage? response = null;
                try {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(race.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(policy.ProbeSeconds));
                    response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.OK ||
                            response.Content.Headers.ContentType?.MediaType == "text/html") return (url, false);
                    long? length = response.Content.Headers.ContentLength;
                    long expected = size;
                    if (size == -1) {
                        if (length is null or <= 0 or > MaxLegacySetupBytes) return (url, false);
                        expected = length.Value;
                    } else if (length.HasValue && length != size) {
                        return (url, false);
                    }
                    var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                    byte[] sample = new byte[(int)Math.Min(expected, policy.SampleBytes)];
                    await stream.ReadExactlyAsync(sample, deadline.Token).ConfigureAwait(false);
                    var transfer = new Transfer(url, response, stream, sample, expected);
                    if (Interlocked.CompareExchange(ref winner, transfer, null) != null) return default;
                    response = null; // ownership passes to the caller
                    deadline.Dispose(); // detach the winning request before cancelling the other probes
                    race.Cancel();
                    return (url, false);
                } catch (Exception error) when (Retryable(error)) {
                    return race.IsCancellationRequested ? default : (url, error is OperationCanceledException or TimeoutException);
                } finally {
                    response?.Dispose();
                }
            }
            // A failed probe frees a slot immediately, even if its peer is still connecting.
            var used = new (Uri? Used, bool TimedOut)[sources.Count];
            int cursor = -1;
            async Task ProbeNext() {
                while (!race.IsCancellationRequested) {
                    int index = Interlocked.Increment(ref cursor);
                    if (index >= sources.Count) return;
                    used[index] = await Probe(sources[index]).ConfigureAwait(false);
                }
            }
            try {
                int width = Math.Min(sources.Count, policy.Parallelism);
                await Task.WhenAll(Enumerable.Range(0, width).Select(_ => ProbeNext())).ConfigureAwait(false);
                // Remove the winner and failed sources. Cancelled probes can race
                // again if the winner stalls or its package fails verification.
                foreach (var (url, timedOut) in used) {
                    if (url == null) continue;
                    sources.Remove(url);
                    if (timedOut) slow?.Add(url);
                }
                return winner;
            } catch {
                winner?.Dispose();
                throw;
            }
        }

        static async Task SaveAsync(Transfer transfer, string temp, Policy policy, string sha256,
                Action<int> report, CancellationToken token) {
            long size = transfer.Size;
            await using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var window = TimeSpan.FromSeconds(policy.WindowSeconds);
            deadline.CancelAfter(window);
            byte[] buffer = transfer.Sample;
            long total = 0, checkpoint = 0;
            int read = buffer.Length;
            while (read != 0) {
                if (read > size - total) throw new InvalidDataException("Oversized update package.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                total += read;
                report(Math.Min(99, (int)(100d * total / size)));
                // Require actual progress, so a trickle cannot keep the transfer alive indefinitely.
                if (total - checkpoint >= policy.WindowBytes) {
                    checkpoint = total;
                    deadline.CancelAfter(window);
                }
                read = await transfer.Stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            }
            if (total != size || !sha256.Equals(Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("Update package failed integrity verification.");
            }
        }
    }
}
