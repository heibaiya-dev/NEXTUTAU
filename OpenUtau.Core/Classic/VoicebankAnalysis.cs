using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using UtfUnknown;
using static OpenUtau.Classic.VoicebankLoader;

namespace OpenUtau.Classic {
    public sealed class VoicebankAnalysis {
        internal record Bank(string Directory, string SingerType, Encoding TextEncoding);
        internal readonly List<Bank> Banks = new();
        internal readonly List<string> Examples = new();
        internal readonly List<string> Problems = new();
        internal readonly List<string> AudioExamples = new();
        internal readonly FileInfo Source;
        internal readonly bool ForceArchiveEncoding;

        internal VoicebankAnalysis(FileInfo source, Encoding archiveEncoding, bool forceArchiveEncoding) {
            Source = source;
            ArchiveEncoding = archiveEncoding;
            ForceArchiveEncoding = forceArchiveEncoding;
        }

        public Encoding ArchiveEncoding { get; }
        public Encoding TextEncoding => Banks[0].TextEncoding;
        public string SingerType => Banks[0].SingerType;
        public int BankCount => Banks.Count;
        public int OtoFiles { get; internal set; }
        public int ValidOtos { get; internal set; }
        public int InvalidOtos { get; internal set; }
        public int ReferencedAudio { get; internal set; }
        public int FoundAudio { get; internal set; }
        public bool NeedsOto => Banks.Any(b => b.SingerType == "utau");
        public bool CanInstall { get; internal set; } = true;
        public IReadOnlyList<string> Preview => Examples;
        public IReadOnlyList<string> Issues => Problems;
        public IReadOnlyList<string> AudioPaths => AudioExamples;
    }

    public partial class VoicebankInstaller {
        static VoicebankInstaller() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        public static Encoding[] SupportedEncodings => new[] { 65001, 932, 936, 950, 949, 54936, 1252, 10000 }
            .Select(Encoding.GetEncoding).ToArray();

        // UTF-8 flagged ZIP entries and Unicode RAR names are already unambiguous. Only guess
        // the encoding of legacy names. An explicit user selection can override a bad ZIP flag.
        private static ReaderOptions Options(Encoding encoding, bool force) => new() {
            ArchiveEncoding = force ? new ArchiveEncoding { Forced = encoding } : new ArchiveEncoding { Default = encoding },
        };

        private static string EntryPath(IArchiveEntry entry) {
            if (entry.IsEncrypted) {
                throw new MessageCustomizableException("Encrypted archive", "<translate:singersetup.encrypted>",
                    new NotSupportedException("Encrypted archive"), false);
            }
            string key = (entry.Key ?? "").Replace('\\', '/');
            if (key.StartsWith('/') || key.Contains(':') || key.Contains('\0') || key.Split('/').Contains("..") ||
                !string.IsNullOrEmpty(entry.LinkTarget)) {
                throw new InvalidDataException($"Invalid archive path: {key}");
            }
            key = string.Join('/', key.Split('/').Where(s => s.Length > 0 && s != "."));
            if (entry.IsDirectory || key.StartsWith("__MACOSX/") || key.Equals("install.txt", StringComparison.OrdinalIgnoreCase)) {
                return "";
            }
            string name = Path.GetFileName(key).ToLowerInvariant();
            return name is kCharTxt or kCharYaml or kOtoIni or kDsconfigYaml or kEnuconfigYaml
                ? key[..^name.Length] + name : key;
        }

        // Read metadata once, never decompress the audio to guess its file name. Entry order is
        // stable when the archive is reopened with another legacy filename encoding.
        private record Metadata(int Index, byte[] Bytes, Encoding? Declared);
        private record TextFile(string Path, byte[] Bytes, Encoding? Declared);

