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
        const int SampleBytes = 64 * 1024;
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
            return DownloadCoreAsync(origin, destination, asset.Size, asset.Sha256, progress, selectedHost, token);
        }

        async Task DownloadCoreAsync(Uri origin, string destination, long size, string sha256,
                Action<int> progress, Action<string> selectedHost, CancellationToken token) {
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
            int highWater = 0;
            progress(0);
            try {
                while (sources.Count > 0) {
                    using var transfer = await RaceAsync(sources, size, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (transfer == null) break;
                    selectedHost(transfer.Host);
                    try {
                        await SaveAsync(transfer, temp, transfer.Size, sha256, percent => {
                            if (percent > highWater) progress(highWater = percent);
                        }, token).ConfigureAwait(false);
                    } catch (Exception error) when (Retryable(error)) {
                        token.ThrowIfCancellationRequested();
                        Log.Warning("Update download from {Host} failed ({Reason})", transfer.Host, error.GetType().Name);
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, destination, overwrite: true);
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

        sealed record Transfer(string Host, HttpResponseMessage Response, Stream Stream, byte[] Sample, long Size) : IDisposable {
            public void Dispose() => Response.Dispose();
        }

        // First source to deliver a full sample wins. Continue that exact stream so
        // servers without range support work and a fast response header alone cannot win.
        async Task<Transfer?> RaceAsync(List<Uri> sources, long size, CancellationToken token) {
            using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
            Transfer? winner = null;
            async Task<Uri?> Probe(Uri url) {
                if (race.IsCancellationRequested) return null;
                HttpResponseMessage? response = null;
                try {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(race.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.OK ||
                            response.Content.Headers.ContentType?.MediaType == "text/html") return url;
                    long? length = response.Content.Headers.ContentLength;
                    long expected = size;
                    if (size == -1) {
                        if (length is null or <= 0 or > MaxLegacySetupBytes) return url;
                        expected = length.Value;
                    } else if (length.HasValue && length != size) {
                        return url;
                    }
                    var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                    byte[] sample = new byte[(int)Math.Min(expected, SampleBytes)];
                    await stream.ReadExactlyAsync(sample, deadline.Token).ConfigureAwait(false);
                    var transfer = new Transfer(url.Host, response, stream, sample, expected);
                    if (Interlocked.CompareExchange(ref winner, transfer, null) != null) return null;
                    response = null; // ownership passes to the caller
                    deadline.Dispose(); // detach the winning request before cancelling the other probes
                    race.Cancel();
                    return url;
                } catch (Exception error) when (Retryable(error)) {
                    return race.IsCancellationRequested ? null : url;
                } finally {
                    response?.Dispose();
                }
            }
            try {
                var used = await Task.WhenAll(sources.Select(Probe)).ConfigureAwait(false);
                // Remove the winner and failed sources. Cancelled probes can race
                // again if the winner stalls or its package fails verification.
                foreach (var url in used) {
                    if (url != null) sources.Remove(url);
                }
                return winner;
            } catch {
                winner?.Dispose();
                throw;
            }
        }

        static async Task SaveAsync(Transfer transfer, string temp, long size, string sha256,
                Action<int> report, CancellationToken token) {
            await using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var window = TimeSpan.FromSeconds(15);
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
                if (total - checkpoint >= SampleBytes) {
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
