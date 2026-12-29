using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using NWaves.Filters.Base;
using NWaves.Filters.Fda;
using NWaves.Signals;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;

namespace OpenUtau.Classic {
    class SharpWavtool : IWavtool {
        public const string nameConvergence = "convergence";
        public const string nameSimple = "simple";

        private readonly bool phaseComp;

        public SharpWavtool(bool phaseComp) {
            this.phaseComp = phaseComp;
        }

        sealed class Segment {
            public ReadOnlyMemory<float> samples;
            public int position;
            public int skip;
            public int correction;
            public int end;
            public required List<Vector2> envelope;
            public double headF0;
            public double? headPhase;
            public double? tailPhase;
        }

        // The caller owns the per-output lock for resampled audio. External tools and
        // direct sources can use encodings other than WAV, even with a .wav extension.
        internal static float[] ReadSamples(ResamplerItem item) {
            if (!item.phone.direct && item.resampler is (WorldlineResampler or HifisamplerResampler)) {
                return Wave.ReadMonoWav(item.outputFile);
            }
            using var stream = Wave.OpenFile(item.phone.direct ? item.inputFile : item.outputFile);
            return Wave.GetMonoSamples(stream);
        }

        public float[] Concatenate(List<ResamplerItem> resamplerItems, string tempPath, CancellationTokenSource cancellation) {
            return Concatenate(resamplerItems, cancellation.Token, item => {
                if (item.phone.direct) return ReadSamples(item);
                lock (Renderers.GetCacheLock(item.outputFile)) {
                    cancellation.Token.ThrowIfCancellationRequested();
                    return ReadSamples(item);
                }
            }, null, resample: false);
        }

        internal float[] Concatenate(List<ResamplerItem> items, CancellationToken token,
                Func<ResamplerItem, float[]> load, Action<ResamplerItem>? completed, bool resample = true) {
            token.ThrowIfCancellationRequested();
            if (items.Count == 0) return [];
            var phrase = items[0].phrase;
            var segments = new Segment[items.Count];
            // Group only the immutable input. Every occurrence keeps its own timing,
            // direct slice, envelope and phase; cached audio is never modified in place.
            var jobs = Enumerable.Range(0, items.Count).GroupBy(i => {
                var item = items[i];
                return item.phone.direct ? (item.inputFile, item.resampler) : (item.outputFile, (IResampler?)null);
            }).ToArray();
            RenderWork.For(jobs.Length, token, job => {
                var indices = jobs[job];
                float[] audio = load(items[indices.First()]);
                // Zero-phase filtering depends on the input window and F0 only. The
                // placement-dependent phase angle is still calculated for each phone.
                Dictionary<(int, int, double), double?>? peaks = phaseComp && indices.Count() > 1 ? new() : null;
                foreach (int index in indices) {
                    token.ThrowIfCancellationRequested();
                    var item = items[index];
                    int start = 0, length = audio.Length;
                    if (item.phone.direct) {
                        int offset = (int)(item.offset / 1000 * 44100);
                        int cutoff = (int)(item.cutoff / 1000 * 44100);
                        start = Math.Clamp(offset, 0, audio.Length);
                        length = Math.Clamp(cutoff >= 0 ? audio.Length - offset - cutoff : -cutoff, 0, audio.Length - start);
                    }
                    double posMs = item.phone.positionMs - item.phone.leadingMs - (phrase.positionMs - phrase.leadingMs);
                    var segment = new Segment {
                        samples = audio.AsMemory(start, length),
                        position = (int)Math.Round(posMs * 44100 / 1000),
                        skip = (int)Math.Round(item.skipOver * 44100 / 1000),
                        envelope = item.EnvelopeMsToSamples(),
                    };
                    // A single short direct slice should not pin a whole long recording
                    // until every other resampler in this phrase has finished.
                    if (length < audio.Length / 2 && indices.Count() == 1) {
                        segment.samples = segment.samples.ToArray();
                    }
                    var env = segment.envelope;
                    if (phaseComp && index > 0) {
                        segment.headPhase = Phase(phrase, segment, start, (env[0] + env[1]) * 0.5f, peaks, out segment.headF0);
                    }
                    if (phaseComp && index + 1 < items.Count) {
                        segment.tailPhase = Phase(phrase, segment, start, (env[^1] + env[^2]) * 0.5f, peaks, out _);
                    }
                    segments[index] = segment;
                    completed?.Invoke(item);
                }
            }, isExternal: job => {
                var item = items[jobs[job].First()];
                return resample && !item.phone.direct && item.resampler is ExeResampler;
            });
            return Mix(segments, token);
        }

