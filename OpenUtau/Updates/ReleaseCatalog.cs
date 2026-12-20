using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.App.Updates {
    internal sealed record ReleaseFile(Uri Url, string FileName, long Size, string? Sha256);

    // Metadata is read directly from the public repository, never from a package mirror.
    internal sealed class ReleaseCatalog(HttpClient http) {
        const string Repository = "heibaiya-dev/NEXTUTAU";
        const string Page = "https://github.com/" + Repository + "/releases";
        const string Api = "https://api.github.com/repos/" + Repository + "/releases?per_page=12";
        const string AssetPrefix = "/" + Repository + "/releases/download/";
        const int MaxFiles = 64;
        const int MaxBytes = 2 * 1024 * 1024;
        const string Expanded = Page + "/expanded_assets/";
        static readonly Regex Fragment = new(@"<include-fragment\b[^>]*\ssrc=""" +
            Regex.Escape(Expanded) + @"([^""]+)""", RegexOptions.NonBacktracking);
        static readonly Regex Link = new(@"<a\b[^>]*\shref=""([^""]+)""", RegexOptions.NonBacktracking);
        static readonly Regex Digest = new(@">sha256:([a-fA-F0-9]{64})<", RegexOptions.NonBacktracking);

        public async Task<IReadOnlyList<ReleaseFile>> ListAsync(bool preview, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            try {
                var json = await ReadAsync(Api, token).ConfigureAwait(false);
                return ParseApi(json, preview);
            } catch (Exception ex) when (!token.IsCancellationRequested &&
                    (ex is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)) {
                // Anonymous API rate limits do not affect the public release page.
                return await ReadPublicPageAsync(preview, token).ConfigureAwait(false);
            }
        }

        async Task<string> ReadAsync(string url, CancellationToken token) {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(14));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("NEXTUTAU-Update/1.0");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if ((response.RequestMessage?.RequestUri is Uri final && final != new Uri(url)) ||
                    response.Content.Headers.ContentLength > MaxBytes) {
                throw new InvalidDataException("Unexpected release metadata response.");
            }
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var bytes = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0) {
                if (bytes.Length + count > MaxBytes) throw new InvalidDataException("Oversized release metadata.");
                bytes.Write(buffer, 0, count);
            }
            return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
        }

        static bool SafeSegment(string text) {
            if (text is "" or "." or ".." || text.Length > 255) return false;
            foreach (var rune in text.EnumerateRunes()) {
                if (!Rune.IsLetterOrDigit(rune) && rune.Value is not ('.' or '_' or '-' or '+')) return false;
            }
            return true;
        }

        static string? Hex(string? digest) {
            if (digest == null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) return null;
            var hex = digest[7..];
            return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToLowerInvariant() : null;
        }

        static string? Text(JsonElement item, string key) =>
            item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

        static List<ReleaseFile> ParseApi(string json, bool preview) {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid releases.");
            var files = new List<ReleaseFile>();
            foreach (var release in document.RootElement.EnumerateArray().Take(12)) {
                if (release.ValueKind != JsonValueKind.Object ||
                        !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                        !release.TryGetProperty("prerelease", out var pre) ||
                        !(pre.ValueKind == JsonValueKind.False || (preview && pre.ValueKind == JsonValueKind.True)) ||
                        Text(release, "tag_name") is not string tag || !SafeSegment(tag) ||
                        !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
                foreach (var asset in assets.EnumerateArray().Take(MaxFiles)) {
                    if (asset.ValueKind != JsonValueKind.Object || Text(asset, "name") is not string name ||
                            !SafeSegment(name) || Text(asset, "browser_download_url") is not string url ||
                            !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                            !size.TryGetInt64(out long length) || length <= 0) continue;
                    var expected = Page + "/download/" + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(name);
                    if (!string.Equals(url.Replace("+", "%2B"), expected, StringComparison.Ordinal)) continue;
                    files.Add(new ReleaseFile(new Uri(expected), name, length, Hex(Text(asset, "digest"))));
                }
            }
            return files;
        }

        async Task<ReleaseFile[]> ReadPublicPageAsync(bool preview, CancellationToken token) {
            var html = await ReadAsync(Page, token).ConfigureAwait(false);
            var tags = new List<string>();
            foreach (var section in html.Split("</section>", 24, StringSplitOptions.None)) {
                int start = section.IndexOf("<section id=\"release-", StringComparison.Ordinal);
                if (start < 0) continue;
                string release = section[start..];
                if (release.Contains(">Draft</span>", StringComparison.OrdinalIgnoreCase) ||
                        (!preview && release.Contains(">Pre-release</span>", StringComparison.OrdinalIgnoreCase))) continue;
                // Other fragments (e.g. tag refs) can precede the asset fragment.
                var source = Fragment.Match(release);
                if (!source.Success) continue;
                string tag = Uri.UnescapeDataString(WebUtility.HtmlDecode(source.Groups[1].Value));
                if (!SafeSegment(tag) || !release.StartsWith("<section id=\"release-" + tag + "\"", StringComparison.Ordinal)) continue;
                tags.Add(Uri.EscapeDataString(tag));
                if (tags.Count == 4) break;
            }
            if (tags.Count == 0 && !html.Contains("<section id=\"release-", StringComparison.Ordinal))
                throw new InvalidDataException("Unrecognized GitHub releases page.");
            var groups = await Task.WhenAll(tags.Select(tag => ReadAssetsAsync(tag, token))).ConfigureAwait(false);
            return groups.SelectMany(x => x).ToArray();
        }

        async Task<List<ReleaseFile>> ReadAssetsAsync(string tag, CancellationToken token) {
            var html = await ReadAsync(Expanded + tag, token).ConfigureAwait(false);
            var files = new List<ReleaseFile>();
            string prefix = AssetPrefix + tag + "/";
            // Bound the hash search to this list item. Never take the digest of the next asset.
            foreach (var row in html.Split("</li>", MaxFiles + 1, StringSplitOptions.None).Take(MaxFiles)) {
                var href = WebUtility.HtmlDecode(Link.Match(row).Groups[1].Value);
                if (!href.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var name = Uri.UnescapeDataString(href[prefix.Length..]);
                if (!SafeSegment(name)) continue;
                var hash = Digest.Match(row);
                files.Add(new ReleaseFile(new Uri("https://github.com" + prefix + Uri.EscapeDataString(name)),
                    name, -1, hash.Success ? hash.Groups[1].Value.ToLowerInvariant() : null));
            }
            return files;
        }
    }
}
