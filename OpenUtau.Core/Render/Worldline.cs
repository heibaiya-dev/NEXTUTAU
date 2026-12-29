using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using NumSharp;
using OpenUtau.Classic;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Format;
using Serilog;

namespace OpenUtau.Core.Render {
    public class SynthRequestError : Exception {
        /// <summary>The request that failed, when raised by <see cref="Worldline.PhraseSynthV2"/>.</summary>
        public ResamplerItem? Item { get; internal set; }
    }

    public class CutOffExceedDurationError : SynthRequestError { }

    public class CutOffBeforeOffsetError : SynthRequestError { }

    public static class Worldline {
        // The caller owns every output buffer. Keep the prebuilt worldline ABI.
        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern int F0FrameCount(int length, int fs, double framePeriod, int method);

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern int F0(
            float[] samples, int length, int fs, double framePeriod, int method, double[] f0);

        /// <summary>
        /// A source's f0 on cfg's frames: its .frq file when there is one (averaged onto the
        /// frames, voiced frames only), otherwise analyzed.
        /// </summary>
        public static double[] SourceF0(string sourceFile, float[] samples, AnalysisConfig cfg) =>
            SourceF0(sourceFile, samples, cfg, out _);

        static double[] SourceF0(string sourceFile, float[] samples, AnalysisConfig cfg, out bool loadedFrq) {
            var frq = new Frq();
            loadedFrq = frq.Load(sourceFile);
            if (!loadedFrq) {
                return F0(samples, cfg.fs, cfg.frame_ms, 2);
            }
            // The -1 native method only zeroes a buffer of exactly this size.
            var f0Src = new double[F0FrameCount(samples.Length, cfg.fs, cfg.frame_ms, -1)];
            double ratio = (double)cfg.hop_size / frq.hopSize;
            for (int i = 0; i < f0Src.Length; ++i) {
                int index0 = Math.Min(frq.f0.Length - 1, (int)Math.Floor(i * ratio));
                int index1 = Math.Min(frq.f0.Length - 1, (int)Math.Ceiling((i + 1) * ratio));
                double sumF0 = 0.0;
                int count = 0;
                for (int j = index0; j <= index1; ++j) {
                    if (frq.f0[j] > cfg.f0_floor) {
                        sumF0 += frq.f0[j];
                        count += 1;
                    }
                }
                if (count > 0) {
                    f0Src[i] = sumF0 / count;
                }
            }
            return f0Src;
        }

        /// <summary>Fit Rd on the original harmonic frames, before stretching, and smooth over 20 ms.</summary>
        static double[] RdTrack(double[] sp, double[] f0, AnalysisConfig cfg) {
            int frames = f0.Length;
            int spSize = cfg.fft_size / 2 + 1;
            double binHz = (double)cfg.fs / cfg.fft_size;
            var rd = new double[frames];
            var voiced = new bool[frames];
            double[] amplitudes = [];
            for (int i = 0; i < frames; ++i) {
                if (f0[i] <= cfg.f0_floor) {
                    continue;
                }
                int n = (int)Math.Min(GlottalRd.MaxFitHz / f0[i], (spSize - 2) * binHz / f0[i]);
                if (n < 2) {
                    continue;
                }
                if (amplitudes.Length < n) amplitudes = new double[n];
                for (int k = 0; k < n; ++k) {
                    double bin = (k + 1) * f0[i] / binHz;
                    int b = (int)bin;
                    double t = bin - b;
                    double power = sp[i * spSize + b] * (1 - t) + sp[i * spSize + b + 1] * t;
                    amplitudes[k] = Math.Sqrt(Math.Max(power, 0));
                }
                rd[i] = GlottalRd.Fit(amplitudes.AsSpan(0, n), f0[i]);
                voiced[i] = true;
            }
            return GlottalRd.Smooth(rd, voiced, Math.Max(1, (int)Math.Round(20 / cfg.frame_ms)));
        }

        public static double[] F0(float[] samples, int fs, double framePeriod, int method) {
            try {
                double[] buffer = new double[F0FrameCount(samples.Length, fs, framePeriod, method)];
                int size = F0(samples, samples.Length, fs, framePeriod, method, buffer);
                if (size == buffer.Length) {
                    return buffer;
                }
                var data = new double[size];
                Array.Copy(buffer, data, size);
                return data;
            } catch (Exception e) {
                Log.Error(e, "Failed to calculate f0.");
                return null;
            }
        }

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern void DecodeMgc(
            int f0Length, double[] mgc, int mgcSize,
            int fftSize, int fs, [Out] double[,] spectrogram);

        public static double[,] DecodeMgc(int f0Length, double[] mgc, int fftSize, int fs) {
            try {
                int mgcSize = mgc.Length / f0Length;
                var output = new double[f0Length, fftSize / 2 + 1];
                DecodeMgc(f0Length, mgc, mgcSize, fftSize, fs, output);
                return output;
            } catch (Exception e) {
                Log.Error(e, "Failed to decode.");
                return null;
            }
        }

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern void DecodeBap(
            int f0Length, double[] bap,
            int fftSize, int fs, [Out] double[,] aperiodicity);