        static float[] Mix(Segment[] segments, CancellationToken token) {
            // The phase correction is a recurrence: preserve its original order and rounding.
            for (int i = 0; i < segments.Length; i++) {
                var segment = segments[i];
                if (i > 0 && segments[i - 1].tailPhase is double tail && segment.headPhase is double head) {
                    double lastCorrAngle = segments[i - 1].correction * 2.0 * Math.PI / 44100.0 * segment.headF0;
                    double diff = head - (tail - lastCorrAngle);
                    while (diff < 0) diff += 2 * Math.PI;
                    while (diff >= 2 * Math.PI) diff -= 2 * Math.PI;
                    if (Math.Abs(diff - 2 * Math.PI) < diff) diff -= 2 * Math.PI;
                    segment.correction = (int)(diff / 2 / Math.PI * 44100 / segment.headF0);
                }
                segment.end = segment.position + segment.correction + segment.samples.Length - segment.skip;
            }

            // Array.Resize used to shrink as well as grow. If an intervening phone ends
            // early, samples past that end must remain discarded even if a later one grows
            // the buffer again. The suffix minimum gives exactly this limit in one pass.
            int end = segments[^1].end;
            var result = new float[end];
            for (int i = segments.Length - 2; i >= 0; i--) {
                end = Math.Min(end, segments[i].end);
                segments[i].end = end;
            }
            foreach (var segment in segments) {
                token.ThrowIfCancellationRequested();
                int dest = segment.position + segment.correction + Math.Max(0, -segment.skip);
                int source = Math.Max(0, segment.skip);
                if (dest < 0) {
                    source -= dest;
                    dest = 0;
                }
                int count = segment.end - dest;
                if (count > 0) {
                    ResamplerItem.MixEnvelope(segment.envelope, segment.samples.Span.Slice(source, count),
                        result.AsSpan(dest, count), source);
                }
            }
            return result;
        }

        static double? Phase(RenderPhrase phrase, Segment segment, int sourceStart, Vector2 center,
                Dictionary<(int, int, double), double?>? peaks, out double f0) {
            int start = Math.Max((int)center.X - 440, 0);
            int length = Math.Min(880, segment.samples.Length - start);
            int offset = segment.position - segment.skip + start;
            f0 = GetF0AtSample(phrase, offset + Math.Max(0, length) / 2);
            if (length < 4) return null;
            var key = (sourceStart + start, length, f0);
            if (peaks == null || !peaks.TryGetValue(key, out double? peak)) {
                peak = FindPeak(segment.samples.Span.Slice(start, length), 44100, f0);
                peaks?.Add(key, peak);
            }
            if (!peak.HasValue) return null;
            double t = (offset + peak.Value) / 44100 * f0;
            return 2 * Math.PI * (Math.Round(t) - t);
        }

        static double GetF0AtSample(RenderPhrase phrase, float sampleIndex) {
            float sampleMs = sampleIndex / 44100f * 1000f;
            int sampleTick = phrase.timeAxis.MsPosToTickPos(phrase.positionMs - phrase.leadingMs + sampleMs);
            int pitchIndex = (int)Math.Round((double)(sampleTick - (phrase.position - phrase.leading)) / 5);
            pitchIndex = Math.Clamp(pitchIndex, 0, phrase.pitches.Length - 1);
            return MusicMath.ToneToFreq(phrase.pitches[pitchIndex] / 100);
        }

        static double? FindPeak(ReadOnlySpan<float> window, int fs, double f) {
            var x = new DiscreteSignal(fs, window.ToArray());
            var filter = new ZiFilter(DesignFilter.IirPeak(f / fs, 5));
            var samples = filter.ZeroPhase(x).Samples;
            if (samples.Max() > 10) return null;
            double left = 0;
            double right = 0;
            for (int i = samples.Length / 2 - 1; i >= 1; --i) {
                if (samples[i] >= samples[i - 1] && samples[i] >= samples[i + 1]) {
                    left = i;
                    break;
                }
            }
            for (int i = samples.Length / 2; i <= samples.Length - 2; ++i) {
                if (samples[i] >= samples[i - 1] && samples[i] >= samples[i + 1]) {
                    right = i;
                    break;
                }
            }
            if (left >= right) return null;
            double actualF = fs / (right - left);
            if (Math.Abs(f - actualF) > f * 0.25) return null;
            return (left + right) * 0.5;
        }

        public void CheckPermissions() { }

        public override string ToString() => phaseComp ? nameConvergence : nameSimple;
    }
}
