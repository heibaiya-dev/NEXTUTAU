using System.Security.Cryptography;
using System.Text.Json;
using OpenUtau.App.Updates;

internal static class Program {
    private sealed record Channel(long Revision, int LifetimeDays, string[] Patches, HotfixAudience? Devices = null);

    private const string Usage = $"""
        NEXTUTAU offline hotfix publisher
          HotfixPublisher target <code>                    Print a device hash for devices.allow or devices.deny.
          HotfixPublisher access <id> <reason>             Read one install or screenshot target from stdin; emit a 0% draft.
        Example: ScreenMarkReader screenshot.png | HotfixPublisher access Hotfix-Example "Public reason"
        Review the target before setting percent to 100. Remove this patch and sign a newer revision to restore access.
          HotfixPublisher asset <path>                     Print fileName, size and sha256 for a .nupkg or .apk without executing it.
          HotfixPublisher preview <repo>                   Validate a draft in memory without a release key or writes.
          HotfixPublisher build <repo> <private-key.pem>   Sign the patches listed in channel.json with an external P-256 key.
          HotfixPublisher verify <repo>                    Verify manifest.json and every referenced .nuhtfx file.
        Increase revision before each build. Sources: <repo>/<id>/code/patch.json.
        android-package, mobile-layout and package with from=any require minVersion >= {HotfixManifest.UpgradeMinVersion}.
        Package assets: https://github.com/{HotfixManifest.Repository}/releases/download/<id>/<fileName>.
        """;

    private static int Main(string[] args) {
        try {
            switch (args) {
                case [] or ["-h" or "--help" or "help"]:
                    Console.WriteLine(Usage);
                    break;
                case ["target", var code]:
                    Console.WriteLine(HotfixAudience.Target(code));
                    break;
                case ["access", var id, var reason]:
                    string target = Console.ReadLine()?.Trim() ?? "";
                    if (target.Length != 64 || !target.All(char.IsAsciiHexDigitLower) ||
                        (Console.IsInputRedirected && Console.ReadLine() != null))
                        throw new InvalidDataException("Expected exactly one verified device target on stdin.");
                    var rule = new HotfixPatch(id, "Android 设备使用限制", "feature", "any", "any",
                        Action: "android-access-denied", MinVersion: HotfixManifest.AccessMinVersion,
                        Devices: new([target]), Rollout: new(Systems: ["android"], Percent: 0, Group: HotfixManifest.AccessGroup), Reason: reason);
                    HotfixManifest.BuildBundle(rule);
                    Console.WriteLine(JsonSerializer.Serialize(rule, HotfixManifest.Json));
                    break;
                case ["asset", var path]:
                    using (var file = File.OpenRead(path)) {
                        var asset = new HotfixAsset(Path.GetFileName(path), file.Length,
                            Convert.ToHexStringLower(SHA256.HashData(file)));
                        Console.WriteLine(JsonSerializer.Serialize(asset, HotfixManifest.Json));
                    }
                    break;
                case ["preview", var draft]:
                    Build(CheckedPath(Path.GetFullPath(draft), directory: true), null);
                    break;
                case ["build", var repo, var key]:
                    Build(CheckedPath(Path.GetFullPath(repo), directory: true), key);
                    break;
                case ["verify", var root]:
                    Verify(CheckedPath(Path.GetFullPath(root), directory: true));
                    break;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
            return 0;
        } catch (Exception e) {
            Console.Error.WriteLine($"HotfixPublisher: {e.Message}");
            return 1;
        }
    }

    private static void Build(string repo, string? keyPath) {
        // Keep concurrent publishers from building against the same revision floor.
        using var input = File.Open(CheckedPath(Path.Combine(repo, "channel.json")),
            FileMode.Open, FileAccess.Read, FileShare.None);
        var channel = JsonSerializer.Deserialize<Channel>(input, HotfixManifest.Json)
            ?? throw new InvalidDataException("Missing channel configuration.");
        if (channel.LifetimeDays is < 1 or > 366) throw new InvalidDataException("lifetimeDays must be 1..366.");
        string manifest = CheckedPath(Path.Combine(repo, "manifest.json"));
        long previous = File.Exists(manifest) ? ReadManifest(manifest).Revision : 0;
        if (channel.Revision <= previous) throw new InvalidDataException($"revision must be greater than {previous}.");

        var entries = new List<HotfixPatch>();
        var bundles = new Dictionary<string, (string Path, byte[] Bytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in channel.Patches) {
            string folder = PatchDirectory(repo, id);
            string code = CheckedPath(Path.Combine(folder, "code"), directory: true);
            string path = CheckedPath(Path.Combine(code, "patch.json"));
            var source = JsonSerializer.Deserialize<HotfixPatch>(File.ReadAllText(path), HotfixManifest.Json);
            if (source == null || source.Id != id) throw new InvalidDataException($"{path} must specify id '{id}'.");
            var (entry, bytes) = HotfixManifest.BuildBundle(source);
            entries.Add(entry);
            bundles.Add(id, (CheckedPath(Path.Combine(folder, $"{id}.nuhtfx")), bytes));
        }

        var now = DateTimeOffset.UtcNow;
        var catalog = new HotfixCatalog(1, channel.Revision, now, now.AddDays(channel.LifetimeDays),
            entries.ToArray(), channel.Devices);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (keyPath != null) {
            key.ImportFromPem(File.ReadAllText(keyPath));
            if (key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
                    !key.ExportSubjectPublicKeyInfo().SequenceEqual(Convert.FromBase64String(HotfixManifest.PublicKey))) {
                throw new InvalidDataException("Expected the P-256 private key matching HotfixManifest.PublicKey.");
            }
        }
        byte[] envelope = Sign(catalog, key);
        var verified = HotfixManifest.Verify(envelope, keyPath == null
            ? Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) : HotfixManifest.PublicKey);
        foreach (var entry in verified.Patches) {
            var patch = HotfixManifest.ReadBundle(entry, bundles[entry.Id].Bytes);
            if (keyPath == null) {
                Console.WriteLine($"{patch.Id}: {patch.Kind}/{patch.Action}, {patch.Rid}, from={patch.From}, min={patch.MinVersion ?? "-"}, {patch.Rollout?.Percent ?? 100}%");
            }
        }
        if (keyPath == null) {
            Console.WriteLine($"Preview revision {verified.Revision}: {verified.Patches.Length} patches. No release key or files written.");
            return;
        }
        Publish(bundles.Values.Append((manifest, envelope)));
        Console.WriteLine($"Built revision {verified.Revision} ({verified.Patches.Length} patches).");
    }

