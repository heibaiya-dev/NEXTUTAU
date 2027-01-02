using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Classic {
    public class WorldlineRenderer : IRenderer {

        readonly int version;
        readonly int hopSize;
        readonly double frameMs;
        static readonly ConcurrentDictionary<string, TaskCompletionSource> rendering = new();
        // WORLD materializes two full double spectra (three for R1.1) before
        // the native synthesis lock. Don't queue several such buffers in memory.
        static readonly SemaphoreSlim largePhrase = new(1, 1);

        internal bool NeedsLargePhraseSlot(double lengthMs) =>
            Math.Ceiling(lengthMs / frameMs) * 1025 * sizeof(double) * (version == 11 ? 3 : 2) >= 256L << 20;

        /// <param name="version">
        /// 10 (Worldline-R): WORLD synthesis, 10 ms frames. 11 (Worldline-R1.1): hnsep
        /// features, WORLD's periodic half and continuous noise, 5 ms frames. 20
        /// (Worldline-R2): WORLD features into the vocoder package, at its hop of 512.
        /// </param>
        public WorldlineRenderer(int version) {
            hopSize = version switch {
                10 => 441,
                11 => 220,
                20 => 512,
                _ => throw new ArgumentException($"Unsupported WorldlineRenderer version: {version}"),
            };
            this.version = version;
            frameMs = hopSize * 1000.0 / 44100.0;
        }

        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Ustx.DYN,
            Ustx.PITD,
            Ustx.CLR,
            Ustx.CLRY,
            Ustx.XSY,
            Ustx.SHFT,
            Ustx.VEL,
            Ustx.VOL,
            Ustx.MOD,
            Ustx.MODP,
            Ustx.ALT,
            Ustx.GENC,
            Ustx.BREC,
            Ustx.TENC,
            Ustx.VOIC,
            Ustx.DIR,
        };

        public USingerType SingerType => USingerType.Classic;

        public bool SupportsRenderPitch => false;

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return supportedExp.Contains(descriptor.abbr);
        }

        public RenderResult Layout(RenderPhrase phrase) {
            return new RenderResult() {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents = null) {
            var token = cancellation.Token;
            return Task.Run(async () => {
                var result = Layout(phrase);
                var wavPath = Path.Join(PathManager.Inst.CachePath, $"wdl-f32-v{version}-{phrase.DryHash:x16}.wav");
                phrase.AddCacheFile(wavPath);
                string progressInfo = $"Track {trackNo + 1}: {this} {string.Join(" ", phrase.phones.Select(p => p.phoneme))}";
                progress.Complete(0, progressInfo);

                // Only one writer per dry phrase. A cancelled producer wakes other renders
                // to retry with their own token. Never share a buffer modified by dynamics.
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                while (!rendering.TryAdd(wavPath, done)) {
                    token.ThrowIfCancellationRequested();
                    if (rendering.TryGetValue(wavPath, out var other)) {
                        await other.Task.WaitAsync(token).ConfigureAwait(false);
                    }
                }
                try {
                    token.ThrowIfCancellationRequested();
                    var cacheLock = Renderers.GetCacheLock(wavPath);
                    lock (cacheLock) {
                        if (File.Exists(wavPath)) result.samples = Wave.ReadMonoWav(wavPath);
                    }
                    if (result.samples == null) {
                        string? melPath = version == 20
                            ? await ModelAssets.EnsureAsync(ModelCatalog.Mel, null, token).ConfigureAwait(false)
                            : null;
                        bool large = NeedsLargePhraseSlot(result.estimatedLengthMs);
                        if (large) await largePhrase.WaitAsync(token).ConfigureAwait(false);
                        try {
                            result.samples = Synthesize(phrase, result.estimatedLengthMs, melPath, token);
                        } finally {
                            if (large) largePhrase.Release();
                        }
                        token.ThrowIfCancellationRequested();
                        // Preserve peaks above unity until each render applies its own dynamics.
                        try {
                            lock (cacheLock) Wave.WriteMonoFloatWav(wavPath, result.samples);
                        } catch (Exception e) {
                            Serilog.Log.Error(e, $"Failed to write cache file: {wavPath}");
                        }
                    }
                } finally {
                    rendering.TryRemove(wavPath, out _);
                    done.SetResult();
                }
                token.ThrowIfCancellationRequested();
                progress.Complete(phrase.phones.Length, progressInfo);
                Renderers.ApplyDynamics(phrase, result);
                return result;
            }, token);
        }

        float[] Synthesize(RenderPhrase phrase, double estimatedLengthMs, string? melPath, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var synth = new Worldline.PhraseSynthV2(44100, hopSize, 2048, useHnsep: version == 11);
            var items = new List<ResamplerItem>(phrase.phones.Length);
            double startMs = phrase.positionMs - phrase.leadingMs;
            foreach (var phone in phrase.phones) {
                token.ThrowIfCancellationRequested();
                var item = new ResamplerItem(phrase, phone, timingOnly: true);
                items.Add(item);
                double posMs = phone.positionMs - phone.leadingMs - startMs;
                double lengthMs = phone.envelope[4].X - phone.envelope[0].X;
                double fadeInMs = phone.envelope[1].X - phone.envelope[0].X;
                double fadeOutMs = phone.envelope[4].X - phone.envelope[3].X;
                synth.AddRequest(item, posMs, item.skipOver, lengthMs, fadeInMs, fadeOutMs);
            }
            // Know before analysis whether R1.1 needs the LF-model tension fit.
            var indices = FrameIndices(phrase, (int)Math.Ceiling(estimatedLengthMs / frameMs));
            synth.SetCurves(
                SampleCurve(indices, phrase.pitches, 0, x => MusicMath.ToneToFreq(x * 0.01)),
                SampleCurve(indices, phrase.gender, 0.5, x => 0.5 + 0.005 * x),
                SampleCurve(indices, phrase.tension, 0.5, x => 0.5 + 0.005 * x),
                SampleCurve(indices, phrase.breathiness, 0.5, x => 0.5 + 0.005 * x),
                SampleCurve(indices, phrase.voicing, 1.0, x => 0.01 * x));
            try {
                synth.AnalyzeRequests(token);
            } catch (SynthRequestError e) {
                string phoneme = e.Item?.phone.phoneme ?? string.Empty;
                if (e is CutOffExceedDurationError) {
                    throw new MessageCustomizableException(
                        $"Failed to render\n Oto error: cutoff exceeds audio duration \n{phoneme}",
                        $"<translate:errors.failed.synth.cutoffexceedduration>\n{phoneme}", e);
                }
                if (e is CutOffBeforeOffsetError) {
                    throw new MessageCustomizableException(
                        $"Failed to render\n Oto error: cutoff before offset \n{phoneme}",
                        $"<translate:errors.failed.synth.cutoffbeforeoffset>\n{phoneme}", e);
                }
                throw;
            }
            float[] samples = version switch {
                11 => synth.SynthContinuousNoise(phrase.DryHash, token),
                10 => synth.Synth(token),
                _ => SynthesizeR2(synth, melPath!, token),
            };
            for (int i = 0; i < items.Count; ++i) {
                var item = items[i];
                if (!item.phone.direct) continue;
                token.ThrowIfCancellationRequested();
                int start = (int)((item.phone.positionMs - item.phone.leadingMs - startMs) / 1000 * 44100);
                var source = synth.DirectSamples(i);
                int offset = (int)(item.offset / 1000 * 44100);
                int cutoff = (int)(item.cutoff / 1000 * 44100);
                int length = cutoff >= 0 ? source.Length - offset - cutoff : -cutoff;
                offset = Math.Clamp(offset, 0, source.Length);
                length = Math.Min(length, Math.Min(source.Length - offset, samples.Length - start));
                int skip = Math.Max(0, -start);
                if (length <= skip) continue;
                var direct = source.Slice(offset, length).ToArray();
                item.ApplyEnvelope(direct);
                direct.AsSpan(skip).CopyTo(samples.AsSpan(start + skip));
            }
            return samples;
        }

        static float[] SynthesizeR2(Worldline.PhraseSynthV2 synth, string melPath, CancellationToken token) {
            var (f0, sp, ap) = synth.SynthFeatureArrays(token);
            int frames = f0.Length;
            if (frames == 0) return [];
            const int left = 4;
            int padded = checked((frames + 12 + 15) / 16 * 16);
            int bins = sp.Length / frames;
            // Convert straight into the padded float tensors; f0/sp pads are zero, ap pads one.
            var pitch = new DenseTensor<float>(new[] { 1, padded });
            var spectrum = new DenseTensor<float>(new[] { 1, padded, bins });
            var noise = new DenseTensor<float>(new[] { 1, padded, bins });
            Worldline.CopyToFloat(f0, pitch.Buffer.Span[left..]);
            Worldline.CopyToFloat(sp, spectrum.Buffer.Span[(left * bins)..]);
            noise.Buffer.Span[..(left * bins)].Fill(1);
            Worldline.CopyToFloat(ap, noise.Buffer.Span[(left * bins)..]);
            noise.Buffer.Span[((left + frames) * bins)..].Fill(1);
            var inputs = new List<NamedOnnxValue> {
                NamedOnnxValue.CreateFromTensor("f0", pitch),
                NamedOnnxValue.CreateFromTensor("sp_env", spectrum),
                NamedOnnxValue.CreateFromTensor("ap", noise),
            };
            var samples = R2Models.Run(melPath, inputs, pitch, left * 512, frames * 512, token);
            int ease = Math.Min(samples.Length, 512);
            for (int i = 0; i < ease; ++i) {
                samples[i] = (float)(samples[i] * ((double)i / ease));
            }
            for (int i = 0; i < ease; ++i) {
                int index = samples.Length - ease + i;
                samples[index] = (float)(samples[index] * ((double)(ease - i) / ease));
            }
            return samples;
        }

        // One pair of sessions shared by all R2 tracks. Creation, Run, output lifetimes
        // and disposal are serialized on the accelerator gate; no awaits under it.
        static class R2Models {
            const int IdleMs = 120_000;
            static readonly Timer idleTimer = new(Expire, null, Timeout.Infinite, Timeout.Infinite);
            static long lastUse;
            static readonly Model mel = new(OnnxRunnerChoice.CPU);
            static readonly Model vocoder = new(OnnxRunnerChoice.Default);

            sealed class Model(OnnxRunnerChoice choice) {
                InferenceSession? session;
                (string Path, long Length, long Ticks, string Runner, int Device, bool Cpu) key;

                public InferenceSession Get(string path) {
                    var file = new FileInfo(path);
                    bool cpuOnly = choice == OnnxRunnerChoice.CPU;
                    var current = (file.FullName, file.Length, file.LastWriteTimeUtc.Ticks,
                        cpuOnly ? "CPU" : Preferences.Default.OnnxRunner, cpuOnly ? 0 : Preferences.Default.OnnxGpu,
                        cpuOnly || Onnx.IsCpuRunner());
                    if (session != null && current == key) return session;
                    Clear();
                    key = current;
                    return session = Onnx.getInferenceSession(file.FullName, choice);
                }

                public void Clear() {
                    var old = session;
                    session = null;
                    old?.Dispose();
                }
            }

            static void Expire(object? state) {
                lock (Onnx.DmlLock) {
                    long remaining = IdleMs - (Environment.TickCount64 - lastUse);
                    if (remaining > 0) {
                        idleTimer.Change((int)remaining, Timeout.Infinite);
                        return;
                    }
                    try {
                        try { vocoder.Clear(); } finally { mel.Clear(); }
                    } catch (Exception e) {
                        Serilog.Log.Warning(e, "Failed to release idle Worldline-R2 sessions");
                    }
                }
            }

            public static float[] Run(string melPath, List<NamedOnnxValue> inputs, DenseTensor<float> pitch,
                    int skip, int count, CancellationToken token) {
                token.ThrowIfCancellationRequested();
                const string package = Hifisampler.HifiVocoder.PackageId;
                string directory = PackageManager.Inst.GetInstalledPath(package) ?? throw new MissingPackageException(package);
                string configPath = Path.Combine(directory, "vocoder.yaml");
                if (!File.Exists(configPath)) throw new MissingPackageException(package);
                var config = Yaml.DefaultDeserializer.Deserialize<DsVocoderConfig>(File.ReadAllText(configPath));
                string path = Path.Combine(directory, config.model);
                while (!Monitor.TryEnter(Onnx.DmlLock, 50)) token.ThrowIfCancellationRequested();
                try {
                    token.ThrowIfCancellationRequested();
                    using var results = DiffSingerInference.RunModel(mel.Get(melPath), inputs, token);
                    token.ThrowIfCancellationRequested();
                    var vocoderInputs = new List<NamedOnnxValue> {
                        NamedOnnxValue.CreateFromTensor("mel", results.First(r => r.Name == "mel").AsTensor<float>()),
                        NamedOnnxValue.CreateFromTensor("f0", pitch),
                    };
                    using var audio = DiffSingerInference.RunModel(vocoder.Get(path), vocoderInputs, token);
                    token.ThrowIfCancellationRequested();
                    var output = audio.First().AsTensor<float>();
                    return output is DenseTensor<float> dense && !dense.IsReversedStride && dense.Length >= skip + count
                        ? dense.Buffer.Slice(skip, count).ToArray()
                        : output.Skip(skip).Take(count).ToArray();
                } finally {
                    lastUse = Environment.TickCount64;
                    Monitor.Exit(Onnx.DmlLock);
                    idleTimer.Change(IdleMs, Timeout.Infinite);
                }
            }
        }

        /// <summary>同一乐句的五条曲线共用毫秒到采样点的映射。</summary>
        private int[] FrameIndices(RenderPhrase phrase, int length) {
            var ticks = phrase.FrameTicks(phrase.positionMs - phrase.leadingMs, frameMs, length);
            int start = phrase.position - phrase.leading;
            var indices = new int[length];
            for (int i = 0; i < length; i++) {
                indices[i] = Math.Max(0, (ticks[i] - start) / 5);
            }
            return indices;
        }

        private static double[] SampleCurve(int[] indices, float[]? curve, double defaultValue, Func<double, double> convert) {
            var result = new double[indices.Length];
            if (curve == null) {
                Array.Fill(result, defaultValue);
                return result;
            }
            for (int i = 0; i < indices.Length; i++) {
                int index = indices[i];
                if (index < curve.Length) {
                    result[i] = convert(curve[index]);
                }
            }
            return result;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return null;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            return new UExpressionDescriptor[] { };
        }

        // The Worldline-R variants render the same expressions, so share Worldline-R's graphs.
        public string ExpressionGraphSlot => Renderers.WORLDLINE_R;

        public override string ToString() => version switch {
            11 => Renderers.WORLDLINE_R11,
            20 => Renderers.WORLDLINE_R2,
            _ => Renderers.WORLDLINE_R,
        };
    }
}