        public static double[,] DecodeBap(int f0Length, double[] bap, int fftSize, int fs) {
            try {
                var output = new double[f0Length, fftSize / 2 + 1];
                DecodeBap(f0Length, bap, fftSize, fs, output);
                return output;
            } catch (Exception e) {
                Log.Error(e, "Failed to decode.");
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AnalysisConfig {
            public int fs;
            public int hop_size;
            public int fft_size;
            public float f0_floor;
            public double frame_ms;
        };

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern void InitAnalysisConfig(ref AnalysisConfig config,
            int fs, int hop_size, int fft_size);

        public static AnalysisConfig InitAnalysisConfig(int fs, int hop_size, int fft_size) {
            AnalysisConfig config = new AnalysisConfig();
            InitAnalysisConfig(ref config, fs, hop_size, fft_size);
            return config;
        }

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern unsafe void WorldAnalysisF0In(
            ref AnalysisConfig config, float[] samples, int num_samples,
            double[] f0_in, int num_frames, double* sp_env_out, double* ap_out);
        public static unsafe void WorldAnalysisF0In(ref AnalysisConfig config, float[] samples,
            double[] f0In, out NDArray spEnv, out NDArray ap) {
            int numFrames = f0In.Length;
            int spSize = config.fft_size / 2 + 1;
            spEnv = np.ndarray(new Shape(numFrames, spSize), typeof(double));
            ap = np.ndarray(new Shape(numFrames, spSize), typeof(double));
            WorldAnalysisF0In(ref config, samples, samples.Length, f0In, numFrames,
                spEnv.Data<double>().Address, ap.Data<double>().Address);
        }

        // The shipped WORLD synthesis calls randn_reseed() without a per-call state.
        // Share this gate across Vogen, Enunu, the resampler and both WORLD backends.
        // Do not hold it during analysis, curve preparation, mixing or ONNX inference.
        static readonly SemaphoreSlim synthesisGate = new(1, 1);

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern int WorldSynthesisSampleCount(int f0Length, double framePeriod, int fs);

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern int WorldSynthesis(
            double[] f0, int f0Length,
            double[,] mgcOrSp, bool isMgc, int mgcSize,
            double[,] bapOrAp, bool isBap, int fftSize,
            double framePeriod, int fs, double[] y,
            double[] gender, double[] tension,
            double[] breathiness, double[] voicing);

        public static double[] WorldSynthesis(
            double[] f0,
            double[,] mgcOrSp, bool isMgc, int mgcSize,
            double[,] bapOrAp, bool isBap, int fftSize,
            double framePeriod, int fs,
            double[] gender, double[] tension,
            double[] breathiness, double[] voicing) =>
            WorldSynthesis(f0, mgcOrSp, isMgc, mgcSize, bapOrAp, isBap, fftSize,
                framePeriod, fs, gender, tension, breathiness, voicing, CancellationToken.None);

        internal static double[] WorldSynthesis(
            double[] f0,
            double[,] mgcOrSp, bool isMgc, int mgcSize,
            double[,] bapOrAp, bool isBap, int fftSize,
            double framePeriod, int fs,
            double[] gender, double[] tension,
            double[] breathiness, double[] voicing, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var data = new double[WorldSynthesisSampleCount(f0.Length, framePeriod, fs)];
            synthesisGate.Wait(token);
            try {
                WorldSynthesis(f0, f0.Length, mgcOrSp, isMgc, mgcSize, bapOrAp, isBap, fftSize,
                    framePeriod, fs, data, gender, tension, breathiness, voicing);
            } finally {
                synthesisGate.Release();
            }
            token.ThrowIfCancellationRequested();
            return data;
        }

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern int WorldSynthesis(
            double[] f0, int f0Length,
            double[] mgcOrSp, bool isMgc, int mgcSize,
            double[] bapOrAp, bool isBap, int fftSize,
            double framePeriod, int fs, double[] y,
            double[] gender, double[] tension,
            double[] breathiness, double[] voicing);

        public static double[] WorldSynthesis(
            double[] f0,
            double[] mgcOrSp, bool isMgc, int mgcSize,
            double[] bapOrAp, bool isBap, int fftSize,
            double framePeriod, int fs,
            double[] gender, double[] tension,
            double[] breathiness, double[] voicing) =>
            WorldSynthesis(f0, mgcOrSp, isMgc, mgcSize, bapOrAp, isBap, fftSize,
                framePeriod, fs, gender, tension, breathiness, voicing, CancellationToken.None);

        internal static double[] WorldSynthesis(
            double[] f0,
            double[] mgcOrSp, bool isMgc, int mgcSize,
            double[] bapOrAp, bool isBap, int fftSize,
            double framePeriod, int fs,
            double[] gender, double[] tension,
            double[] breathiness, double[] voicing, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var data = new double[WorldSynthesisSampleCount(f0.Length, framePeriod, fs)];
            synthesisGate.Wait(token);
            try {
                WorldSynthesis(f0, f0.Length, mgcOrSp, isMgc, mgcSize, bapOrAp, isBap, fftSize,
                    framePeriod, fs, data, gender, tension, breathiness, voicing);
            } finally {
                synthesisGate.Release();
            }
            token.ThrowIfCancellationRequested();
            return data;
        }

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern unsafe void HnAnalysisF0In(
            ref AnalysisConfig config, float[] samples, float[] harmonic, int num_samples,
            double[] f0_in, int num_frames, double* sp_env_out, double* sp_harmonic_out, double* ap_out);

        /// <summary>
        /// Worldline-R1.1 analysis from a harmonic/noise separation: the envelopes of
        /// samples and of its harmonic part, and the noise/total power ratio as ap.
        /// </summary>
        public static unsafe void HnAnalysisF0In(ref AnalysisConfig config, float[] samples, float[] harmonic,
            double[] f0In, out NDArray spEnv, out NDArray spEnvHarmonic, out NDArray ap) {
            if (harmonic.Length != samples.Length) {
                throw new ArgumentException("harmonic and samples differ in length");
            }
            int numFrames = f0In.Length;
            int spSize = config.fft_size / 2 + 1;
            spEnv = np.ndarray(new Shape(numFrames, spSize), typeof(double));
            spEnvHarmonic = np.ndarray(new Shape(numFrames, spSize), typeof(double));
            ap = np.ndarray(new Shape(numFrames, spSize), typeof(double));
            HnAnalysisF0In(ref config, samples, harmonic, samples.Length, f0In, numFrames,
                spEnv.Data<double>().Address, spEnvHarmonic.Data<double>().Address, ap.Data<double>().Address);
        }

        [DllImport("worldline", CallingConvention = CallingConvention.Cdecl)]
        static extern int WorldSynthesisContinuousNoise(
            double[] f0, int f0Length, double[] sp, double[] harmonicSp, double[] ap, double[] stretch,
            int fftSize, int hopSize, int fs, ulong seed, double[] y,
            double[] gender, double[] tension, double[] breathiness, double[] voicing);

        /// <summary>
        /// Worldline-R1.1 synthesis: WORLD's periodic half plus continuous noise (see
        /// worldline.h). Features are frames x (fftSize/2+1), row-major.
        /// </summary>
        public static double[] WorldSynthesisContinuousNoise(
            double[] f0, double[] sp, double[] harmonicSp, double[] ap, double[] stretch,
            int fftSize, int hopSize, int fs, ulong seed,
            double[] gender, double[] tension, double[] breathiness, double[] voicing) =>
            WorldSynthesisContinuousNoise(f0, sp, harmonicSp, ap, stretch, fftSize, hopSize, fs, seed,
                gender, tension, breathiness, voicing, CancellationToken.None);

        internal static double[] WorldSynthesisContinuousNoise(
            double[] f0, double[] sp, double[] harmonicSp, double[] ap, double[] stretch,
            int fftSize, int hopSize, int fs, ulong seed,
            double[] gender, double[] tension, double[] breathiness, double[] voicing,
            CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var data = new double[WorldSynthesisSampleCount(f0.Length, hopSize * 1000.0 / fs, fs)];
            synthesisGate.Wait(token);
            try {
                WorldSynthesisContinuousNoise(f0, f0.Length, sp, harmonicSp, ap, stretch,
                    fftSize, hopSize, fs, seed, data, gender, tension, breathiness, voicing);
            } finally {
                synthesisGate.Release();
            }
            token.ThrowIfCancellationRequested();
            return data;
        }

        const int ResamplerPadding = 2;
        // world::kFloorF0StoneMask, the voiced threshold of the resampler auto gain.
        internal const double ResamplerVoicedF0 = 40.0;

        /// <summary>
        /// The resampler auto gain, (0.5 / peak)^(P / 100): the peak is the output's blended with
        /// the whole source file's by voiced ratio, so a mostly unvoiced note (a consonant, a
        /// breath) takes the file's peak instead of being overamplified.
        /// </summary>
        internal static double ResamplerAutoGain(double outMax, double wavMax, double voicedRatio, int peakComp) {
            double weight = 1.0 / (1.0 + Math.Exp(5.0 - 10.0 * voicedRatio));
            double max = outMax * weight + wavMax * (1.0 - weight);
            return max == 0 ? 1.0 : Math.Pow(0.5 / max, peakComp * 0.01);
        }

        /// <summary>
        /// Worldline resampler: renders one note to exactly item.durRequired ms,
        /// leaving envelopes and overlaps to the wavtool.
        /// </summary>
        public static float[] Resample(ResamplerItem item) => Resample(item, CancellationToken.None);

        public static float[] Resample(ResamplerItem item, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var config = InitAnalysisConfig(44100, 441, 2048);
            var segment = new SynthSegment(config, item, forResampler: true, null, token);
            token.ThrowIfCancellationRequested();
            int spSize = config.fft_size / 2 + 1;
            double frameMs = config.frame_ms;
            int fs = config.fs;

            // Stretch straight into the padded buffers. Native gender shifting can then
            // modify sp without ever touching a cached analysis.
            int total = segment.length + 2 * ResamplerPadding;
            var f0 = new double[total];
            var sp = new double[checked(total * spSize)];
            var ap = new double[sp.Length];
            for (int i = 0; i < total; ++i) {
                if ((i & 63) == 0) token.ThrowIfCancellationRequested();
                int src = Math.Clamp(i - ResamplerPadding, 0, segment.length - 1);
                var frame = segment.FrameAt(src);
                f0[i] = frame.Interpolate(segment.window.f0);
                frame.Mix(segment.window.sp, sp.AsSpan(i * spSize, spSize), 0, 1);
                frame.Mix(segment.window.ap, ap.AsSpan(i * spSize, spSize), 0, 1);
            }

            // Output starts after the padding plus the sub-frame part of the offset,
            // as in the native resampler.
            double startMs = ResamplerPadding * frameMs + segment.offsetFracMs;

            // Pitch bend: one value in cents per 5 ticks, from the output start.
            // Unvoiced frames keep their analyzed f0.
            double stepMs = 60000.0 / item.tempo / 480.0 * 5;
            for (int i = 0; i < total; ++i) {
                if (f0[i] <= config.f0_floor) {
                    continue;
                }
                double pitch = 0;
                if (item.pitches.Length > 0) {
                    double pos = Math.Clamp((i * frameMs - startMs) / stepMs, 0, item.pitches.Length - 1);
                    int index = (int)Math.Floor(pos);
                    double t = pos - index;
                    pitch = index + 1 < item.pitches.Length
                        ? item.pitches[index] * (1 - t) + item.pitches[index + 1] * t
                        : item.pitches[index];
                }
                f0[i] = MusicMath.ToneToFreq(item.tone + pitch * 0.01);
            }

            // The flags plus the curves (on the pitch bend's grid), each relative to its default.
            int flagG = GetFlag(item, "g", 0);
            int flagMt = GetFlag(item, "Mt", 0);
            int flagMb = GetFlag(item, "Mb", 0);
            int flagMv = GetFlag(item, "Mv", 100);
            double[] Curve(float[]? curve, double defaultValue, Func<double, double> convert) {
                var values = new double[total];
                if (curve == null || curve.Length == 0) {
                    Array.Fill(values, convert(defaultValue));
                    return values;
                }
                for (int i = 0; i < total; ++i) {
                    double pos = Math.Clamp((i * frameMs - startMs) / stepMs, 0, curve.Length - 1);
                    int index = (int)Math.Floor(pos);
                    double t = pos - index;
                    double v = index + 1 < curve.Length ? curve[index] * (1 - t) + curve[index + 1] * t : curve[index];
                    values[i] = convert(v);
                }
                return values;
            }

            double[] samples = WorldSynthesis(
                f0, sp, false, spSize, ap, false, config.fft_size, frameMs, fs,
                Curve(item.gender, 0, x => 0.5 + 0.005 * Math.Clamp(flagG + x, -100, 100)),
                Curve(item.tension, 0, x => 0.5 + 0.005 * Math.Clamp(flagMt + x, -100, 100)),
                Curve(item.breathiness, 0, x => 0.5 + 0.005 * Math.Clamp(flagMb + x, -100, 100)),
                Curve(item.voicing, 100, x => 0.01 * Math.Clamp(flagMv + x - 100, 0, 100)), token);

            int startSample = Math.Min(samples.Length, (int)(startMs * fs / 1000));
            int lengthSamples = Math.Min(samples.Length - startSample, (int)(item.durRequired * fs / 1000));
            var output = ToFloat(samples.AsSpan(startSample, lengthSamples));
            double voicedRatio = f0.Count(f => f > ResamplerVoicedF0) / (double)f0.Length;
            double outMax = Peak(output);
            double gain = (item.phone.direct ? 0 : item.volume) * 0.01;
            double autoGain = ResamplerAutoGain(outMax, segment.wavMax, voicedRatio, GetFlag(item, "P", 86));
            if (autoGain * gain != 1) {
                for (int i = 0; i < output.Length; ++i) {
                    output[i] = (float)(output[i] * autoGain * gain);
                }
            }
            token.ThrowIfCancellationRequested();
            return output;
        }

        static int GetFlag(ResamplerItem item, string name, int defaultValue) {
            var flag = item.flags.FirstOrDefault(f => f.Item1 == name);
            return flag != null && flag.Item2.HasValue ? flag.Item2.Value : defaultValue;
        }

        static float Peak(ReadOnlySpan<float> samples) {
            float peak = 0;
            foreach (var s in samples) {
                float value = Math.Abs(s);
                if (value > peak) peak = value;
            }
            return peak;
        }

        internal static void CopyToFloat(ReadOnlySpan<double> source, Span<float> output) {
            int i = 0;
            if (Vector.IsHardwareAccelerated) {
                for (; i <= source.Length - Vector<float>.Count; i += Vector<float>.Count) {
                    Vector.Narrow(new Vector<double>(source[i..]),
                        new Vector<double>(source[(i + Vector<double>.Count)..])).CopyTo(output[i..]);
                }
            }
            for (; i < source.Length; ++i) output[i] = (float)source[i];
        }

        static float[] ToFloat(ReadOnlySpan<double> source) {
            var samples = new float[source.Length];
            CopyToFloat(source, samples);
            return samples;
        }

        // Only immutable inputs and pre-stretch analyses are cached. A pitch, length,
        // velocity or curve edit therefore reuses expensive analysis, never mixed audio.
        readonly record struct Stamp(long Length, long Ticks) {
            public static Stamp Read(string path) {
                var file = new FileInfo(path);
                return file.Exists ? new Stamp(file.Length, file.LastWriteTimeUtc.Ticks) : new Stamp(-1, 0);
            }
        }

        readonly record struct SourceKey(string Path, Stamp Wave, Stamp Frq, bool UseHnsep,
            int Fs, int HopSize, int FftSize);
        readonly record struct WindowKey(SourceKey Source, Stamp Harmonic, int Start, int End, int? Volume, int PeakComp);

        // Coalesce cold misses, without retaining failed/cancelled factories or locking
        // unrelated DSP under the LRU lock. Each caller can abandon its own wait.
        sealed class AnalysisCache<TKey, T>(long budget, Func<T, long> sizeOf, Func<T, bool>? canCache = null)
                where TKey : notnull where T : class {
            readonly Dictionary<TKey, LinkedListNode<(TKey Key, T Value)>> entries = new();
            readonly LinkedList<(TKey Key, T Value)> order = new();
            readonly SemaphoreSlim[] gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
            long bytes;

            T? Find(TKey key) {
                lock (entries) {
                    if (!entries.TryGetValue(key, out var node)) return null;
                    order.Remove(node);
                    order.AddLast(node);
                    return node.Value.Value;
                }
            }

            public T Get(TKey key, CancellationToken token, Func<T> load) {
                token.ThrowIfCancellationRequested();
                var cached = Find(key);
                if (cached != null) return cached;
                var gate = gates[(int)((uint)key.GetHashCode() % (uint)gates.Length)];
                gate.Wait(token);
                try {
                    cached = Find(key);
                    if (cached != null) return cached;
                    var value = load();
                    token.ThrowIfCancellationRequested();
                    if (canCache != null && !canCache(value)) return value;
                    long size = sizeOf(value);
                    if (size <= budget) {
                        lock (entries) {
                            entries.Add(key, order.AddLast((key, value)));
                            bytes += size;
                            while (bytes > budget || entries.Count > 512) {
                                var oldest = order.First!.Value;
                                entries.Remove(oldest.Key);
                                order.RemoveFirst();
                                bytes -= sizeOf(oldest.Value);
                            }
                        }
                    }
                    return value;
                } finally {
                    gate.Release();
                }
            }
        }

        static readonly AnalysisCache<SourceKey, SourceData> sources = new(32L << 20, s => s.Bytes, s => s.Cacheable);
        static readonly AnalysisCache<WindowKey, SpectralWindow> windows = new(128L << 20, w =>
            (w.sp.LongLength + w.ap.LongLength + (w.harmonic?.LongLength ?? 0) + 2 * w.f0.LongLength) * sizeof(double));

        sealed class SourceData {
            public readonly float[] samples;
            public readonly double[] f0;
            public readonly float peak;
            public readonly long Bytes;
            public readonly bool Cacheable;
            readonly SemaphoreSlim? separationGate;
            Stamp harmonicStamp;
            float[]? harmonic;

            public SourceData(SourceKey key, AnalysisConfig cfg, CancellationToken token) {
                using (var stream = Wave.OpenFile(key.Path)) {
                    samples = Wave.GetMonoSamples(stream);
                }
                if (samples.Length == 0) throw new Exception($"Empty samples in {key.Path}.");
                token.ThrowIfCancellationRequested();
                f0 = SourceF0(key.Path, samples, cfg, out bool loadedFrq)
                    ?? throw new Exception($"Failed to analyze the f0 of {key.Path}.");
                token.ThrowIfCancellationRequested();
                // If an existing FRQ was temporarily unreadable, use pYIN only for this
                // request. Neither its pitch nor its spectra belong under that FRQ stamp.
                Cacheable = loadedFrq == (key.Frq.Length >= 0);
                peak = Peak(samples);
                if (key.UseHnsep) separationGate = new SemaphoreSlim(1, 1);
                // Reserve the whole harmonic channel before admission so the entry's size stays fixed.
                Bytes = samples.LongLength * sizeof(float) * (key.UseHnsep ? 2 : 1) + f0.LongLength * sizeof(double);
            }

            public (float[]? Samples, Stamp Stamp) Harmonic(string path, Hnsep? hnsep, CancellationToken token) {
                if (hnsep == null) return default;
                if (hnsep.SampleRate != 44100) {
                    throw new NotSupportedException($"hnsep model sample rate {hnsep.SampleRate} Hz, expected 44100 Hz.");
                }
                string sidecar = HnsepCache.PathOf(path);
                separationGate!.Wait(token);
                try {
                    if (harmonic == null || Stamp.Read(sidecar) != harmonicStamp) {
                        harmonic = HnsepCache.Harmonic(path, samples, input => {
                            token.ThrowIfCancellationRequested();
                            return hnsep.Harmonic(input);
                        });
                        // The first separation can itself create or replace the sidecar.
                        harmonicStamp = Stamp.Read(sidecar);
                    }
                    return (harmonic, harmonicStamp);
                } finally {
                    separationGate.Release();
                }
            }
        }

        sealed class SpectralWindow {
            public readonly double[] f0;
            public readonly double[] sp;
            public readonly double[] ap;
            public readonly double[]? harmonic;
            public readonly Lazy<double[]>? rd;

            public unsafe SpectralWindow(AnalysisConfig cfg, SourceData source, float[]? sourceHarmonic,
                    WindowKey key, CancellationToken token) {
                f0 = source.f0[key.Start..key.End];
                int start = checked(key.Start * cfg.hop_size);
                int length = checked(f0.Length * cfg.hop_size);
                int count = Math.Min(source.samples.Length - start, length);
                // Keep the same two-frame margins and zero padding, including the samples
                // used by the gain calculation. Never apply gain to the shared PCM.
                var samples = new float[length];
                Array.Copy(source.samples, start, samples, 0, count);
                float[]? h = null;
                if (sourceHarmonic != null) {
                    h = new float[length];
                    Array.Copy(sourceHarmonic, start, h, 0, count);
                }
                if (key.Volume is int volume) {
                    double voicedRatio = f0.Count(f => f > cfg.f0_floor) / (double)f0.Length;
                    double weight = 1.0 / (1.0 + Math.Exp(5.0 - 10.0 * voicedRatio));
                    float max = Peak(samples) * (float)weight + source.peak * (1.0f - (float)weight);
                    float autoGain = (max < 1e-3f) ? 1.0f : (float)Math.Pow(0.5 / max, key.PeakComp * 0.01);
                    float gain = volume * 0.01f * autoGain;
                    if (gain != 1) {
                        for (int i = 0; i < length; ++i) samples[i] *= gain;
                        if (h != null) {
                            for (int i = 0; i < length; ++i) h[i] *= gain;
                        }
                    }
                }
                token.ThrowIfCancellationRequested();
                int size = checked(f0.Length * (cfg.fft_size / 2 + 1));
                sp = new double[size];
                ap = new double[size];
                fixed (double* spPtr = sp, apPtr = ap) {
                    if (h == null) {
                        WorldAnalysisF0In(ref cfg, samples, length, f0, f0.Length, spPtr, apPtr);
                    } else {
                        harmonic = new double[size];
                        fixed (double* hPtr = harmonic) {
                            HnAnalysisF0In(ref cfg, samples, h, length, f0, f0.Length, spPtr, hPtr, apPtr);
                        }
                        // The neutral tension path does not need the per-frame LF grid fit.
                        rd = new Lazy<double[]>(() => RdTrack(harmonic, f0, cfg));
                    }
                }
            }
        }

        readonly record struct SourceFrame(int Index, double Fraction, double Stretch) {
            public double Interpolate(double[] values) => Fraction == 0 ? values[Index]
                : values[Index] * (1 - Fraction) + values[Index + 1] * Fraction;

            // Interpolate and mix the whole row in one pass. Keep the order of both
            // linear combinations: spectra add power; ap crossfades, including frame 0.
            public void Mix(double[] source, Span<double> dst, double oldWeight, double newWeight) {
                int offset = Index * dst.Length;
                var left = source.AsSpan(offset, dst.Length);
                if (Fraction == 0 && oldWeight == 0 && newWeight == 1) {
                    left.CopyTo(dst);
                    return;
                }
                var right = Fraction == 0 ? left : source.AsSpan(offset + dst.Length, dst.Length);
                int i = 0;
                if (Vector.IsHardwareAccelerated) {
                    var a = new Vector<double>(1 - Fraction);
                    var b = new Vector<double>(Fraction);
                    var wa = new Vector<double>(oldWeight);
                    var wb = new Vector<double>(newWeight);
                    for (; i <= dst.Length - Vector<double>.Count; i += Vector<double>.Count) {
                        var lerp = new Vector<double>(left[i..]) * a + new Vector<double>(right[i..]) * b;
                        (new Vector<double>(dst[i..]) * wa + lerp * wb).CopyTo(dst[i..]);
                    }
                }
                for (; i < dst.Length; ++i) {
                    double lerp = left[i] * (1 - Fraction) + right[i] * Fraction;
                    dst[i] = dst[i] * oldWeight + lerp * newWeight;
                }
            }
        }

        sealed class SynthSegment {
            public readonly SpectralWindow window;
            public readonly float wavMax;
            public readonly float[]? direct;
            public readonly double offsetFracMs;
            public readonly int length;
            readonly double frameMs, consonantMs, dstConsonantMs, consonantSpeed, vowelSpeed;
            readonly int startFrame;
            public readonly int skipFrames, p0, p1, p3, p4;

            // A negative skip leaves leading frames without analysis, as in the wavtool.
            public int FirstFrame => Math.Max(p0, p0 - skipFrames);
            public int EndFrame => Math.Min(p4, p0 - skipFrames + length);

            public SynthSegment(AnalysisConfig cfg, ResamplerItem item,
                double posMs, double skipMs, double lengthMs, double fadeInMs, double fadeOutMs,
                Hnsep? hnsep, CancellationToken token) : this(cfg, item, forResampler: false, hnsep, token) {
                skipFrames = (int)Math.Round(skipMs / frameMs);
                p0 = Math.Max(0, (int)Math.Round(posMs / frameMs));
                p1 = Math.Max(p0 + 1, (int)Math.Round((posMs + fadeInMs) / frameMs));
                p4 = (int)Math.Round((posMs + lengthMs) / frameMs);
                p3 = Math.Min(p4 - 1, (int)Math.Round((posMs + lengthMs - fadeOutMs) / frameMs));
            }

            public SynthSegment(AnalysisConfig cfg, ResamplerItem item, bool forResampler, Hnsep? hnsep, CancellationToken token) {
                string path = Path.GetFullPath(item.inputFile);
                var key = new SourceKey(path, Stamp.Read(path), Stamp.Read(VoicebankFiles.GetFrqFile(path)),
                    hnsep != null, cfg.fs, cfg.hop_size, cfg.fft_size);
                var source = sources.Get(key, token, () => new SourceData(key, cfg, token));
                wavMax = source.peak;
                if (!forResampler && item.phone.direct) direct = source.samples;
                frameMs = cfg.frame_ms;
                int srcStart = Math.Max(0, (int)(item.offset / frameMs));
                offsetFracMs = Math.Max(0, item.offset - srcStart * frameMs);
                double wavMs = source.samples.Length / 44100.0 * 1000.0;
                double endMs = item.cutoff < 0 ? -item.cutoff + item.offset : wavMs - item.cutoff;
                if (forResampler && endMs > wavMs + 0.1) throw new CutOffExceedDurationError();
                int srcEnd = Math.Min(source.f0.Length, (int)Math.Ceiling(endMs / frameMs));
                if (srcEnd <= srcStart) throw new CutOffBeforeOffsetError();

                var (harmonic, stamp) = source.Harmonic(path, hnsep, token);
                var trim = new WindowKey(key, stamp, Math.Max(0, srcStart - 2), Math.Min(source.f0.Length, srcEnd + 2),
                    forResampler ? null : item.volume, forResampler ? 0 : GetFlag(item, "P", 86));
                SpectralWindow Analyze() => new SpectralWindow(cfg, source, harmonic, trim, token);
                window = source.Cacheable ? windows.Get(trim, token, Analyze) : Analyze();
                startFrame = srcStart - trim.Start;
                length = (int)Math.Ceiling(item.durRequired / frameMs);
                double srcLengthMs = (srcEnd - srcStart) * frameMs - offsetFracMs;
                consonantSpeed = Math.Pow(0.5, 1.0 - item.velocity / 100.0);
                consonantMs = item.consonant;
                dstConsonantMs = consonantMs / consonantSpeed;
                double dstVowelMs = length * frameMs - dstConsonantMs;
                vowelSpeed = dstVowelMs > 0 ? Math.Clamp((srcLengthMs - consonantMs) / dstVowelMs, 0.01, 1.0) : 1.0;
            }

            public SourceFrame FrameAt(int i) {
                double dstMs = i * frameMs;
                bool consonant = dstMs < dstConsonantMs;
                double srcMs = consonant ? dstMs * consonantSpeed : consonantMs + (dstMs - dstConsonantMs) * vowelSpeed;
                double pos = Math.Clamp((srcMs + offsetFracMs) / frameMs + startFrame, 0, window.f0.Length - 1.0);
                int index = (int)pos;
                return new SourceFrame(index, pos - index, 1.0 / (consonant ? consonantSpeed : vowelSpeed));
            }
        }

        public class PhraseSynthV2 {
            readonly AnalysisConfig config;
            readonly List<SynthSegment> segments = new();
            readonly List<(ResamplerItem item, Func<CancellationToken, SynthSegment> analyze)> pendingRequests = new();

            double[]? f0Curve;
            double[]? genderCurve;
            double[]? tensionCurve;
            double[]? breathinessCurve;
            double[]? voicingCurve;

            readonly Hnsep? hnsep;

            public PhraseSynthV2(int fs, int hopSize, int fftSize, bool useHnsep = false) {
                config = InitAnalysisConfig(fs, hopSize, fftSize);
                hnsep = useHnsep ? Hnsep.Instance : null;
            }

            /// <summary>Queues a request; the analysis runs in <see cref="AnalyzeRequests"/>.</summary>
            public void AddRequest(ResamplerItem item,
                double posMs, double skipMs, double lengthMs,
                double fadeInMs, double fadeOutMs) {
                pendingRequests.Add((item, token => new SynthSegment(config, item,
                    posMs, skipMs, lengthMs, fadeInMs, fadeOutMs, hnsep, token)));
            }

            bool NeedsRd => hnsep != null && tensionCurve != null &&
                tensionCurve.Any(t => Math.Abs((t - 0.5) * 200) >= 1e-9);

            /// <summary>Analyze under the shared render budget. Report the earliest failing request.</summary>
            public void AnalyzeRequests(CancellationToken cancellationToken = default) {
                cancellationToken.ThrowIfCancellationRequested();
                if (pendingRequests.Count == 0) return;
                var results = new SynthSegment[pendingRequests.Count];
                bool needsRd = NeedsRd;
                int firstFailure = results.Length;
                Exception? error = null;
                RenderWork.For(results.Length, cancellationToken, i => {
                    if (i > Volatile.Read(ref firstFailure)) return;
                    try {
                        var segment = pendingRequests[i].analyze(cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (needsRd) _ = segment.window.rd!.Value;
                        results[i] = segment;
                    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                        throw;
                    } catch (Exception e) {
                        lock (results) {
                            if (i >= firstFailure) return;
                            if (e is SynthRequestError sre) sre.Item = pendingRequests[i].item;
                            error = e;
                            Volatile.Write(ref firstFailure, i);
                        }
                    }
                });
                cancellationToken.ThrowIfCancellationRequested();
                if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
                segments.AddRange(results);
                pendingRequests.Clear();
            }

            public void SetCurves(
                double[] f0, double[] gender,
                double[] tension, double[] breathiness,
                double[] voicing) {
                f0Curve = f0;
                genderCurve = gender;
                tensionCurve = tension;
                breathinessCurve = breathiness;
                voicingCurve = voicing;
            }

            internal ReadOnlySpan<float> DirectSamples(int index) => segments[index].direct;

            // Keep the public NumSharp API for callers outside the renderer. The hot
            // paths consume contiguous managed arrays and never materialize NDArray rows.
            public (int, NDArray, NDArray, NDArray) SynthFeatures() {
                static unsafe NDArray Copy(double[] src, Shape shape) {
                    var dst = np.ndarray(shape, typeof(double));
                    src.AsSpan().CopyTo(new Span<double>(dst.Data<double>().Address, src.Length));
                    return dst;
                }
                var (f0, sp, ap) = SynthFeatureArrays(default);
                int bins = config.fft_size / 2 + 1;
                return (f0.Length, Copy(f0, new Shape(f0.Length)), Copy(sp, new Shape(f0.Length, bins)),
                    Copy(ap, new Shape(f0.Length, bins)));
            }

            internal (double[] F0, double[] Sp, double[] Ap) SynthFeatureArrays(CancellationToken token) {
                AnalyzeRequests(token);
                var (f0, sp, ap, _, _, _) = Mix(false, token);
                return (f0, sp, ap);
            }

            // Mix in request order: overlapping envelopes and voiced-frame selection
            // depend on it. Only visit frames actually used by the phrase.
            (double[] F0, double[] Sp, double[] Ap, double[]? Harmonic, double[]? Stretch, double[]? Rd)
                    Mix(bool continuousNoise, CancellationToken token) {
                int bins = config.fft_size / 2 + 1;
                int frames = segments.Count == 0 ? 0 : segments.Max(s => s.p4) + 1;
                int size = checked(frames * bins);
                var f0 = new double[frames];
                var sp = new double[size];
                var ap = new double[size];
                var dirty = new bool[frames];
                var harmonic = continuousNoise ? new double[size] : null;
                var stretch = continuousNoise ? new double[frames] : null;
                var rd = continuousNoise && NeedsRd ? new double[frames] : null;
                Array.Fill(sp, 1e-12);
                Array.Fill(ap, 1.0);
                if (harmonic != null) Array.Fill(harmonic, 1e-12);
                if (stretch != null) Array.Fill(stretch, 1.0);
                if (rd != null) Array.Fill(rd, 1.0);

                foreach (var segment in segments) {
                    token.ThrowIfCancellationRequested();
                    var window = segment.window;
                    var sourceRd = rd == null ? null : window.rd!.Value;
                    for (int j = segment.FirstFrame; j < segment.EndFrame; ++j) {
                        if ((j & 63) == 0) token.ThrowIfCancellationRequested();
                        double weight = 1.0;
                        if (j < segment.p1) {
                            weight = (double)(j - segment.p0) / (segment.p1 - segment.p0);
                        } else if (j >= segment.p3) {
                            weight = (double)(segment.p4 - j) / (segment.p4 - segment.p3);
                        }
                        var frame = segment.FrameAt(segment.skipFrames + j - segment.p0);
                        if (!dirty[j] || weight > 0.5) f0[j] = frame.Interpolate(window.f0);
                        double wa = dirty[j] ? 1.0 - weight : 0.0;
                        double wb = dirty[j] ? weight : 1.0;
                        frame.Mix(window.sp, sp.AsSpan(j * bins, bins), 1, weight);
                        frame.Mix(window.ap, ap.AsSpan(j * bins, bins), wa, wb);
                        if (harmonic != null) {
                            frame.Mix(window.harmonic!, harmonic.AsSpan(j * bins, bins), 1, weight);
                            stretch![j] = stretch[j] * wa + frame.Stretch * wb;
                            if (rd != null) rd[j] = rd[j] * wa + frame.Interpolate(sourceRd!) * wb;
                        }
                        dirty[j] = true;
                    }
                }

                // Repeat the last frame before applying pitch; the wavtool fades it out.
                if (frames >= 2) {
                    int last = frames - 1;
                    f0[last] = f0[last - 1];
                    Array.Copy(sp, (last - 1) * bins, sp, last * bins, bins);
                    Array.Copy(ap, (last - 1) * bins, ap, last * bins, bins);
                    if (harmonic != null) Array.Copy(harmonic, (last - 1) * bins, harmonic, last * bins, bins);
                    if (stretch != null) stretch[last] = stretch[last - 1];
                    if (rd != null) rd[last] = rd[last - 1];
                }
                if (f0Curve != null) {
                    var f0Fit = FitCurve(f0Curve, frames, 0);
                    for (int i = 0; i < frames; ++i) {
                        if (f0[i] > config.f0_floor) f0[i] = f0Fit[i];
                    }
                }
                return (f0, sp, ap, harmonic, stretch, rd);
            }

            public float[] Synth() => Synth(CancellationToken.None);

            internal float[] Synth(CancellationToken token) {
                var (f0, sp, ap) = SynthFeatureArrays(token);
                int frames = f0.Length;
                if (frames == 0) return [];
                double[] samples = WorldSynthesis(
                    f0, sp, false, config.fft_size / 2 + 1, ap, false, config.fft_size,
                    config.frame_ms, config.fs,
                    FitCurve(genderCurve, frames, 0.5), FitCurve(tensionCurve, frames, 0.5),
                    FitCurve(breathinessCurve, frames, 0.5), FitCurve(voicingCurve, frames, 1.0), token);
                return ToFloat(samples);
            }

            /// <summary>WORLD's periodic half plus continuous noise. Requires the hnsep analysis.</summary>
            public float[] SynthContinuousNoise(ulong seed) => SynthContinuousNoise(seed, CancellationToken.None);

            internal float[] SynthContinuousNoise(ulong seed, CancellationToken token) {
                if (hnsep == null) {
                    throw new InvalidOperationException("SynthContinuousNoise needs the hnsep analysis.");
                }
                AnalyzeRequests(token);
                var (f0, sp, ap, harmonic, stretch, rd) = Mix(true, token);
                int frames = f0.Length;
                if (frames == 0) return [];
                var gender = FitCurve(genderCurve, frames, 0.5);
                if (rd != null) {
                    ApplyRdTension(config, f0, harmonic!, rd, FitCurve(tensionCurve, frames, 0.5), gender, token);
                }
                double[] samples = WorldSynthesisContinuousNoise(
                    f0, sp, harmonic!, ap, stretch!, config.fft_size, config.hop_size, config.fs, seed,
                    gender, FitCurve(null, frames, 0.5),  // tension is applied as Rd above
                    FitCurve(breathinessCurve, frames, 0.5), FitCurve(voicingCurve, frames, 1.0), token);
                return ToFloat(samples);
            }

            /// <summary>
            /// Tension (0.5 + 0.005 x, x in -100..100) as Rd: each voiced frame's harmonic
            /// envelope gets the gains of moving the source's Rd to <see cref="GlottalRd.TenseRd"/>,
            /// on the harmonics of the synthesized f0. The native synthesis then shifts the
            /// envelope for gender, so the gains are placed where that shift brings them home.
            /// </summary>
            internal static void ApplyRdTension(AnalysisConfig config, double[] f0, double[] spHarmonic,
                    double[] rd, double[] tension, double[] gender, CancellationToken token = default) {
                int spSize = config.fft_size / 2 + 1;
                double binHz = (double)config.fs / config.fft_size;
                for (int j = 0; j < f0.Length; ++j) {
                    if ((j & 15) == 0) token.ThrowIfCancellationRequested();
                    double t = (tension[j] - 0.5) * 200;
                    if (f0[j] <= config.f0_floor || Math.Abs(t) < 1e-9) continue;
                    double rd2 = GlottalRd.TenseRd(rd[j], t);
                    var gains = GlottalRd.Gains(rd[j], rd2, f0[j], (int)(config.fs / 2.0 / f0[j]));
                    // GlottalRd.GainAt in log space: each harmonic borders many FFT bins.
                    double last = gains[^1];
                    for (int k = 0; k < gains.Length; ++k) gains[k] = Math.Log(Math.Max(gains[k], 1e-9));
                    double ratio = Math.Pow(2, Math.Round((gender[j] - 0.5) * 200, MidpointRounding.AwayFromZero) * 0.01);
                    for (int b = 0; b < spSize; ++b) {
                        double k = b * binHz / ratio / f0[j] - 1;
                        if (k <= 0) continue;
                        double g = last;
                        if (k < gains.Length - 1) {
                            int index = (int)k;
                            double frac = k - index;
                            g = Math.Exp(gains[index] * (1 - frac) + gains[index + 1] * frac);
                        }
                        spHarmonic[j * spSize + b] *= g * g;
                    }
                }
            }

            /// <summary>Resizes a read-only curve to length frames, padding with its last value.</summary>
            static double[] FitCurve(double[]? curve, int length, double defaultValue) {
                if (curve?.Length == length) return curve;
                var result = new double[length];
                if (curve == null || curve.Length == 0) {
                    Array.Fill(result, defaultValue);
                    return result;
                }
                int copy = Math.Min(length, curve.Length);
                Array.Copy(curve, result, copy);
                Array.Fill(result, curve[^1], copy, length - copy);
                return result;
            }
        }
    }
}
