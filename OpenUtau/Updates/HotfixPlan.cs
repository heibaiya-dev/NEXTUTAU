using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Velopack;

namespace OpenUtau.App.Updates {
    internal static class HotfixDevice {
        internal static readonly Lazy<string> Code = new(GetCode);
        internal static readonly Lazy<string?> MarkId = new(GetMarkId);

        internal static HotfixEnvironment Current() {
            string os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
            return new(Code.Value, os, CultureInfo.InstalledUICulture.Name);
        }

        static string GetCode() => FormatCode(ReadMachine() ?? ReadLocalSeed("Hotfixes"));

        // Separate derivation domain and fallback seed. Never use Code as the screen payload.
        static string? GetMarkId() {
            try {
                var source = Guid.TryParse(ReadMachine(), out var id) && id != Guid.Empty && id != Guid.AllBitsSet
                    ? id.ToString("N").ToUpperInvariant() : ReadLocalSeed("Watermark");
                var hash = SHA256.HashData(Encoding.ASCII.GetBytes("org.nextutau.desktop/screen-id/v1/" + source));
                return Convert.ToHexString(hash, 0, ScreenMarkCodec.IdentifierBytes);
            } catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
                    System.Security.SecurityException or NotSupportedException or CryptographicException) {
                return null;
            }
        }

        static string? ReadMachine() {
            // Do not store, log or send the system identifier. A read-only OS ID is stable across
            // portable and installed copies; use a per-user local seed on platforms without one.
            string? machine = null;
            try {
                if (OperatingSystem.IsWindows()) {
                    using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                    using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                    machine = key?.GetValue("MachineGuid") as string;
                } else if (OperatingSystem.IsLinux()) {
                    machine = File.ReadAllText("/etc/machine-id");
                }
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            return string.IsNullOrWhiteSpace(machine) || machine.Trim() == "uninitialized" ? null : machine;
        }

        static string ReadLocalSeed(string purpose) {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) throw new IOException("No local data directory for the device code.");
            var folder = Directory.CreateDirectory(Path.Combine(local, "NEXTUTAU", purpose));
            var seed = Path.Combine(folder.FullName, "device.id");
            if (!File.Exists(seed)) {
                using var file = new FileStream(seed, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(RandomNumberGenerator.GetBytes(32));
            }
            using var input = File.OpenRead(seed);
            if (input.Length != 32) throw new InvalidDataException("Invalid local device seed.");
            return Convert.ToHexString(SHA256.HashData(input));
        }

        internal static string FormatCode(string machine) {
            string source = "NEXTUTAU/device/v1/" + machine.Trim().ToLowerInvariant();
            var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)), 0, 16);
            return string.Join('-', Enumerable.Range(0, 4).Select(i => hex.Substring(8 * i, 8)));
        }
    }

    internal sealed record BetaGate(HotfixPatch Patch, bool NeedsVersion, string[] Missing);
    internal sealed record HotfixPlan(HotfixPatch[] Active, HotfixPatch? Package, BetaGate[] Blocked) {
        internal static readonly HotfixPlan Empty = new([], null, []);
        internal bool Has(string action) => Active.Any(p => p.Action == action);

        internal static HotfixPlan Select(HotfixCatalog catalog, string version, string rid, HotfixEnvironment device,
                bool features, bool beta, DateTimeOffset now, bool preview = false, bool ignoreLocation = false) {
            var target = device.Target;
            if (now >= catalog.ExpiresAt || catalog.PublishedAt > now.AddMinutes(5) ||
                    catalog.Devices?.Includes(target) == false) return Empty;
            var current = SemanticVersion.Parse(version);
            bool NeedsVersion(HotfixPatch p) => p.MinVersion != null && current < SemanticVersion.Parse(p.MinVersion);
            var pending = catalog.Patches.Where(p => (p.From == "any" || p.From == version) &&
                (p.Rid == "any" || p.Rid == rid) && p.Devices?.Includes(target) != false &&
                p.Rollout?.Matches(device, p.Id, ignoreLocation: preview && ignoreLocation) != false &&
                (p.Kind == "fix" || (p.Kind == "feature" && features) || (p.Kind == "beta" && beta))).ToList();
            var active = new Dictionary<string, HotfixPatch>();
            var packages = new List<(HotfixPatch Patch, SemanticVersion Version)>();
            // Resolve the dependency graph regardless of publication order. Cycles, declined features
            // and packages awaiting a restart never count as installed prerequisites.
            while (pending.RemoveAll(p => {
                if (NeedsVersion(p) || p.Requires?.All(active.ContainsKey) == false) return false;
                if (p.Action == null && !preview) return true;
                if (p.Action is "package" or "android-package") {
                    if (HotfixManifest.PackageTarget(p) is { } next && next > current) packages.Add((p, next));
                } else active.Add(p.Id, p);
                return true;
            }) > 0) { }
            var blocked = pending.Where(p => p.Kind == "beta").Select(p => new BetaGate(p, NeedsVersion(p),
                (p.Requires ?? []).Where(id => !active.ContainsKey(id)).ToArray())).ToArray();
            // An older fix must not mask a newer opted-in release. Prefer a fix, then an exact
            // base (which may provide a delta), only when the destination versions are equal.
            var package = packages.OrderByDescending(p => p.Version).ThenByDescending(p => p.Patch.Kind == "fix")
                .ThenByDescending(p => p.Patch.From != "any").Select(p => p.Patch).FirstOrDefault();
            return new(active.Values.ToArray(), package, blocked);
        }
    }
}