        public static VoicebankAnalysis Analyze(string path, Encoding? archiveEncoding = null,
                Encoding? textEncoding = null, string? singerType = null, CancellationToken cancellationToken = default) {
            cancellationToken.ThrowIfCancellationRequested();
            var source = new FileInfo(path);
            source.Refresh();
            using var names = new MemoryStream();
            var options = archiveEncoding == null ? new ReaderOptions {
                ArchiveEncoding = new ArchiveEncoding {
                    CustomDecoder = (bytes, start, count, type) => {
                        if (type == EncodingType.Default && count > 0 && names.Length < 65536 &&
                                bytes.AsSpan(start, count).ContainsAnyExceptInRange((byte)0, (byte)127)) {
                            names.Write(bytes, start, count);
                            names.WriteByte(10);
                        }
                        return Encoding.UTF8.GetString(bytes, start, count);
                    },
                },
            } : Options(archiveEncoding, true);
            var metadata = new List<Metadata>();
            string[] initialPaths;
            using (var stream = File.OpenRead(path))
            using (var archive = ArchiveFactory.OpenArchive(stream, options)) {
                var entries = archive.Entries.ToArray();
                initialPaths = entries.Select(EntryPath).ToArray();
                long remaining = 128L * 1024 * 1024;
                var block = new byte[16384];
                for (int i = 0; i < entries.Length; ++i) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(initialPaths[i]);
                    if (name is not (kCharTxt or kCharYaml or kOtoIni or "prefix.map")) continue;
                    using var input = entries[i].OpenEntryStream();
                    using var buffer = new MemoryStream();
                    int read;
                    while ((read = input.Read(block, 0, block.Length)) > 0) {
                        cancellationToken.ThrowIfCancellationRequested();
                        if ((remaining -= read) < 0) throw new InvalidDataException("Voicebank metadata exceeds 128 MiB.");
                        buffer.Write(block, 0, read);
                    }
                    var bytes = buffer.ToArray();
                    var declared = name == kOtoIni ? GetOtoDeclaredEncoding(new MemoryStream(bytes)) : null;
                    metadata.Add(new Metadata(i, bytes, declared));
                }
            }

            var preferred = archiveEncoding ?? Detect(names.ToArray()) ?? Encoding.UTF8;
            var candidates = new List<Encoding> { preferred };
            if (archiveEncoding == null && names.Length > 0 && preferred.CodePage != 65001) {
                candidates.AddRange(SupportedEncodings.Where(e => e.CodePage != 65001));
            }
            VoicebankAnalysis? best = null;
            foreach (var encoding in candidates.DistinctBy(e => e.CodePage)) {
                cancellationToken.ThrowIfCancellationRequested();
                var paths = initialPaths;
                if (archiveEncoding == null && encoding.CodePage != 65001) {
                    using var stream = File.OpenRead(path);
                    using var archive = ArchiveFactory.OpenArchive(stream, Options(encoding, false));
                    paths = archive.Entries.Select(EntryPath).ToArray();
                }
                var result = new VoicebankAnalysis(source, encoding, archiveEncoding != null);
                AnalyzeBanks(result, paths, metadata, textEncoding, singerType, cancellationToken);
                if (best == null || result.FoundAudio > best.FoundAudio) best = result;
                if (result.FoundAudio == result.ReferencedAudio) break;
            }
            return best!;
        }

