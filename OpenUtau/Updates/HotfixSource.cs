using System;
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
    internal sealed record SignedCatalog(HotfixCatalog Catalog, byte[] Envelope, int Source);

    internal sealed class HotfixSource(HttpClient http, string publicKey = HotfixManifest.PublicKey) {
        const string Raw = "https://raw.githubusercontent.com/" + HotfixManifest.Repository + "/main/";
        static readonly string[] Roots = [Raw, "https://cdn.jsdelivr.net/gh/" + HotfixManifest.Repository + "@main/",
            "https://ghfast.top/" + Raw, "https://gh-proxy.com/" + Raw, "https://ghproxy.net/" + Raw];

        internal static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or
            HttpRequestException or OperationCanceledException or InvalidDataException or JsonException or CryptographicException;

        internal SignedCatalog Verify(byte[] envelope, int source = 0) => new(HotfixManifest.Verify(envelope, publicKey), envelope, source);

        internal async Task<SignedCatalog> LatestAsync(long floor, DateTimeOffset now, CancellationToken token) {
            // A fast mirror may still serve yesterday's snapshot. Never let it win over a newer signature.
            async Task<SignedCatalog?> Fetch(int index) {
                try {
                    var bytes = await GetAsync(index, "manifest.json", HotfixManifest.MaxBytes, token).ConfigureAwait(false);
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
            return choices.OfType<SignedCatalog>().MaxBy(c => c.Catalog.Revision)
                ?? throw new IOException("No current, verified hotfix index.");
        }

        internal async Task<byte[]> BundleAsync(HotfixPatch entry, int preferred, CancellationToken token) {
            string path = $"{entry.Id}/{entry.Id}.nuhtfx";
            for (int i = 0; i < Roots.Length; ++i) {
                int index = (i + preferred) % Roots.Length;
                try {
                    var bytes = await GetAsync(index, path, entry.Bundle!.Size, token).ConfigureAwait(false);
                    HotfixManifest.ReadBundle(entry, bytes);
                    return bytes;
                } catch (Exception e) when (Recoverable(e)) {
                    token.ThrowIfCancellationRequested();
                    Log.Debug("Hotfix bundle unavailable from {Host}: {Type}", new Uri(Roots[index]).Host, e.GetType().Name);
                }
            }
            throw new IOException($"No valid copy of {entry.Id}.");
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
