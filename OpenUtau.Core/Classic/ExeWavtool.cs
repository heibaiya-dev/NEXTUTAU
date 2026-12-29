using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using Serilog;
using System.Text.RegularExpressions;
using System;

namespace OpenUtau.Classic {
    class ExeWavtool : IWavtool {
        readonly string filePath;
        readonly string name;
        readonly string winePath;
        readonly bool useWine;
        private Encoding osEncoding;

        public ExeWavtool(string filePath, string basePath) {
            this.filePath = filePath;
            name = Path.GetRelativePath(basePath, filePath);
            osEncoding = OS.IsWindows() ? Encoding.GetEncoding(0) : Encoding.UTF8;
            winePath = Preferences.Default.WinePath;
            useWine = !string.IsNullOrEmpty(winePath);
        }

        public float[] Concatenate(List<ResamplerItem> resamplerItems, string tempPath, CancellationTokenSource cancellation) {
            var token = cancellation.Token;
            token.ThrowIfCancellationRequested();
            // WriteItem passes the original recording to the wavtool for direct phones.
            // Do not synthesize an unused (possibly silent) cache entry for them.
            ClassicRenderer.PrepareResamples(resamplerItems.Where(item => !item.phone.direct && item.resampler.NoWrapperScript), token);
            PrepareHelper();
            // A unique script lets independent phrases overlap without changing the batch
            // protocol or the ordering of calls that append to a given phrase's WAV.
            string batPath = Path.Combine(PathManager.Inst.CachePath, $"temp-{Guid.NewGuid():N}.bat");
            var pending = new List<(object Gate, string? Output)>();
            try {
                using (var stream = File.Open(batPath, FileMode.CreateNew)) {
                    using var writer = new StreamWriter(stream, OS.IsWindows() ? osEncoding : new UTF8Encoding(false));
                    WriteSetUp(writer, resamplerItems, tempPath);
                    for (int i = 0; i < resamplerItems.Count; i++) {
                        token.ThrowIfCancellationRequested();
                        WriteItem(writer, resamplerItems[i], i, resamplerItems.Count);
                    }
                    WriteTearDown(writer);
                }
                // temp_helper.bat checks for an existing resample before launching its
                // producer. Wait for in-flight writes and reserve misses in a fixed order
                // so overlapping batches cannot deadlock or race SharpWavtool readers.
                var requests = resamplerItems.Where(item => !item.phone.direct && !item.resampler.NoWrapperScript)
                    .DistinctBy(item => item.outputFile).OrderBy(item => item.outputFile, StringComparer.Ordinal);
                var sources = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var item in requests) {
                    var gate = Renderers.GetCacheLock(item.outputFile);
                    while (!Monitor.TryEnter(gate, 50)) token.ThrowIfCancellationRequested();
                    if (File.Exists(item.outputFile)) {
                        Monitor.Exit(gate);
                    } else {
                        pending.Add((gate, item.outputFile));
                        sources.Add(item.inputTemp);
                    }
                }
                // As in ClassicRenderer.ResampleToFile, reserve shared sidecars only
                // after all outputs. No further work is queued while holding these locks.
                foreach (string path in sources) {
                    var gate = Renderers.GetCacheLock(path);
                    while (!Monitor.TryEnter(gate, 50)) token.ThrowIfCancellationRequested();
                    pending.Add((gate, null));
                }
                token.ThrowIfCancellationRequested();
                if (useWine) {
                    WineRunner.Run(winePath, batPath, "", Log.Logger, workDir: PathManager.Inst.CachePath, timeoutMs: 5 * 60 * 1000);
                } else {
                    ProcessRunner.Run(batPath, "", Log.Logger, workDir: PathManager.Inst.CachePath, timeoutMs: 5 * 60 * 1000);
                }
                foreach (var entry in pending) {
                    if (entry.Output != null && !File.Exists(entry.Output)) {
                        throw new ResamplerFailedException($"Batch resampler did not produce {entry.Output}.");
                    }
                }
            } finally {
                for (int i = pending.Count - 1; i >= 0; i--) Monitor.Exit(pending[i].Gate);
                try {
                    File.Delete(batPath);
                } catch (Exception e) {
                    Log.Warning(e, "Failed to remove wavtool script {Path}", batPath);
                }
            }
            using var wavStream = Core.Format.Wave.OpenFile(tempPath);
            return Core.Format.Wave.GetMonoSamples(wavStream);
        }

        void PrepareHelper() {
            string tempHelper = Path.Join(PathManager.Inst.CachePath, "temp_helper.bat");
            lock (Renderers.GetCacheLock(tempHelper)) {
                if (!File.Exists(tempHelper)) {
                    using (var stream = File.Open(tempHelper, FileMode.Create)) {
                        //BOM also causes problems when running .bat files through wine
                        UTF8Encoding noBomEncoding = new UTF8Encoding(false);
                        using (var writer = new StreamWriter(stream, OS.IsWindows() ? osEncoding : noBomEncoding)) {
                            WriteHelper(writer);
                        }
                    }
                }
            }
        }

        void WriteHelper(StreamWriter writer) {
            // writes temp_helper.bat
            writer.WriteLine("@if exist %temp% goto A");
            writer.WriteLine("@\"%resamp%\" %1 %temp% %2 %vel% %flag% %5 %6 %7 %8 %params%");
            writer.WriteLine(":A");
            writer.WriteLine("@\"%tool%\" \"%output%\" %temp% %stp% %3 %env%");
        }