        private static Encoding? Detect(byte[] sample) {
            if (sample.All(b => b < 128)) return null;
            if (sample.AsSpan().StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode;
            if (sample.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode;
            try {
                new UTF8Encoding(false, true).GetCharCount(sample);
                return Encoding.UTF8;
            } catch (DecoderFallbackException) { }
            var detected = CharsetDetector.DetectFromBytes(sample).Detected;
            int codePage = detected?.Encoding?.CodePage switch {
                54936 => 936, // UTF.Unknown reports GB18030 for GBK as well.
                51949 => 949,
                int cp when detected.Confidence >= 0.5f => cp,
                _ => 932,
            };
            var candidates = SupportedEncodings.Where(e => e.CodePage != 65001)
                .OrderByDescending(e => e.CodePage == codePage);
            foreach (var candidate in candidates) {
                try {
                    Encoding.GetEncoding(candidate.CodePage, EncoderFallback.ExceptionFallback,
                        DecoderFallback.ExceptionFallback).GetCharCount(sample);
                    return candidate;
                } catch (DecoderFallbackException) { }
            }
            return Encoding.GetEncoding(932);
        }

        private static string Folder(string key) => key[..(key.LastIndexOf('/') + 1)];

        private static bool IsAudio(string key) => Path.GetExtension(key).ToLowerInvariant() is
            ".wav" or ".wave" or ".flac" or ".ogg" or ".opus" or ".mp3" or ".aiff" or ".aif" or ".aifc" or ".m4a" or ".mp4";

        private static void AnalyzeBanks(VoicebankAnalysis result, string[] paths, List<Metadata> metadata,
                Encoding? textEncoding, string? singerType, CancellationToken token) {
            var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var roots = new HashSet<string>(files.Comparer);
            var models = new List<string>();
            foreach (var key in paths) {
                if (key.Length == 0) continue;
                files.Add(key.Normalize());
                var name = Path.GetFileName(key);
                if (name is kCharTxt or kCharYaml) roots.Add(Folder(key));
                if (name is kDsconfigYaml or kEnuconfigYaml) models.Add(Folder(key));
                if (result.AudioExamples.Count < 5 && IsAudio(key)) result.AudioExamples.Add(key);
            }
            // A DiffSinger bank can contain separate pitch, variance and acoustic model configs.
            // Only infer a singer from a model config when no parent already owns it.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string dir in models.OrderBy(r => r.Length)) {
                if (!roots.Any(r => dir.StartsWith(r, comparison))) {
                    roots.Add(dir);
                }
            }
            var texts = metadata.Select(m => new TextFile(paths[m.Index], m.Bytes, m.Declared)).ToArray();
            // Older banks sometimes contain only oto.ini and audio, with no directory entries.
            foreach (var oto in texts.Where(f => Path.GetFileName(f.Path) == kOtoIni)) {
                if (!roots.Any(r => oto.Path.StartsWith(r, comparison))) {
                    roots.Add(oto.Path[..(oto.Path.IndexOf('/') + 1)]);
                }
            }
            if (roots.Count == 0) throw new MessageCustomizableException("No voicebank files found.",
                "<translate:singersetup.nobank>", new InvalidDataException("No voicebank files found."), false);
            var ordered = roots.OrderByDescending(r => r.Length).ToArray();
            var groups = texts.ToLookup(f => ordered.FirstOrDefault(r => f.Path.StartsWith(r, comparison)));
            foreach (var root in roots) {
                token.ThrowIfCancellationRequested();
                var parts = groups[root].ToArray();
                var yaml = parts.FirstOrDefault(f => f.Path.Equals(root + kCharYaml, comparison));
                var config = yaml == null ? null : VoicebankConfig.Load(new MemoryStream(yaml.Bytes));
                string type = singerType ?? (SingerTypeUtils.SingerTypeFromName.ContainsKey(config?.SingerType ?? "")
                    ? config!.SingerType : files.Contains((root + kEnuconfigYaml).Normalize()) ? "enunu"
                    : files.Contains((root + kDsconfigYaml).Normalize()) ? "diffsinger" : "utau");
                var otos = parts.Where(f => Path.GetFileName(f.Path) == kOtoIni).ToArray();
                var character = parts.FirstOrDefault(f => f.Path.Equals(root + kCharTxt, comparison));
                var encoding = textEncoding ?? GuessTextEncoding(config, parts, otos, files, result.ArchiveEncoding, token);
                result.Banks.Add(new(root, type, encoding));
                if (result.Examples.Count < 24) result.Examples.Add($"{root}{kCharTxt}  ·  {type}  ·  {encoding.WebName}");
                if (character != null && result.Examples.Count < 24) {
                    using var reader = new StreamReader(new MemoryStream(character.Bytes), encoding);
                    for (int i = 0; i < 3 && reader.ReadLine() is string line; i++) result.Examples.Add(Excerpt(line));
                }
                var check = CheckOtos(otos, files, encoding, token, result);
                result.OtoFiles += otos.Length;
                result.FoundAudio += check.found;
                result.ReferencedAudio += check.total;
                if (type == "utau" && check.found == 0) result.CanInstall = false;
            }
        }

        private static Encoding GuessTextEncoding(VoicebankConfig? config, TextFile[] parts, TextFile[] otos,
                HashSet<string> files, Encoding archiveEncoding, CancellationToken token) {
            Encoding? declared = null;
            if (!string.IsNullOrWhiteSpace(config?.TextFileEncoding)) {
                try { declared = Encoding.GetEncoding(config.TextFileEncoding.Trim()); } catch (ArgumentException) { }
            }
            using var sample = new MemoryStream();
            foreach (var file in parts.Where(f => f.Declared == null && Path.GetFileName(f.Path) != kCharYaml)) {
                int count = Math.Min(file.Bytes.Length, 65536);
                if (count < file.Bytes.Length) count = Array.LastIndexOf(file.Bytes, (byte)'\n', count - 1) + 1;
                sample.Write(file.Bytes, 0, count);
                if (sample.Length >= 65536) break;
            }
            var detected = Detect(sample.ToArray());
            if (detected == null) return declared ?? otos.FirstOrDefault(f => f.Declared != null)?.Declared ?? Encoding.GetEncoding(932);
            var candidates = new[] { declared, detected, otos.FirstOrDefault(f => f.Declared != null)?.Declared,
                Encoding.GetEncoding(932), archiveEncoding }.OfType<Encoding>().Concat(SupportedEncodings);
            // Prefer the declared encoding unless a different decoding locates more samples.
            Encoding? best = null;
            int mostFound = -1;
            foreach (var encoding in candidates.DistinctBy(e => e.CodePage)) {
                var check = CheckOtos(otos, files, encoding, token, null);
                if (check.found > mostFound) (best, mostFound) = (encoding, check.found);
                if (check.found == check.total && check.invalid == 0) break;
            }
            return best!;
        }

        private static string Excerpt(string line) => line.Length > 200 ? line[..200] + "…" : line;

        private static (int found, int total, int invalid) CheckOtos(TextFile[] otos, HashSet<string> files,
                Encoding encoding, CancellationToken token, VoicebankAnalysis? report) {
            var references = new HashSet<string>(files.Comparer);
            int found = 0, invalid = 0;
            foreach (var file in otos) {
                token.ThrowIfCancellationRequested();
                using var reader = new StreamReader(new MemoryStream(file.Bytes), file.Declared ?? encoding);
                var trace = new FileTrace { file = file.Path, lineNumber = -1 };
                while (reader.ReadLine() is string raw) {
                    token.ThrowIfCancellationRequested();
                    trace.line = raw.Trim();
                    trace.lineNumber++;
                    int number = trace.lineNumber + 1;
                    if (trace.line.Length == 0 || trace.line.StartsWith("#Charset:", StringComparison.OrdinalIgnoreCase)) continue;
                    var oto = ParseOto(trace.line, trace);
                    if (!oto.IsValid || string.IsNullOrEmpty(oto.Wav) || trace.line.Contains('\uFFFD')) {
                        invalid++;
                        if (report != null && report.Problems.Count < 10) report.Problems.Add($"{file.Path}:{number}  {Excerpt(trace.line)}");
                        continue;
                    }
                    if (report != null) {
                        report.ValidOtos++;
                        if (report.Examples.Count < 24) report.Examples.Add(Excerpt($"{file.Path}  ·  {oto.Wav}  →  {oto.Alias}"));
                    }
                    var key = AudioPath(file.Path, oto.Wav);
                    if (!references.Add(key)) continue;
                    if (IsAudio(key) && files.Contains(key)) found++;
                    else if (report != null && report.Problems.Count < 10) report.Problems.Add(Excerpt($"{file.Path}:{number}  →  {oto.Wav}"));
                    if (report == null && references.Count >= 256) return (found, references.Count, invalid);
                }
            }
            if (report != null) report.InvalidOtos += invalid;
            return (found, references.Count, invalid);
        }

        private static string AudioPath(string otoPath, string wav) {
            var segments = Folder(otoPath).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (Path.IsPathRooted(wav) || wav.Contains(':')) return "\0" + wav;
            foreach (var segment in wav.Replace('\\', '/').Split('/')) {
                if (segment == "." || segment.Length == 0) continue;
                if (segment == "..") {
                    if (segments.Count == 0) return "\0" + wav;
                    segments.RemoveAt(segments.Count - 1);
                } else segments.Add(segment);
            }
            return string.Join('/', segments).Normalize();
        }
    }
}
