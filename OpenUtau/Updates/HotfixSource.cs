using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.App.Updates {
    internal sealed record SignedCatalog(HotfixCatalog Catalog, byte[] Envelope, int Source) {
        // Both envelopes have already passed verification. Only the original signed JSON
        // matters, not surrounding whitespace or a new signature over the same bytes.
        internal bool SameContent(SignedCatalog other) {
            if (Envelope.AsSpan().SequenceEqual(other.Envelope)) return true;
            using var left = JsonDocument.Parse(Envelope);
            using var right = JsonDocument.Parse(other.Envelope);
            return left.RootElement.GetProperty("catalog").GetRawText() == right.RootElement.GetProperty("catalog").GetRawText();
        }
    }

    internal sealed class HotfixSource(HttpClient http, string publicKey = HotfixManifest.PublicKey) {
        const string Raw = "https://raw.githubusercontent.com/" + HotfixManifest.Repository + "/main/";
        static readonly string[] Roots = [Raw, "https://cdn.jsdelivr.net/gh/" + HotfixManifest.Repository + "@main/",
            "https://ghfast.top/" + Raw, "https://gh-proxy.com/" + Raw, "https://ghproxy.net/" + Raw];

        internal static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or
            HttpRequestException or OperationCanceledException or TimeoutException or InvalidDataException or JsonException or CryptographicException;

        internal SignedCatalog Verify(byte[] envelope, int source = 0) => new(HotfixManifest.Verify(envelope, publicKey), envelope, source);

        // Publish a new order atomically; concurrent bundles keep their own snapshot.
        volatile int[]? bundleSources;

        internal async Task<SignedCatalog> LatestAsync(long floor, DateTimeOffset now, CancellationToken token) {
            // Time the actual response, but never rank a fast stale mirror above a newer signature.
            var elapsed = new TimeSpan[Roots.Length];
            async Task<SignedCatalog?> Fetch(int index) {
                try {
                    long start = Stopwatch.GetTimestamp();
                    var bytes = await GetAsync(index, "manifest.json", HotfixManifest.MaxBytes, token).ConfigureAwait(false);
                    elapsed[index] = Stopwatch.GetElapsedTime(start);
                    var result = Verify(bytes, index);
                    var catalog = result.Catalog;
                    if (catalog.Revision >= floor && catalog.PublishedAt <= now.AddMinutes(5) && now < catalog.ExpiresAt) return result;
                } catch (Exception e) when (Recoverable(e)) {
                    token.ThrowIfCancellationRequested();
                    Log.Debug("Hotfix index unavailable from {Host}: {Type}", new Uri(Roots[index]).Host, e.GetType().Name);
                }
                return null;
            }
            var choices = await Task.WhenAll(Enumerable.Range(0, Roots.Length).Select(Fetch)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var ranked = choices.OfType<SignedCatalog>().OrderByDescending(c => c.Catalog.Revision)
                .ThenBy(c => elapsed[c.Source]).ToArray();
            var latest = ranked.FirstOrDefault() ?? throw new IOException("No current, verified hotfix index.");
            if (ranked.Any(c => c.Catalog.Revision == latest.Catalog.Revision && !c.SameContent(latest))) {
                throw new InvalidDataException("Hotfix revision reused with different content.");
            }
            bundleSources = [.. ranked.Select(c => c.Source).Union(Enumerable.Range(0, Roots.Length))];
            return latest;
        }

        internal async Task<byte[]> BundleAsync(HotfixPatch entry, int preferred, CancellationToken token) {
            string path = $"{entry.Id}/{entry.Id}.nuhtfx";
            // Give the preferred route a head start for tiny files. At most two requests per
            // bundle can be in flight, and only a fully verified response can cancel its peer.
            int[] order = bundleSources ?? [.. Enumerable.Range(0, Roots.Length).OrderByDescending(i => i == preferred)];
            using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
            int cursor = -1;
            async Task<byte[]?> Fetch() {
                while (!race.IsCancellationRequested) {
                    int slot = Interlocked.Increment(ref cursor);
                    if (slot >= order.Length) break;
                    int index = order[slot];
                    try {
                        // A handler that is slow to abort must not hold up a verified peer.
                        var bytes = await GetAsync(index, path, entry.Bundle!.Size, race.Token).WaitAsync(race.Token).ConfigureAwait(false);
                        HotfixManifest.ReadBundle(entry, bytes);
                        race.Cancel();
                        if (slot != 0) bundleSources = [index, .. order.Where(i => i != index)];
                        return bytes;
                    } catch (Exception e) when (Recoverable(e)) {
                        token.ThrowIfCancellationRequested();
                        if (!race.IsCancellationRequested) {
                            Log.Debug("Hotfix bundle unavailable from {Host}: {Type}", new Uri(Roots[index]).Host, e.GetType().Name);
                        }
                    }
                }
                return null;
            }

            var first = Fetch();
            if (!first.IsCompleted) await Task.WhenAny(first, Task.Delay(350, race.Token)).ConfigureAwait(false);
            var copies = await Task.WhenAll(first, Fetch()).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return copies[0] ?? copies[1] ?? throw new IOException($"No valid copy of {entry.Id}.");
        }

        Task<byte[]> GetAsync(int index, string path, int limit, CancellationToken token) =>
            ReadAsync(new Uri(Roots[index] + path), limit, TimeSpan.FromSeconds(8), token);

        // These endpoints report the caller's egress directly. No IP, device ID, patch or user
        // data is sent as a parameter. Never log/save a response or mix providers' fields.
        static readonly Uri[] GeoSources = [new("https://api.ip.sb/geoip"),
            new("https://ipwho.is/?fields=success,ip,country_code,region_code")];

        internal async Task<HotfixLocation?> LocateAsync(bool country, bool region, CancellationToken token) {
            HotfixLocation? best = null;
            foreach (var url in GeoSources) {
                try {
                    var bytes = await ReadAsync(url, 16 * 1024, TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
                    if (ParseLocation(bytes) is not { } result) continue;
                    if (best == null || (best.Country == null && result.Country != null)) best = result;
                    if ((!country || result.Country != null) && (!region || result.Region != null)) return result;
                } catch (Exception e) when (Recoverable(e)) {
                    token.ThrowIfCancellationRequested();
                    Log.Debug("Public network lookup unavailable from {Host}: {Type}", url.Host, e.GetType().Name);
                }
            }
            return best;
        }

        internal static HotfixLocation? ParseLocation(byte[] bytes) {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            string? Field(string name) => root.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString()?.Trim().ToUpperInvariant() : null;
            if (root.ValueKind != JsonValueKind.Object || (root.TryGetProperty("success", out var ok) && ok.ValueKind != JsonValueKind.True) ||
                    Field("ip") is not string text || text.Contains('%') || !IPAddress.TryParse(text, out var ip) ||
                    (!text.Contains(':') && ip.ToString() != text)) return null;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (!HotfixLocation.IsPublic(ip)) return null;
            var country = Field("country_code");
            if (!HotfixLocation.CountryCode(country)) return new(ip, null, null);
            var code = Field("region_code");
            string? region = code == null ? null : code.Contains('-') ? code : $"{country}-{code}";
            if (!HotfixLocation.RegionCode(region) || !region!.StartsWith(country + "-", StringComparison.Ordinal)) region = null;
            return new(ip, country, region);
        }

        async Task<byte[]> ReadAsync(Uri url, int limit, TimeSpan duration, CancellationToken token) {
            var headers = http.DefaultRequestHeaders;
            if (headers.Authorization != null || headers.ProxyAuthorization != null || headers.Contains("Cookie")) {
                throw new InvalidOperationException("Hotfix requests must be anonymous.");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(duration);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit ||
                    (response.RequestMessage?.RequestUri is Uri final && final != url)) {
                throw new InvalidDataException("Unexpected hotfix response.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[limit + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, timeout.Token).ConfigureAwait(false);
            if (count == 0 || count > limit) throw new InvalidDataException("Invalid hotfix response length.");
            return bytes[..count];
        }
    }
}
