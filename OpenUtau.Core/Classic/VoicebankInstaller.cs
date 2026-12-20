using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SharpCompress.Archives;
using SharpCompress.Common;
using YamlDotNet.RepresentationModel;
using static OpenUtau.Classic.VoicebankLoader;

namespace OpenUtau.Classic {
    public partial class VoicebankInstaller {
        private readonly string basePath;
        private readonly Action<double, string> progress;
        private readonly Encoding archiveEncoding;
        private readonly Encoding textEncoding;

        public VoicebankInstaller(string basePath, Action<double, string> progress, Encoding archiveEncoding, Encoding textEncoding) {
            this.basePath = Path.GetFullPath(basePath);
            this.progress = progress;
            this.archiveEncoding = archiveEncoding;
            this.textEncoding = textEncoding;
        }

        public void Install(string path, string singerType) =>
            Install(path, Analyze(path, archiveEncoding, textEncoding, singerType));

        public void Install(string path, VoicebankAnalysis analysis, bool allowIncomplete = false) {
            if (!analysis.CanInstall && !allowIncomplete) {
                throw new InvalidDataException("No usable OTO audio found.");
            }
            var source = new FileInfo(path);
            if (source.FullName != analysis.Source.FullName || source.Length != analysis.Source.Length ||
                    source.LastWriteTimeUtc != analysis.Source.LastWriteTimeUtc) {
                throw new IOException("The archive changed after inspection.");
            }
            using var stream = File.OpenRead(path);
            using var archive = ArchiveFactory.OpenArchive(stream, Options(analysis.ArchiveEncoding, analysis.ForceArchiveEncoding));
            var files = archive.Entries.Select(entry => (entry, key: EntryPath(entry))).Where(f => f.key.Length > 0).ToArray();
            string destination = basePath;
            if (files.Any(f => !f.key.Contains('/'))) {
                string name = Path.GetFileNameWithoutExtension(path).Trim();
                if (name is "" or "." or "..") throw new InvalidDataException("Invalid voicebank folder name.");
                destination = Path.Combine(basePath, name);
            }
            var keys = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var (_, key) in files) {
                if (!keys.Add(key) || key.Contains('\uFFFD')) throw new InvalidDataException($"Invalid or duplicate archive path: {key}");
            }
            Directory.CreateDirectory(destination);
            var extraction = new ExtractionOptions { Overwrite = true };
            int count = 0;
            foreach (var (entry, key) in files) {
                var file = Path.Combine(destination, key);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                entry.WriteToFile(file, extraction);
                progress.Invoke(100.0 * ++count / files.Length, key);
            }
            foreach (var bank in analysis.Banks) {
                string dir = Path.Combine(destination, bank.Directory);
                string character = Path.Combine(dir, kCharTxt);
                if (!File.Exists(character)) File.WriteAllText(character, "\n");
                SaveSettings(Path.Combine(dir, kCharYaml), bank);
            }
        }

        // Preserve fields supplied by the singer, including extensions unknown to VoicebankConfig.
        private static void SaveSettings(string path, VoicebankAnalysis.Bank bank) {
            var yaml = new YamlStream();
            if (File.Exists(path)) {
                using var reader = File.OpenText(path);
                yaml.Load(reader);
            }
            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode map) {
                var config = new VoicebankConfig { SingerType = bank.SingerType, TextFileEncoding = bank.TextEncoding.WebName };
                using var output = File.Create(path);
                config.Save(output);
                return;
            }
            bool Set(string key, string value) {
                if (map.Children.TryGetValue(key, out var node) && node is YamlScalarNode scalar && scalar.Value == value) return false;
                map.Children[key] = new YamlScalarNode(value);
                return true;
            }
            bool changed = Set("singer_type", bank.SingerType);
            changed |= Set("text_file_encoding", bank.TextEncoding.WebName);
            if (changed) {
                using var writer = new StreamWriter(path, false, Encoding.UTF8);
                yaml.Save(writer, false);
            }
        }
    }
}
