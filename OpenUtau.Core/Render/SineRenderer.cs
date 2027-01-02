using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    public class SineRenderer : IRenderer {
        public static readonly SineRenderer Instance = new SineRenderer();

        const int SampleRate = 44100;
        const float Amplitude = 0.25f;
        const double AttackMs = 10;
        const double ReleaseMs = 80;
        const double MaxReleaseRatio = 0.4;
        const int FrameSize = 256;
        const int PitchInterval = 5;

        static readonly HashSet<string> supportedExp = new HashSet<string> {
            Format.Ustx.DYN,
            Format.Ustx.PITD,
        };

        SineRenderer() { }

        public static bool IsFallbackActive(UTrack track) {
            return track.Singer == null || !track.Singer.Found || !track.Singer.Loaded;
        }

        public static IRenderer RendererFor(UTrack track) {
            return IsFallbackActive(track) && Preferences.Default.PlaySineWhenNoSinger ? Instance : null;
        }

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

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender = false, RenderPhraseEvents? renderEvents = null) {
            return Task.Run(() => {
                var result = Layout(phrase);
                string progressInfo = $"Track {trackNo + 1}: sine tone";
                progress.Complete(0, progressInfo);
                int totalSamples = (int)Math.Ceiling(result.estimatedLengthMs / 1000.0 * SampleRate);
                if (totalSamples <= 0 || cancellation.IsCancellationRequested) {
                    return result;
                }
                result.samples = Synthesize(phrase, result, totalSamples, cancellation.Token);
                progress.Complete(phrase.phones.Length, progressInfo);
                Renderers.ApplyDynamics(phrase, result);
                // RenderEngine refreshes once PCM is published, not once per note.
                return result;
            });
        }

        internal float[] Synthesize(RenderPhrase phrase, RenderResult result, int totalSamples, CancellationToken token = default) {
            var samples = new float[totalSamples];
            double startMs = result.positionMs - result.leadingMs;
            int pitchStartTick = phrase.position - phrase.leading;
            int frameCount = totalSamples / FrameSize + 2;
            var freq = new double[frameCount];
            for (int i = 0; i < frameCount; ++i) {
                double posMs = startMs + (double)i * FrameSize / SampleRate * 1000.0;
                int ticks = phrase.timeAxis.MsPosToTickPos(posMs) - pitchStartTick;
                int index = Math.Clamp(ticks / PitchInterval, 0, phrase.pitches.Length - 1);
                freq[i] = MusicMath.ToneToFreq(phrase.pitches[index] * 0.01);
            }
            double attackSamples = Math.Max(1.0, AttackMs / 1000.0 * SampleRate);
            double releaseSamples = Math.Max(attackSamples, Math.Min(ReleaseMs / 1000.0 * SampleRate, totalSamples * MaxReleaseRatio));
            // 频率在每帧内线性变化。相位和相位增量分别用复数旋转递推，帧边界用解析和重新校准。
            const double radians = 2 * Math.PI / SampleRate;
            double phase = 0;
            for (int start = 0, k = 0; start < totalSamples; start += FrameSize, k++) {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(FrameSize, totalSamples - start);
                double step = radians * freq[k];
                double delta = radians * (freq[k + 1] - freq[k]) / FrameSize;
                var (sin, cos) = Math.SinCos(phase);
                var (ds, dc) = Math.SinCos(step);
                if (delta == 0) {
                    for (int i = start; i < start + count; i++) {
                        (sin, cos) = (sin * dc + cos * ds, cos * dc - sin * ds);
                        samples[i] = (float)(sin * Amplitude);
                    }
                } else {
                    var (dds, ddc) = Math.SinCos(delta);
                    for (int i = start; i < start + count; i++) {
                        (sin, cos) = (sin * dc + cos * ds, cos * dc - sin * ds);
                        (ds, dc) = (ds * ddc + dc * dds, dc * ddc - ds * dds);
                        samples[i] = (float)(sin * Amplitude);
                    }
                }
                phase += count * (step + (count - 1) * 0.5 * delta);
                phase %= 2 * Math.PI;
            }
            // 仅首尾需要包络；极短音符的两段重叠时仍取较小值。
            int attackEnd = Math.Min(totalSamples, (int)Math.Ceiling(attackSamples));
            for (int i = 0; i < attackEnd; i++) {
                samples[i] *= (float)Math.Min(i / attackSamples, (totalSamples - i) / releaseSamples);
            }
            for (int i = Math.Max(attackEnd, totalSamples - (int)Math.Ceiling(releaseSamples)); i < totalSamples; i++) {
                samples[i] *= (float)Math.Min(1, (totalSamples - i) / releaseSamples);
            }
            return samples;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return null;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            return new UExpressionDescriptor[] { };
        }

        public override string ToString() => "SINE";
    }
}
