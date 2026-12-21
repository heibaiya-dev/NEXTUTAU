using System;
using System.Threading;

namespace OpenUtau.Core.SignalChain {
    public class Fader : ISignalSource {
        const float MuteReadyEpsilon = 1e-4f;

        private readonly ISignalSource source;
        private float pan = 0;
        private float scale = 1;
        private float scaleTarget = 1;
        private float[] scaleBuffer = Array.Empty<float>();
        private float appliedPan = float.NaN;
        private float volumeLeft, volumeRight;
        private float peak;

        public Fader(ISignalSource source) {
            this.source = source;
        }

        public float Scale {
            get => scaleTarget;
            set => scaleTarget = value;
        }

        public float Pan {
            get => pan;
            set => pan = value;
        }

        public void SetScaleToTarget() {
            scale = scaleTarget;
        }

        /// <summary>
        /// Returns the max abs sample mixed since the last call and resets the accumulator.
        /// </summary>
        public float ConsumePeak() {
            return Interlocked.Exchange(ref peak, 0f);
        }

        public bool IsReady(int position, int count) {
            // Muted tracks must not stall HoldWhenUnready for the whole mix —
            // otherwise solo/mute leaves Pending phrases on silent tracks causing
            // micro-pauses on every render segment.
            if (scaleTarget <= MuteReadyEpsilon && scale <= MuteReadyEpsilon) {
                return true;
            }
            return source.IsReady(position, count);
        }

        public int Mix(int position, float[] buffer, int index, int count) {
            if (scaleBuffer.Length < count) {
                scaleBuffer = new float[count];
            }
            int ret;
            if (source is SlotMixSource slots)
            {
                ret = slots.MixToScratch(position, scaleBuffer, count, out bool silent);
                if (silent)
                {
                    // 静音区也必须推进尚未完成的推子渐变。
                    if (scale == scaleTarget) return ret;
                    Array.Clear(scaleBuffer, 0, count);
                }
            }
            else
            {
                Array.Clear(scaleBuffer, 0, count);
                ret = source.Mix(position, scaleBuffer, 0, count);
            }
            float blockPan = pan;
            if (blockPan != appliedPan)
            {
                appliedPan = blockPan;
                (volumeLeft, volumeRight) = MusicMath.PanToChannelVolumes(blockPan);
            }
            if (scale == scaleTarget)
            {
                float peakValue = AudioBuffer.MixStereo(scaleBuffer.AsSpan(0, count), buffer.AsSpan(index, count),
                    scale, volumeLeft, volumeRight);
                PublishPeak(peakValue);
                return ret;
            }
            // Mute/solo jumps use a faster ramp (~5–6 ms) so unmute feels snappy
            // without the click of SetScaleToTarget.
            float step = Math.Abs(scaleTarget - scale) > 0.3f ? 0.002f : 0.0005f;
            float blockPeak = 0;
            for (int i = 0; i < count; ++i) {
                if (scaleTarget > scale) {
                    scale = Math.Min(scaleTarget, scale + step);
                } else if (scaleTarget < scale) {
                    scale = Math.Max(scaleTarget, scale - step);
                }
                float sample = scaleBuffer[i] * scale * (i % 2 == 0 ? volumeLeft : volumeRight);
                buffer[index + i] += sample;
                float abs = Math.Abs(sample);
                if (abs > blockPeak) {
                    blockPeak = abs;
                }
            }
            PublishPeak(blockPeak);
            return ret;
        }

        /// <summary>界面读取频率可以低于音频回调，保留尚未读取的最大峰值。</summary>
        private void PublishPeak(float blockPeak)
        {
            float current;
            do {
                current = peak;
                if (blockPeak <= current) {
                    break;
                }
            } while (Interlocked.CompareExchange(ref peak, blockPeak, current) != current);
        }
    }
}
