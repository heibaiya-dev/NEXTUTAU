using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Velopack;

namespace OpenUtau.App.Updates {
    internal sealed record HotfixAsset(string FileName, long Size, string Sha256);
    internal sealed record HotfixPackage(string Version, HotfixAsset Full, HotfixAsset? Delta = null);
    internal sealed record HotfixAndroidPackage(long VersionCode, string VersionName, HotfixAsset Full);
    internal sealed record HotfixLayout(string Navigation, string[] Actions, string[] Destinations,
            int RailWidth, int RailBreakpoint, string Density);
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
            HotfixAudience? Devices = null, HotfixRollout? Rollout = null, HotfixBundle? Bundle = null,
            HotfixAndroidPackage? AndroidPackage = null, HotfixLayout? Layout = null, string? Reason = null);
    internal sealed record HotfixCatalog(int Schema, long Revision, DateTimeOffset PublishedAt,
            DateTimeOffset ExpiresAt, HotfixPatch[] Patches, HotfixAudience? Devices = null);

    // Shared with the offline publisher. No URLs, paths or executable instructions in live patches.
    internal static class HotfixManifest {
        internal const string Repository = "heibaiya-dev/NEXTUTAU-Hotfix";
        internal const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQrE1dWFuX6e44fRgkJ1BqLU08VEz0YjyN+bT4tweJdV2/P4U/uujTIIduC3tgQTyahsYdrj3uUrBXF8B4uI1Ng==";
        internal const int MaxBundleBytes = 16384;
        internal const string UpgradeMinVersion = "26.1.0-canary.5.aurora.5.ltsc.2";
        internal const string AccessGroup = "android-access-v1";
        internal const string AccessMinVersion = "26.1.0-canary.5.aurora.5.ltsc.3";
        static readonly SemanticVersion UpgradeFloor = SemanticVersion.Parse(UpgradeMinVersion);
        sealed record Body(string Id, string Action, HotfixPackage? Package = null,
                HotfixAndroidPackage? AndroidPackage = null, HotfixLayout? Layout = null, string? Reason = null);
        internal const int MaxBytes = 128 * 1024;
        internal static readonly JsonSerializerOptions Json = new() {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RequirePayloadValues } },
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            MaxDepth = 10,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        // An omitted action-specific field is different from an explicit null. Enforce this on
        // patch.json, the signed index and the bundle before their optional arguments default.
        static void RequirePayloadValues(JsonTypeInfo type) {
            if (type.Type != typeof(HotfixPatch) && type.Type != typeof(Body) && type.Type != typeof(HotfixPackage)) return;
            foreach (var field in type.Properties) {
                if (field.Name is "action" or "package" or "androidPackage" or "layout" or "reason" or "bundle" or "delta") {
                    field.IsSetNullable = false;
                }
            }
        }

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

        static bool Identifier(string value, int maxLength = 120) => value is { Length: > 0 } && value.Length <= maxLength &&
            char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

        internal static bool ValidId(string id) => id != null && id.Length is > 7 and <= 71 &&
            id.StartsWith("Hotfix-", StringComparison.Ordinal) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        internal static (HotfixPatch Entry, byte[] Bytes) BuildBundle(HotfixPatch source) {
            if (source.Bundle != null || source.Action == null || !ValidId(source.Id)) throw new InvalidDataException("Invalid hotfix source.");
            CheckAction(source);
            var body = new Body(source.Id, source.Action, source.Package, source.AndroidPackage, source.Layout, source.Reason);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
            var bundle = new HotfixBundle(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            // Keep the schema-1 routing index readable even to clients that know none of these actions.
            return (source with { Action = null, Package = null, AndroidPackage = null, Layout = null, Reason = null, Bundle = bundle }, bytes);
        }

        static bool HasBody(HotfixPatch entry) => entry.Action != null || entry.Package != null ||
            entry.AndroidPackage != null || entry.Layout != null || entry.Reason != null;

        internal static HotfixPatch ReadBundle(HotfixPatch entry, byte[] bytes) {
            if (HasBody(entry) || entry.Bundle == null || bytes.Length > MaxBundleBytes || bytes.Length != entry.Bundle.Size ||
                    Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.Bundle.Sha256) {
                throw new InvalidDataException("Hotfix integrity check failed.");
            }
            var body = JsonSerializer.Deserialize<Body>(bytes, Json);
            if (body == null || body.Id != entry.Id) throw new InvalidDataException("Mismatched hotfix ID.");
            var patch = entry with {
                Action = body.Action, Package = body.Package, AndroidPackage = body.AndroidPackage, Layout = body.Layout,
                Reason = body.Reason,
            };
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
                        HasBody(p) || p.Bundle is not { Size: > 0 and <= MaxBundleBytes, Sha256.Length: 64 } ||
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

        // Older clients must be able to rule out new actions using only the signed routing fields.
        static bool HasUpgradeFloor(HotfixPatch p) => p.MinVersion is { } min && ValidVersion(min) &&
            SemanticVersion.Parse(min) >= UpgradeFloor;

        static void CheckAction(HotfixPatch p) {
            if (p.Kind is not ("fix" or "feature" or "beta") || (p.From != "any" && !ValidVersion(p.From)) ||
                    (p.Action == "package") != (p.Package != null) ||
                    (p.Action == "android-package") != (p.AndroidPackage != null) ||
                    (p.Action == "android-access-denied") != (p.Reason != null) ||
                    (p.Action == "android-access-denied") != (p.Rollout?.Group == AccessGroup) ||
                    (p.Action == "mobile-layout") != (p.Layout != null)) {
                throw new InvalidDataException($"Invalid hotfix action or payload for {p.Id}.");
            }
            if (p.Action is "backup-autosave" or "compact-title" or "package" &&
                    (MobileSystem(p.Rid) != null || p.Rollout?.Systems?.Any(s => s is "android" or "ios") == true)) {
                throw new InvalidDataException($"{p.Action} cannot target a mobile platform.");
            }
            switch (p.Action) {
                case "backup-autosave" when p.Kind == "fix":
                case "sponsor-thanks" when p.Kind == "feature":
                case "compact-title" or "recent-search" when p.Kind != "fix":
                    break;
                case "mobile-https-links" when p.Kind == "fix":
                    if (!MobileOnly(p)) {
                        throw new InvalidDataException("mobile-https-links requires a mobile RID or mobile-only rollout.systems.");
                    }
                    break;
                case "android-access-denied":
                    if (p.Kind != "feature" || p.From != "any" || p.Rid != "any" || p.Requires != null ||
                            p.Devices is not { Allow.Length: > 0, Deny: null } ||
                            p.Rollout is not { Systems: ["android"], Percent: 0 or 100, Languages: null, UsesLocation: false, Group: AccessGroup } ||
                            p.MinVersion == null || !ValidVersion(p.MinVersion) ||
                            SemanticVersion.Parse(p.MinVersion) < SemanticVersion.Parse(AccessMinVersion) ||
                            p.Reason is not { Length: > 0 and <= 240 } reason || reason.Trim() != reason || reason.Any(char.IsControl)) {
                        throw new InvalidDataException($"android-access-denied requires explicit devices.allow, Android only, 0 or 100%, minVersion >= {AccessMinVersion} and a public reason (1–240 characters).");
                    }
                    CheckDevices(p.Devices);
                    break;
                case "android-package" when p.AndroidPackage is { } android:
                    if (!HasUpgradeFloor(p) || p.Rid is not ("android-arm64" or "android-x64") ||
                            p.Rollout?.Systems is not (null or ["android"])) {
                        throw new InvalidDataException($"android-package requires an Android 64-bit RID and minVersion >= {UpgradeMinVersion}.");
                    }
                    CheckAndroidPackage(android);
                    break;
                case "mobile-layout" when p.Kind is "feature" or "beta" && p.Layout is { } layout:
                    if (!HasUpgradeFloor(p) || !MobileOnly(p) ||
                            p.Rollout?.Systems?.Any(s => s is not ("android" or "ios")) == true) {
                        throw new InvalidDataException($"mobile-layout requires mobile targets and minVersion >= {UpgradeMinVersion}.");
                    }
                    CheckLayout(layout);
                    break;
                case "package" when p.Package is { } package:
                    if (PackageTarget(p) == null) {
                        throw new InvalidDataException($"Expected a newer exact-base package or a full-only Windows x64/arm64 upgrade with minVersion >= {UpgradeMinVersion}.");
                    }
                    var prefix = $"NEXTUTAU.Local-{package.Version}-{p.Rid}";
                    CheckAsset(package.Full, prefix, "full");
                    if (package.Delta != null) CheckAsset(package.Delta, prefix, "delta");
                    break;
                default:
                    throw new InvalidDataException($"Unsupported hotfix action for {p.Id}.");
            }
        }

        // This checks the signed base, not the installed version. A full-only target can be
        // superseded while still in the catalog, so callers must also compare it with the running app.
        internal static SemanticVersion? PackageTarget(HotfixPatch p) {
            if (p.Action != "package" || p.Package is not { } package || p.AndroidPackage != null || p.Layout != null ||
                    !p.Rid.StartsWith("win-", StringComparison.Ordinal) || !ValidVersion(package.Version)) return null;
            var target = SemanticVersion.Parse(package.Version);
            if (p.From == "any") {
                return p.Rid is "win-x64" or "win-arm64" && package.Delta == null && HasUpgradeFloor(p) &&
                    target > SemanticVersion.Parse(p.MinVersion!) ? target : null;
            }
            return ValidVersion(p.From) && target > SemanticVersion.Parse(p.From) ? target : null;
        }

        static void CheckAndroidPackage(HotfixAndroidPackage package) {
            var asset = package.Full;
            if (package.VersionCode is < 1 or > 2_100_000_000 || string.IsNullOrWhiteSpace(package.VersionName) ||
                    package.VersionName.Length > 120 || package.VersionName.Any(char.IsControl) ||
                    asset == null || !Identifier(asset.FileName, 180) || asset.FileName.Contains("..", StringComparison.Ordinal) ||
                    !asset.FileName.EndsWith(".apk", StringComparison.Ordinal) || asset.Size is <= 0 or > 1024L * 1024 * 1024 ||
                    asset.Sha256 is not { Length: 64 } || !asset.Sha256.All(char.IsAsciiHexDigitLower)) {
                throw new InvalidDataException("Invalid Android package version or APK asset.");
            }
        }

        static void CheckLayout(HotfixLayout layout) {
            if (layout.Navigation is not ("auto" or "bottom" or "rail") ||
                    layout.Actions is not (["new", "open"] or ["open", "new"]) ||
                    layout.Destinations is not { Length: 3 } || !layout.Destinations.Contains("recent") ||
                    !layout.Destinations.Contains("templates") || !layout.Destinations.Contains("singers") ||
                    layout.RailWidth is < 184 or > 280 || layout.RailBreakpoint is < 600 or > 1200 ||
                    layout.Density is not ("auto" or "compact" or "comfortable")) {
                throw new InvalidDataException("Invalid mobile layout.");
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