        void WriteSetUp(StreamWriter writer, List<ResamplerItem> resamplerItems, string tempPath) {
            string globalFlags = "";

            writer.WriteLine("@rem project=");
            writer.WriteLine("@set loadmodule=");
            writer.WriteLine($"@set tempo={resamplerItems[0].tempo}");
            writer.WriteLine($"@set samples={44100}");
            writer.WriteLine($"@set oto={ConvertIfNeeded(PathManager.Inst.CachePath)}");
            writer.WriteLine($"@set tool={ConvertIfNeeded(filePath)}");
            string tempFile = Path.GetRelativePath(PathManager.Inst.CachePath, tempPath);
            writer.WriteLine($"@set output={ConvertIfNeeded(tempFile)}");
            writer.WriteLine("@set helper=temp_helper.bat");
            writer.WriteLine($"@set cachedir={ConvertIfNeeded(PathManager.Inst.CachePath)}");
            writer.WriteLine($"@set flag=\"{globalFlags}\"");
            writer.WriteLine("@set env=0 5 35 0 100 100 0");
            writer.WriteLine("@set stp=0");
            writer.WriteLine("");
            writer.WriteLine("@del \"%output%\" 2>nul");
            writer.WriteLine("@mkdir \"%cachedir%\" 2>nul");
            writer.WriteLine("");
        }

        void WriteItem(StreamWriter writer, ResamplerItem item, int index, int total) {
            writer.WriteLine($"@set resamp={ConvertIfNeeded(item.resampler.FilePath)}");
            writer.WriteLine($"@set params={item.volume} {item.modulation} !{item.tempo:G999} {Base64.Base64EncodeInt12(item.pitches)}");
            // fixed the commandline vulnerabilities that also exists in og utau
            writer.WriteLine($"@set flag=\"{EscapeFlags(item.GetFlagsString())}\"");
            writer.WriteLine($"@set env={item.GetWavtoolEnvelope()}");
            writer.WriteLine($"@set stp={item.skipOver}");
            writer.WriteLine($"@set vel={item.velocity}");
            string relOutputFile = Path.GetRelativePath(PathManager.Inst.CachePath, item.outputFile);
            writer.WriteLine($"@set temp=\"%cachedir%\\{ConvertIfNeeded(relOutputFile)}\"");
            string toneName = MusicMath.GetToneName(item.tone);
            string dur = $"{item.phone.duration:G999}@{item.phone.adjustedTempo:G999}{(item.durCorrection >= 0 ? "+" : "")}{item.durCorrection}";
            string relInputTemp = Path.GetRelativePath(PathManager.Inst.CachePath, item.inputTemp);
            writer.WriteLine($"@echo {MakeProgressBar(index + 1, total)}");
            if(item.phone.direct){
                writer.WriteLine($"@\"%tool%\" \"%output%\" \"%oto%\\{ConvertIfNeeded(relInputTemp)}\" {item.offset} {item.phone.durationMs:F1} %env%");
            } else {
                writer.WriteLine($"@call %helper% \"%oto%\\{ConvertIfNeeded(relInputTemp)}\" {toneName} {dur} {item.preutter} {item.offset} {item.durRequired} {item.consonant} {item.cutoff} {index}");
            }
        }

        string MakeProgressBar(int index, int total) {
            const int kWidth = 40;
            int fill = index * kWidth / total;
            return $"{new string('#', fill)}{new string('-', kWidth - fill)}({index}/{total})";
        }

        private static string EscapeFlags(string flag) {
            // Remove special characters
            flag = Regex.Replace(flag, @"[&/\\|<>\""'!:#\n\t].", "");

            // Remove specific file extensions (case-insensitive)
            string[] extensions = {
                ".exe", ".py", ".app", ".bat", ".cmd", ".sh", ".vbs", ".js", ".wsf", ".msi", ".com", ".pif",
                ".scr", ".hta", ".cpl", ".jar", ".ps1", ".psm1", ".msh", ".msh1", ".msh2", ".mshxml", ".msh1xml", ".msh2xml"
            };
            foreach (var ext in extensions) {
                if (flag.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) {
                    flag = flag.Substring(0, flag.Length - ext.Length);
                }
            }
            // Remove "https://" case-insensitively
            if (flag.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) {
                flag = flag.Substring(8);
            }
            else if (flag.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) {
                flag = flag.Substring(7);
            }
            return flag;
        }

        void WriteTearDown(StreamWriter writer) {
            writer.WriteLine("@if not exist \"%output%.whd\" goto E");
            writer.WriteLine("@if not exist \"%output%.dat\" goto E");
            writer.WriteLine("copy /Y \"%output%.whd\" /B + \"%output%.dat\" /B \"%output%\"");
            writer.WriteLine("del \"%output%.whd\"");
            writer.WriteLine("del \"%output%.dat\"");
            writer.WriteLine(":E");
        }

        string ConvertIfNeeded(string path) {
            if (!OS.IsWindows()) return ConvertToWindowsPath(path);
            else return path;
        } 

        string ConvertToWindowsPath (string linuxPath) {
            List<char> path = new List<char>(linuxPath.ToCharArray());
            bool absolutePath = false;
            if (path[0] == '/') absolutePath = true;
            for (int i = path.Count - 1; i > 0; i--) {
                if (path[i] == ' ' && path[i-1] == '\\') {
                    path.RemoveAt(i-1);
                    i--;
                }
            }
            for (int i = 0; i < path.Count; i++) {
                if (path[i] == '/') path[i] = '\\';
            }
            string windowsPath = new string(path.ToArray());
            if (absolutePath) windowsPath = "Z:" + windowsPath;
            return windowsPath;
        }

        public void CheckPermissions() { }

        public override string ToString() => name;
    }
}
