using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Velopack;

namespace OpenUtau.App.Updates {
    internal sealed record HotfixAsset(string FileName, long Size, string Sha256);
    internal sealed record HotfixPackage(string Version, HotfixAsset Full, HotfixAsset? Delta = null);
    internal sealed record HotfixAudience(string[]? Allow = null, string[]? Deny = null) {
        internal bool Includes(string target) => Deny?.Contains(target) != true && (Allow == null || Allow.Contains(target));

        // Only the second, purpose-specific hash is distributed, never a machine ID or display code.
        internal static string Target(string code) {
            string value = code.Trim().Replace("-", "").ToUpperInvariant();
            if (value.Length != 32 || !value.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid device code.");
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("NEXTUTAU/target/v1/" + value)));
        }
    }
    internal sealed record HotfixBundle(int Size, string Sha256);
    internal sealed record HotfixPatch(string Id, string Title, string Kind, string From, string Rid,
            string? Action = null, HotfixPackage? Package = null, string? MinVersion = null, string[]? Requires = null,
            HotfixAudience? Devices = null, HotfixRollout? Rollout = null, HotfixBundle? Bundle = null);
    internal sealed record HotfixCatalog(int Schema, long Revision, DateTimeOffset PublishedAt,
            DateTimeOffset ExpiresAt, HotfixPatch[] Patches, HotfixAudience? Devices = null);

    // Shared with the offline publisher. No URLs, paths or executable instructions in live patches.
    internal static class HotfixManifest {
        internal const string Repository = "heibaiya-dev/NEXTUTAU-Hotfix";
        internal const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQrE1dWFuX6e44fRgkJ1BqLU08VEz0YjyN+bT4tweJdV2/P4U/uujTIIduC3tgQTyahsYdrj3uUrBXF8B4uI1Ng==";
        internal const int MaxBundleBytes = 16384;
        sealed record Body(string Id, string Action, HotfixPackage? Package = null);
        internal const int MaxBytes = 128 * 1024;
        internal static readonly JsonSerializerOptions Json = new() {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            MaxDepth = 10,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        // Sign the exact UTF-8 catalog, independent of the outer JSON formatting. Verify on every
        // read, including the local cache. Expired catalogs still provide the revision floor.
        internal static HotfixCatalog Verify(byte[] envelope, string publicKey) {
            if (envelope.Length is 0 or > MaxBytes) throw new InvalidDataException("Invalid manifest length.");
            using var doc = JsonDocument.Parse(envelope, new JsonDocumentOptions { MaxDepth = 10, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("catalog", out var catalog) ||
                    !root.TryGetProperty("signature", out var signature) || signature.ValueKind != JsonValueKind.String ||
                    !signature.TryGetBytesFromBase64(out var bytes) || bytes.Length != 64) {
                throw new InvalidDataException("Missing hotfix signature.");
            }
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            if (!verifier.VerifyData(Encoding.UTF8.GetBytes(catalog.GetRawText()), bytes, HashAlgorithmName.SHA256)) {
                throw new InvalidDataException("Invalid hotfix signature.");
            }
            var data = catalog.Deserialize<HotfixCatalog>(Json) ?? throw new InvalidDataException("Missing catalog.");
            Validate(data);
            return data;
        }

        static bool Identifier(string value) => value.Length is > 0 and <= 120 && char.IsAsciiLetterOrDigit(value[0]) &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

        internal static bool ValidId(string id) => id != null && id.Length is > 7 and <= 71 &&
            id.StartsWith("Hotfix-", StringComparison.Ordinal) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        internal static (HotfixPatch Entry, byte[] Bytes) BuildBundle(HotfixPatch source) {
            if (source.Bundle != null || source.Action == null || !ValidId(source.Id)) throw new InvalidDataException("Invalid hotfix source.");
            CheckAction(source);
            if (source.Action is "backup-autosave" or "compact-title" or "package" &&
                    (MobileSystem(source.Rid) != null || source.Rollout?.Systems?.Any(s => s is "android" or "ios") == true)) {
                throw new InvalidDataException($"{source.Action} cannot target a mobile platform.");
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Body(source.Id, source.Action, source.Package), Json);
            var bundle = new HotfixBundle(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            return (source with { Action = null, Package = null, Bundle = bundle }, bytes);
        }

        internal static HotfixPatch ReadBundle(HotfixPatch entry, byte[] bytes) {
            if (entry.Bundle == null || bytes.Length > MaxBundleBytes || bytes.Length != entry.Bundle.Size ||
                    Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.Bundle.Sha256) {
                throw new InvalidDataException("Hotfix integrity check failed.");
            }
            var body = JsonSerializer.Deserialize<Body>(bytes, Json);
            if (body == null || body.Id != entry.Id) throw new InvalidDataException("Mismatched hotfix ID.");
            var patch = entry with { Action = body.Action, Package = body.Package };
            CheckAction(patch);
            return patch;
        }

        static void Validate(HotfixCatalog data) {
            if (data.Schema != 1 || data.Revision < 1 || data.ExpiresAt <= data.PublishedAt ||
                    data.ExpiresAt - data.PublishedAt > TimeSpan.FromDays(366) || data.Patches.Length > 128) {
                throw new InvalidDataException("Unsupported hotfix catalog.");
            }
            CheckDevices(data.Devices);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in data.Patches) {
                if (p == null || !ValidId(p.Id) || !ids.Add(p.Id) || !Identifier(p.Rid) ||
                        p.Action != null || p.Package != null || p.Bundle is not { Size: > 0 and <= MaxBundleBytes, Sha256.Length: 64 } ||
                        !p.Bundle.Sha256.All(char.IsAsciiHexDigitLower) ||
                        string.IsNullOrWhiteSpace(p.Title) || p.Title.Length > 120 || p.Title.Any(char.IsControl) ||
                        p.Kind is not ("fix" or "beta" or "feature") ||
                        (p.From != "any" && !ValidVersion(p.From)) ||
                        (p.MinVersion != null && !ValidVersion(p.MinVersion)) ||
                        (p.Kind == "beta" && p.MinVersion == null && p.Requires is not { Length: > 0 }) ||
                        p.Requires is { Length: > 32 } || p.Requires?.Any(x => !ValidId(x) || x == p.Id) == true) {
                    throw new InvalidDataException("Invalid patch, version or beta requirements.");
                }
                CheckDevices(p.Devices);
                p.Rollout?.Validate();
            }
        }

        static string? MobileSystem(string rid) => rid switch {
            "android-arm" or "android-arm64" or "android-x86" or "android-x64" => "android",
            "ios-arm64" or "iossimulator-arm64" or "iossimulator-x64" => "ios",
            _ => null,
        };

        static bool MobileOnly(HotfixPatch patch) {
            var systems = patch.Rollout?.Systems;
            if (patch.Rid == "any") return systems is { Length: > 0 } && systems.All(s => s is "android" or "ios");
            return MobileSystem(patch.Rid) is { } platform && systems?.Contains(platform) != false;
        }

        static void CheckAction(HotfixPatch p) {
            switch (p.Action) {
                case "backup-autosave" when p.Kind == "fix" && p.Package == null:
                case "sponsor-thanks" when p.Kind == "feature" && p.Package == null:
                case "compact-title" or "recent-search" when p.Kind != "fix" && p.Package == null:
                    break;
                case "mobile-https-links" when p.Kind == "fix" && p.Package == null:
                    // Never publish a mobile-only action as a universal patch. The signed index
                    // must be sufficient for desktop clients to skip it before fetching the body.
                    if (!MobileOnly(p)) {
                        throw new InvalidDataException("mobile-https-links requires a mobile RID or mobile-only rollout.systems.");
                    }
                    break;
                case "package" when p.Package is { } package && p.Rid.StartsWith("win-", StringComparison.Ordinal):
                    if (!ValidVersion(p.From) || !ValidVersion(package.Version) ||
                            SemanticVersion.Parse(package.Version) <= SemanticVersion.Parse(p.From)) {
                        throw new InvalidDataException("Expected a newer version of an exact base package.");
                    }
                    var prefix = $"NEXTUTAU.Local-{package.Version}-{p.Rid}";
                    CheckAsset(package.Full, prefix, "full");
                    if (package.Delta != null) CheckAsset(package.Delta, prefix, "delta");
                    break;
                default:
                    throw new InvalidDataException($"Unsupported hotfix action for {p.Id}.");
            }
        }

        static bool ValidVersion(string version) => Identifier(version) && SemanticVersion.TryParse(version, out _);

        static void CheckDevices(HotfixAudience? devices) {
            if (devices == null) return;
            foreach (var id in (devices.Allow ?? []).Concat(devices.Deny ?? [])) {
                if (id == null || id.Length != 64 || id.Any(c => !char.IsAsciiHexDigitLower(c)))
                    throw new InvalidDataException("Expected a hashed device target, not a device code.");
            }
        }

        static void CheckAsset(HotfixAsset asset, string prefix, string type) {
            if ((asset.FileName != $"{prefix}-{type}.nupkg" && asset.FileName != $"{prefix}-beta-{type}.nupkg") ||
                    asset.Size is <= 0 or > 1024L * 1024 * 1024 || asset.Sha256.Length != 64 || !asset.Sha256.All(Uri.IsHexDigit)) {
                throw new InvalidDataException("Invalid hotfix asset.");
            }
        }
    }
}
