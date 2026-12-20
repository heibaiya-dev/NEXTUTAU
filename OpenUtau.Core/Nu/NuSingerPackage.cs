using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Nu {
    public sealed class NuSingerDefinition {
        [JsonInclude, JsonRequired, JsonPropertyOrder(-1)]
        internal int Version { get; set; } = NuSingerPackage.FormatVersion;
        [JsonRequired]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string Readme { get; set; } = string.Empty;
        public string Avatar { get; set; } = string.Empty;
        public string Portrait { get; set; } = string.Empty;
        [JsonIgnore]
        public string DirectoryPath { get; set; } = string.Empty;
        public List<NuSingerMember> Members { get; set; } = new();
    }

    public sealed class NuSingerMember {
        public string Language { get; set; } = string.Empty;
        public string SingerId { get; set; } = string.Empty;
        public string PhonemizerId { get; set; } = string.Empty;
        public string BankPath { get; set; } = string.Empty;
    }

    /// <summary>
    /// A .nus is a ZIP with the same layout as an installed NU-{id} directory.
    /// Only the manifest, its artwork and explicitly referenced banks belong to the package.
    /// </summary>
    public static class NuSingerPackage {
        public const string ManifestName = "nu-singer.json";
        internal const int FormatVersion = 1;
        const int MaxManifestBytes = 1024 * 1024;
        const int MaxEntries = 250_000;
        const long MaxUnpackedBytes = 32L << 30;
        static readonly JsonSerializerOptions JsonOptions = new() {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            WriteIndented = true,
            AllowDuplicateProperties = false,
            RespectNullableAnnotations = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        static readonly StringComparer LocalPaths = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static readonly Regex LanguageCode = new(@"\A[a-z]{2,8}(-[a-z0-9]{1,8})*\z");
        // Apply the same rules to archive names on every OS, including Windows devices and streams.
        static readonly Regex UnsafePart = new(
            @"[\x00-\x1F<>:""\\|?*]|[ .]\z|\A(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static IEnumerable<NuSingerDefinition> LoadInstalled(string singersRoot) {
            if (!Directory.Exists(singersRoot)) {
                yield break;
            }
            foreach (var directory in Directory.EnumerateDirectories(Path.GetFullPath(singersRoot), "NU-*")) {
                if (!IsId(Path.GetFileName(directory)[3..])) {
                    continue;
                }
                NuSingerDefinition definition;
                try {
                    definition = ReadInstalled(directory, allowMissing: true);
                } catch (Exception e) {
                    Log.Warning(e, "Cannot load NU SINGER from {Directory}", directory);
                    continue;
                }
                yield return definition;
            }
        }

        public static NuSingerDefinition Save(NuSingerDefinition definition, string singersRoot) {
            var manifest = CopyDefinition(definition);
            var root = PrepareRoot(singersRoot);
            var target = Path.Combine(root, "NU-" + manifest.Id);
            var existing = Directory.Exists(target) ? ReadInstalled(target, allowMissing: true) : null;
            foreach (var member in manifest.Members.Where(m => m.BankPath.Length > 0)) {
                member.BankPath = EmbeddedPath(member, existing);
            }

            var added = new List<string>();
            void WriteArtwork(string directory) {
                manifest.Avatar = SaveAsset(manifest.Avatar, existing?.Avatar, directory, "avatar", added);
                manifest.Portrait = SaveAsset(manifest.Portrait, existing?.Portrait, directory, "portrait", added);
            }

            if (existing == null) {
                return CreateInstallation(root, manifest, WriteArtwork);
            }
            // Switching the manifest is the commit point. Never replace the bank tree or
            // remove other files in an existing installation during a metadata edit.
            try {
                WriteArtwork(target);
                var json = Serialize(manifest);
                WriteAtomically(Path.Combine(target, ManifestName), stream => stream.Write(json));
            } catch {
                foreach (var path in added) {
                    File.Delete(path);
                }
                throw;
            }
            return ResolvePaths(manifest, target);
        }

        public static void Export(NuSingerDefinition definition, string path,
            IReadOnlyDictionary<string, USinger> singers, bool includeBanks) {
            var manifest = CopyDefinition(definition);
            var output = Path.GetFullPath(path);
            NuSingerDefinition? owner = null;
            if (includeBanks && manifest.Members.Any(m => m.BankPath.Length > 0)) {
                var directory = AbsolutePath(definition.DirectoryPath);
                if (Path.GetFileName(directory) != "NU-" + manifest.Id) {
                    throw new InvalidDataException("NU SINGER bank does not belong to this installation.");
                }
                owner = ReadInstalled(directory);
            }
            var banks = new Dictionary<string, string>(LocalPaths);
            foreach (var member in manifest.Members) {
                if (!includeBanks) {
                    member.BankPath = string.Empty;
                    continue;
                }
                string bank;
                if (member.BankPath.Length > 0) {
                    bank = Path.GetFullPath(EmbeddedPath(member, owner), owner!.DirectoryPath);
                } else {
                    if (!singers.TryGetValue(member.SingerId, out var singer) || !Directory.Exists(singer.Location)) {
                        throw new InvalidDataException($"Cannot embed voicebank '{member.SingerId}'.");
                    }
                    bank = AbsolutePath(singer.Location);
                    if (!string.IsNullOrEmpty(singer.BasePath) && !IsChild(singer.BasePath, bank)) {
                        throw new InvalidDataException($"Voicebank '{member.SingerId}' is outside its singers directory.");
                    }
                }
                if (!banks.TryGetValue(bank, out var relative)) {
                    if (IsChild(bank, output) || File.Exists(Path.Combine(bank, ManifestName))) {
                        throw new InvalidDataException("Recursive NU SINGER export is not allowed.");
                    }
                    CheckFile(bank, VoicebankLoader.kCharTxt);
                    relative = $"banks/{banks.Count}";
                    banks.Add(bank, relative);
                }
                member.BankPath = relative;
            }
            manifest.Avatar = AssetName(definition.Avatar, "avatar");
            manifest.Portrait = AssetName(definition.Portrait, "portrait");
            var json = Serialize(manifest);
            WriteAtomically(output, stream => {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
                using (var destination = zip.CreateEntry(ManifestName).Open()) {
                    destination.Write(json);
                }
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName };
                long remaining = MaxUnpackedBytes - json.Length;
                void AddFile(string name, string source) {
                    if (name.Length == 0) {
                        return;
                    }
                    var file = new FileInfo(source);
                    if (LocalPaths.Equals(output, file.FullName) || !names.Add(name) || names.Count > MaxEntries ||
                        (remaining -= file.Length) < 0) {
                        throw new InvalidDataException($"Cannot package '{name}'.");
                    }
                    zip.CreateEntryFromFile(source, name, CompressionLevel.Fastest);
                }
                AddFile(manifest.Avatar, definition.Avatar);
                AddFile(manifest.Portrait, definition.Portrait);
                foreach (var (directory, prefix) in banks) {
                    PackBank(directory, prefix, AddFile);
                }
            });
        }

        /// <summary>Returns validated package-relative names without unpacking or opening external files.</summary>
        public static NuSingerDefinition Inspect(string path) {
            using var zip = ZipFile.OpenRead(path);
            return ReadPackage(zip);
        }

        public static NuSingerDefinition Install(string path, string singersRoot) {
            using var zip = ZipFile.OpenRead(path);
            var manifest = ReadPackage(zip);
            var root = PrepareRoot(singersRoot);
            while (Path.Exists(Path.Combine(root, "NU-" + manifest.Id))) {
                manifest.Id = Guid.NewGuid().ToString("N");
            }
            return CreateInstallation(root, manifest, directory => {
                var buffer = new byte[65536];
                foreach (var entry in zip.Entries) {
                    if (entry.FullName == ManifestName || entry.FullName.EndsWith('/')) {
                        continue;
                    }
                    var file = Path.GetFullPath(entry.FullName, directory);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    using var output = File.Open(file, FileMode.CreateNew, FileAccess.Write);
                    CopyEntry(entry, output, buffer);
                }
            });
        }

        static NuSingerDefinition CreateInstallation(string root, NuSingerDefinition manifest, Action<string> populate) {
            var target = Path.Combine(root, "NU-" + manifest.Id);
            var stage = Path.Combine(root, ".nu-install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try {
                populate(stage);
                File.WriteAllBytes(Path.Combine(stage, ManifestName), Serialize(manifest));
                Directory.Move(stage, target);
            } catch {
                Directory.Delete(stage, recursive: true);
                throw;
            }
            return ResolvePaths(manifest, target);
        }

        static void WriteAtomically(string destination, Action<Stream> write) {
            var parent = AbsolutePath(Path.GetDirectoryName(destination)!);
            if (Path.Exists(destination)) {
                RejectLink(destination);
            }
            var temporary = Path.Combine(parent, $".{Guid.NewGuid():N}.tmp");
            try {
                using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write)) {
                    write(stream);
                }
                File.Move(temporary, destination, overwrite: true);
            } finally {
                File.Delete(temporary);
            }
        }

        static string SaveAsset(string source, string? previous, string directory, string role, List<string> added) {
            if (source.Length == 0) {
                return string.Empty;
            }
            if (LocalPaths.Equals(source, previous)) {
                return "assets/" + Path.GetFileName(source);
            }
            var name = AssetName(source, $"{role}-{Guid.NewGuid():N}");
            var assets = Directory.CreateDirectory(Path.Combine(directory, "assets"));
            RejectLink(assets.FullName);
            var path = Path.Combine(directory, name);
            using var input = File.OpenRead(source);
            using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write);
            added.Add(path);
            input.CopyTo(output);
            return name;
        }

        static string AssetName(string source, string role) {
            if (source.Length == 0) {
                return string.Empty;
            }
            var file = AbsolutePath(source);
            var name = "assets/" + role + Path.GetExtension(file);
            ValidatePath(name);
            return name;
        }

        static string EmbeddedPath(NuSingerMember member, NuSingerDefinition? owner) {
            if (owner == null || !owner.Members.Any(m => m.SingerId == member.SingerId &&
                    LocalPaths.Equals(m.BankPath, member.BankPath))) {
                throw new InvalidDataException($"Unknown embedded bank for '{member.SingerId}'.");
            }
            return "banks/" + Path.GetFileName(member.BankPath);
        }

        static void PackBank(string directory, string prefix, Action<string, string> addFile) {
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos()) {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) {
                    throw new InvalidDataException($"Cannot embed link '{item.Name}'.");
                }
                if (item.Name is ".git" or ".hg" or ".svn") {
                    continue;
                }
                var name = prefix + "/" + item.Name;
                ValidatePath(name);
                if (item is DirectoryInfo) {
                    // Stop at nested singer installations, including other NU packages.
                    if (File.Exists(Path.Combine(item.FullName, ManifestName)) ||
                        File.Exists(Path.Combine(item.FullName, VoicebankLoader.kCharTxt))) {
                        continue;
                    }
                    PackBank(item.FullName, name, addFile);
                } else if (!item.Extension.Equals(".nus", StringComparison.OrdinalIgnoreCase)) {
                    if (item.Name.Equals(VoicebankLoader.kCharTxt, StringComparison.OrdinalIgnoreCase)) {
                        name = prefix + "/" + VoicebankLoader.kCharTxt;
                    }
                    addFile(name, item.FullName);
                }
            }
        }

        static NuSingerDefinition ReadInstalled(string directory, bool allowMissing = false) {
            RejectLink(directory);
            var file = CheckFile(directory, ManifestName);
            using var stream = File.OpenRead(file);
            if (stream.Length > MaxManifestBytes) {
                throw new InvalidDataException("NU SINGER manifest is too large.");
            }
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            var manifest = Parse(data);
            if (Path.GetFileName(directory) != "NU-" + manifest.Id) {
                throw new InvalidDataException("NU SINGER ID does not match its installation directory.");
            }
            foreach (var name in RequiredFiles(manifest).Distinct()) {
                try {
                    CheckFile(directory, name);
                } catch (Exception e) when (allowMissing && e is FileNotFoundException or DirectoryNotFoundException) {
                    // Keep the original path so a missing language stays isolated and can be repaired.
                    Log.Warning("NU SINGER {Directory} is missing {File}", directory, name);
                }
            }
            return ResolvePaths(manifest, directory);
        }

        static NuSingerDefinition ResolvePaths(NuSingerDefinition manifest, string directory) {
            string Resolve(string name) => name.Length == 0 ? string.Empty : Path.GetFullPath(name, directory);
            manifest.DirectoryPath = directory;
            manifest.Avatar = Resolve(manifest.Avatar);
            manifest.Portrait = Resolve(manifest.Portrait);
            foreach (var member in manifest.Members) {
                member.BankPath = Resolve(member.BankPath);
                member.SingerId = member.SingerId.Replace('/', Path.DirectorySeparatorChar);
            }
            return manifest;
        }

        static NuSingerDefinition ReadPackage(ZipArchive zip) {
            var header = zip.GetEntry(ManifestName);
            if (header == null || header.Length > MaxManifestBytes || zip.Entries.Count > MaxEntries) {
                throw new InvalidDataException("Missing or oversized NU SINGER manifest or package.");
            }
            using var data = new MemoryStream();
            CopyEntry(header, data, new byte[8192]);
            var manifest = Parse(data.ToArray());
            foreach (var name in RequiredFiles(manifest)) {
                if (zip.GetEntry(name) == null) {
                    throw new InvalidDataException($"Missing NU SINGER file '{name}'.");
                }
            }
            var banks = manifest.Members.Select(m => m.BankPath).Where(p => p.Length > 0).ToHashSet();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long remaining = MaxUnpackedBytes;
            foreach (var entry in zip.Entries) {
                var folder = entry.FullName.EndsWith('/');
                var name = folder ? entry.FullName[..^1] : entry.FullName;
                ValidatePath(name);
                var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                if (!names.Add(name) || entry.Length < 0 || (remaining -= entry.Length) < 0 ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    unixType is not (0 or 0x4000 or 0x8000) || folder && entry.Length != 0) {
                    throw new InvalidDataException($"Invalid NU SINGER entry '{name}'.");
                }
                if (folder ? name is "assets" or "banks" || banks.Contains(name)
                           : name == ManifestName || name == manifest.Avatar || name == manifest.Portrait) {
                    continue;
                }
                // A bank may contain arbitrary models, samples and nested resources.
                var parts = name.Split('/', 3);
                if (parts.Length != 3 || !banks.Contains(parts[0] + "/" + parts[1])) {
                    throw new InvalidDataException($"Undeclared NU SINGER entry '{name}'.");
                }
            }
            return manifest;
        }

        // ZipArchive exposes the central directory CRC but does not validate it on read.
        static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value => {
            uint crc = (uint)value;
            for (int i = 0; i < 8; i++) {
                crc = (crc & 1) == 0 ? crc >> 1 : 0xEDB88320u ^ (crc >> 1);
            }
            return crc;
        }).ToArray();

        static void CopyEntry(ZipArchiveEntry entry, Stream destination, byte[] buffer) {
            using var input = entry.Open();
            long remaining = entry.Length;
            uint crc = uint.MaxValue;
            int read;
            while ((read = input.Read(buffer)) > 0) {
                if ((remaining -= read) < 0) {
                    throw new InvalidDataException($"Oversized entry '{entry.FullName}'.");
                }
                foreach (byte b in buffer.AsSpan(0, read)) {
                    crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
                }
                destination.Write(buffer, 0, read);
            }
            if (remaining != 0 || ~crc != entry.Crc32) {
                throw new InvalidDataException($"Corrupt entry '{entry.FullName}'.");
            }
        }

        static IEnumerable<string> RequiredFiles(NuSingerDefinition manifest) {
            if (manifest.Avatar.Length > 0) yield return manifest.Avatar;
            if (manifest.Portrait.Length > 0) yield return manifest.Portrait;
            foreach (var member in manifest.Members.Where(m => m.BankPath.Length > 0)) {
                yield return member.BankPath + "/" + VoicebankLoader.kCharTxt;
            }
        }

        static NuSingerDefinition Parse(byte[] bytes) {
            try {
                var definition = JsonSerializer.Deserialize<NuSingerDefinition>(bytes, JsonOptions)
                    ?? throw new InvalidDataException("Missing NU SINGER definition.");
                var manifest = CopyDefinition(definition);
                ValidatePaths(manifest);
                return manifest;
            } catch (JsonException e) {
                throw new InvalidDataException("Invalid NU SINGER manifest.", e);
            }
        }

        static byte[] Serialize(NuSingerDefinition manifest) {
            ValidatePaths(manifest);
            foreach (var member in manifest.Members) {
                member.SingerId = member.SingerId.Replace('\\', '/');
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            if (bytes.Length > MaxManifestBytes) {
                throw new InvalidDataException("NU SINGER manifest is too large.");
            }
            return bytes;
        }

        static NuSingerDefinition CopyDefinition(NuSingerDefinition source) {
            if (source.Version != FormatVersion || !IsId(source.Id) || string.IsNullOrWhiteSpace(source.Name) ||
                source.Members is not { Count: > 0 }) {
                throw new InvalidDataException("Invalid or unsupported NU SINGER definition.");
            }
            var result = new NuSingerDefinition {
                Id = source.Id, Name = source.Name.Trim(), Author = source.Author, Readme = source.Readme,
                Avatar = source.Avatar, Portrait = source.Portrait,
            };
            var languages = new HashSet<string>();
            foreach (var member in source.Members) {
                var language = member?.Language?.Trim().Replace('_', '-').ToLowerInvariant();
                if (member == null || language == null || !LanguageCode.IsMatch(language) || !languages.Add(language) ||
                    string.IsNullOrWhiteSpace(member.SingerId) || member.SingerId.StartsWith("nu:", StringComparison.OrdinalIgnoreCase) ||
                    !IsIdentifier(member.SingerId) || !IsIdentifier(member.PhonemizerId)) {
                    throw new InvalidDataException($"Invalid or duplicate NU SINGER member '{language}'.");
                }
                result.Members.Add(new NuSingerMember {
                    Language = language, SingerId = member.SingerId,
                    PhonemizerId = member.PhonemizerId, BankPath = member.BankPath,
                });
            }
            return result;
        }

        static bool IsId(string id) => id is { Length: 32 } && Guid.TryParseExact(id, "N", out _);

        // Singer IDs may be nested folder names and script phonemizers use js:package/path IDs.
        static bool IsIdentifier(string id) => id.Length == 0 ||
            !id.Any(char.IsControl) && !id.StartsWith('/') && !id.StartsWith('\\') &&
            !(id.Length > 1 && id[1] == ':') && !id.Contains(":/") && !id.Contains(":\\") &&
            !id.Split('/', '\\').Any(p => p is "." or "..");

        static void ValidatePaths(NuSingerDefinition manifest) {
            static void Check(string name, string parent) {
                if (name.Length == 0) return;
                ValidatePath(name);
                if (!name.StartsWith(parent, StringComparison.Ordinal) || name.LastIndexOf('/') != parent.Length - 1) {
                    throw new InvalidDataException($"Invalid NU SINGER path '{name}'.");
                }
            }
            Check(manifest.Avatar, "assets/");
            Check(manifest.Portrait, "assets/");
            foreach (var member in manifest.Members) {
                Check(member.BankPath, "banks/");
            }
        }

        static void ValidatePath(string name) {
            var parts = name.Split('/');
            if (name.Length > 4096 || parts.Length > 128 ||
                parts.Any(p => p.Length is 0 or > 255 || UnsafePart.IsMatch(p))) {
                throw new InvalidDataException($"Unsafe NU SINGER path '{name}'.");
            }
        }

        static string AbsolutePath(string path) {
            if (!Path.IsPathFullyQualified(path) || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("..")) {
                throw new InvalidDataException("Expected an absolute local NU SINGER path.");
            }
            var absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            for (string? p = absolute; p != null; p = Path.GetDirectoryName(p)) {
                RejectLink(p);
            }
            return absolute;
        }

        static bool IsChild(string root, string path) {
            var relative = Path.GetRelativePath(root, path);
            return relative != "." && relative != ".." && !Path.IsPathRooted(relative) &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        static string PrepareRoot(string root) {
            string directory = Directory.CreateDirectory(root).FullName;
            RejectLink(directory);
            return directory;
        }

        static string CheckFile(string directory, string name) {
            var path = directory;
            foreach (var part in name.Split('/')) {
                path = Path.Combine(path, part);
                RejectLink(path);
            }
            if (!File.Exists(path)) {
                throw new InvalidDataException($"Missing NU SINGER file '{name}'.");
            }
            return path;
        }

        static void RejectLink(string path) {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) {
                throw new InvalidDataException($"NU SINGER path contains a link: '{path}'.");
            }
        }
    }
}
