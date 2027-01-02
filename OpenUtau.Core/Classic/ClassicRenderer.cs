using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Classic {
    public class ClassicRenderer : IRenderer {
        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Ustx.DYN,
            Ustx.PITD,
            Ustx.CLR,
            Ustx.CLRY,
            Ustx.XSY,
            Ustx.ENG,
            Ustx.VEL,
            Ustx.VOL,
            Ustx.ATK,
            Ustx.DEC,
            Ustx.MOD,
            Ustx.MODP,
            Ustx.ALT,
            Ustx.DIR,
            Ustx.SHFT,
            Ustx.GENC,
            Ustx.TENC,
            Ustx.BREC,
            Ustx.VOIC,
            Ustx.GRWC,
        };

        public USingerType SingerType => USingerType.Classic;

        public bool SupportsRenderPitch => false;
        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return descriptor.isFlag
                || !string.IsNullOrEmpty(descriptor.flag)
                || supportedExp.Contains(descriptor.abbr);
        }

        public RenderResult Layout(RenderPhrase phrase) {
            return new RenderResult() {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents = null) {
            if (phrase.wavtool == SharpWavtool.nameConvergence || phrase.wavtool == SharpWavtool.nameSimple) {
                return RenderInternal(phrase, progress, trackNo, cancellation, isPreRender);
            } else {
                return RenderExternal(phrase, progress, trackNo, cancellation, isPreRender);
            }
        }

        static List<ResamplerItem> CreateItems(RenderPhrase phrase, CancellationToken token) {
            var items = new List<ResamplerItem>(phrase.phones.Length);
            foreach (var phone in phrase.phones) {
                token.ThrowIfCancellationRequested();
                items.Add(new ResamplerItem(phrase, phone));
            }
            return items;
        }

        public Task<RenderResult> RenderInternal(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender) {
            var token = cancellation.Token;
            return Task.Run(() => {
                var items = CreateItems(phrase, token);
                var result = Layout(phrase);
                // Both internal selections historically use phase compensation here.
                result.samples = RenderSharp(new SharpWavtool(true), items, token, item =>
                    progress.Complete(1, $"Track {trackNo + 1}: {item.resampler} \"{item.phone.phoneme}\""));
                token.ThrowIfCancellationRequested();
                Renderers.ApplyDynamics(phrase, result);
                return result;
            }, token);
        }

        sealed class StagedSource {
            public readonly ResamplerItem Item;
            public volatile bool Used;

            public StagedSource(ResamplerItem item) {
                VoicebankFiles.Inst.CopySourceTemp(item.inputFile, item.inputTemp, item.resampler);
                Item = item;
            }
        }

        static float[] RenderSharp(SharpWavtool wavtool, List<ResamplerItem> items, CancellationToken token,
                Action<ResamplerItem>? completed = null) {
            // A recording can supply many distinct pitch/length requests. Freeze the map
            // before launching workers and only copy files on actual external misses.
            var staged = new Dictionary<(string Source, string Temp, IResampler Tool), Lazy<StagedSource>>();
            foreach (var item in items) {
                if (item.resampler is WorldlineResampler or HifisamplerResampler) continue;
                var key = (item.inputFile, item.inputTemp, item.resampler);
                if (!staged.ContainsKey(key)) staged.Add(key, new Lazy<StagedSource>(() => new StagedSource(item)));
            }
            StagedSource Stage(ResamplerItem item) => staged[(item.inputFile, item.inputTemp, item.resampler)].Value;

            float[] Load(ResamplerItem item) {
                bool builtIn = item.resampler is WorldlineResampler or HifisamplerResampler;
                if (item.phone.direct) {
                    if (!builtIn && !File.Exists(item.outputFile)) Stage(item).Used = true;
                    return SharpWavtool.ReadSamples(item);
                }
                lock (Renderers.GetCacheLock(item.outputFile)) {
                    token.ThrowIfCancellationRequested();
                    if (!File.Exists(item.outputFile)) {
                        if (builtIn) {
                            var samples = item.resampler is WorldlineResampler worldline
                                ? worldline.DoResampler(item, Log.Logger, token)
                                : item.resampler.DoResampler(item, Log.Logger);
                            token.ThrowIfCancellationRequested();
                            // Feed exactly the PCM16 values a cache hit would decode, not the
                            // higher-precision synth output. The cache is fully written first.
                            try {
                                Wave.WriteMono16WavAndReadBack(item.outputFile, samples);
                            } catch {
                                RemovePartial(item.outputFile);
                                throw;
                            }
                            return samples;
                        }
                        var source = Stage(item);
                        token.ThrowIfCancellationRequested();
                        ResampleToFile(item, token);
                        source.Used = true;
                    }
                    return SharpWavtool.ReadSamples(item);
                }
            }

            bool success = false;
            try {
                var samples = wavtool.Concatenate(items, token, Load, completed);
                success = true;
                return samples;
            } finally {
                // RenderWork has drained all the processes. Preserve completed sidecars
                // on cancellation, but do not hide a synthesis error with a cleanup error.
                foreach (var source in staged.Values) {
                    if (!source.IsValueCreated || !source.Value.Used) continue;
                    var item = source.Value.Item;
                    try {
                        VoicebankFiles.Inst.CopyBackMetaFiles(item.inputFile, item.inputTemp, item.resampler);
                    } catch (Exception e) when (!success) {
                        Log.Warning(e, "Failed to copy back metadata for {Source}", item.inputFile);
                    }
                }
            }
        }

        static void RemovePartial(string path) {
            try {
                File.Delete(path);
            } catch (Exception e) {
                Log.Warning(e, "Failed to remove incomplete audio cache {Path}", path);
            }
        }

        static void ResampleToFile(ResamplerItem item, CancellationToken token) {
            try {
                if (item.resampler is ExeResampler external) {
                    // Different pitch requests can still write the same .frq/analysis
                    // sidecar. Always acquire the output first, then the staged source.
                    var gate = Renderers.GetCacheLock(item.inputTemp);
                    while (!Monitor.TryEnter(gate, 50)) token.ThrowIfCancellationRequested();
                    try {
                        token.ThrowIfCancellationRequested();
                        external.DoResamplerReturnsFile(item, Log.Logger, token);
                    } finally {
                        Monitor.Exit(gate);
                    }
                } else if (item.resampler is WorldlineResampler worldline) {
                    worldline.DoResamplerReturnsFile(item, Log.Logger, token);
                } else {
                    item.resampler.DoResamplerReturnsFile(item, Log.Logger);
                }
            } catch {
                RemovePartial(item.outputFile);
                throw;
            }
            if (!File.Exists(item.outputFile)) {
                item.phrase.timeAxis.TickPosToBarBeat(item.phrase.position + item.phone.position, out int bar, out int beat, out int tick);
                throw new InvalidDataException($"{item.resampler} failed to resample \"{item.phone.phoneme}\" at {bar}:{beat}.{tick:000}");
            }
        }

        // External wavtools append in phoneme order, but their independent resampler calls
        // need not run serially. Leave wrapper-script invocations to the script unchanged.
        internal static void PrepareResamples(IEnumerable<ResamplerItem> items, CancellationToken token) {
            var unique = items.DistinctBy(item => item.outputFile).ToArray();
            RenderWork.For(unique.Length, token, i => {
                var item = unique[i];
                lock (Renderers.GetCacheLock(item.outputFile)) {
                    token.ThrowIfCancellationRequested();
                    if (!File.Exists(item.outputFile)) ResampleToFile(item, token);
                }
            }, isExternal: i => unique[i].resampler is ExeResampler);
        }

        public Task<RenderResult> RenderExternal(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender) {
            var token = cancellation.Token;
            return Task.Run(() => {
                string progressInfo = $"Track {trackNo + 1} : {phrase.wavtool} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";
                progress.Complete(0, progressInfo);
                var wavPath = Path.Join(PathManager.Inst.CachePath, $"cat-{phrase.DryHash:x16}.wav");
                phrase.AddCacheFile(wavPath);
                var result = Layout(phrase);
                // This lock belongs to the outer phrase, never to a RenderWork worker. A
                // simultaneous edit of DYN/XSY must not open a partially written dry file.
                lock (Renderers.GetCacheLock(wavPath)) {
                    token.ThrowIfCancellationRequested();
                    if (File.Exists(wavPath)) {
                        try {
                            using var waveStream = Wave.OpenFile(wavPath);
                            result.samples = Wave.GetMonoSamples(waveStream);
                        } catch (Exception e) {
                            Log.Error(e, $"Failed to render: failed to open {wavPath}");
                        }
                    }
                    if (result.samples == null) {
                        var items = CreateItems(phrase, token);
                        var wavtool = ToolsManager.Inst.GetWavtool(phrase.wavtool);
                        if (wavtool is SharpWavtool sharp) {
                            result.samples = RenderSharp(sharp, items, token);
                        } else {
                            var sources = items.DistinctBy(item => (item.inputFile, item.inputTemp, item.resampler)).ToArray();
                            RenderWork.For(sources.Length, token, i => {
                                var item = sources[i];
                                VoicebankFiles.Inst.CopySourceTemp(item.inputFile, item.inputTemp, item.resampler);
                            });
                            try {
                                result.samples = wavtool.Concatenate(items, wavPath, cancellation);
                            } catch {
                                // Unix wavtools append one phone at a time. Neither a partial
                                // WAV nor the split header/data pair may seed the next render.
                                RemovePartial(wavPath);
                                RemovePartial(wavPath + ".whd");
                                RemovePartial(wavPath + ".dat");
                                throw;
                            }
                            foreach (var item in sources) {
                                VoicebankFiles.Inst.CopyBackMetaFiles(item.inputFile, item.inputTemp, item.resampler);
                            }
                        }
                    }
                }
                token.ThrowIfCancellationRequested();
                progress.Complete(phrase.phones.Length, progressInfo);
                Renderers.ApplyDynamics(phrase, result);
                return result;
            }, token);
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return null;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var manifest= renderSettings.Resampler.Manifest;
            if (manifest == null) {
                return new UExpressionDescriptor[] { };
            }
            return manifest.expressions.Values.ToArray();
        }

        public override string ToString() => Renderers.CLASSIC;
    }
}