    private static byte[] Sign(HotfixCatalog catalog, ECDsa key) {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(catalog, HotfixManifest.Json);
        byte[] signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            writer.WritePropertyName("catalog");
            writer.WriteRawValue(payload);
            writer.WriteBase64String("signature", signature);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static void Verify(string repo) {
        var catalog = ReadManifest(CheckedPath(Path.Combine(repo, "manifest.json")));
        foreach (var entry in catalog.Patches) {
            string folder = PatchDirectory(repo, entry.Id);
            string path = CheckedPath(Path.Combine(folder, $"{entry.Id}.nuhtfx"));
            HotfixManifest.ReadBundle(entry, ReadBytes(path, entry.Bundle!.Size));
        }
        Console.WriteLine($"Verified revision {catalog.Revision} ({catalog.Patches.Length} patches).");
    }

    private static HotfixCatalog ReadManifest(string path) =>
        HotfixManifest.Verify(ReadBytes(path, HotfixManifest.MaxBytes), HotfixManifest.PublicKey);

    private static byte[] ReadBytes(string path, int limit) {
        using var file = File.OpenRead(path);
        long length = file.Length;
        if (length > limit) throw new InvalidDataException($"File too large: {path}");
        byte[] bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static string PatchDirectory(string repo, string id) {
        if (!HotfixManifest.ValidId(id)) throw new InvalidDataException("Invalid hotfix directory name.");
        // Query only this literal ID and check on-disk casing even on Windows.
        string folder = Directory.EnumerateDirectories(repo, id).FirstOrDefault(dir => Path.GetFileName(dir) == id)
            ?? throw new DirectoryNotFoundException($"Expected an exact directory match for {id}.");
        return CheckedPath(folder, directory: true);
    }

    private static string CheckedPath(string path, bool directory = false) {
        try {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint) || attrs.HasFlag(FileAttributes.Directory) != directory) {
                throw new InvalidDataException($"Unexpected file type or link: {path}");
            }
        } catch (FileNotFoundException) when (!directory) {
            // Outputs may not exist yet. Opening a missing input will still fail.
        }
        return path;
    }

    private static void Publish(IEnumerable<(string Path, byte[] Bytes)> files) {
        var staged = new List<(string Temp, string Target)>();
        try {
            foreach (var (path, bytes) in files) {
                string temp = $"{path}.{Guid.NewGuid():N}.tmp";
                using var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                staged.Add((temp, path));
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            // Same-directory renames are atomic. The manifest is always the last file.
            foreach (var (temp, target) in staged) File.Move(temp, target, overwrite: true);
        } finally {
            foreach (var (temp, _) in staged) File.Delete(temp);
        }
    }
}
