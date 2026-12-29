using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using K4os.Hash.xxHash;
using OpenUtau.Core;
using OpenUtau.Core.Render;

namespace OpenUtau.Classic {
    public class ResamplerItem {
        public RenderPhrase phrase;
        public RenderPhone phone;

        public IResampler resampler;
        public string inputFile;
        public string inputTemp;
        public string outputFile;
        public int tone;

        public Tuple<string, int?, string>[] flags;//flag, value, abbr
        public int velocity;
        public int volume;
        public int modulation;

        public float preutter;
        public float overlap;
        public double offset;
        public double durRequired;
        public double durCorrection;
        public double consonant;
        public double cutoff;
        public double skipOver;

        public double tempo;
        public int[] pitches;
        public float[]? tension;
        public float[]? breathiness;
        public float[]? voicing;
        public float[]? gender;
        public float[]? growl;

        public ulong hash;

        public ResamplerItem(RenderPhrase phrase, RenderPhone phone) : this(phrase, phone, timingOnly: false) { }

        // A phrase synthesizer can consume timing and flags directly without constructing
        // a separate resampler request, pitch grid or per-phone cache identity.
        public ResamplerItem(RenderPhrase phrase, RenderPhone phone, bool timingOnly) {
            this.phrase = phrase;
            this.phone = phone;

            resampler = ToolsManager.Inst.GetResampler(phone.resampler);
            inputFile = phone.oto.File;
            tone = phone.tone;

            flags = phone.flags.Where(flag => resampler.SupportsFlag(flag.Item3)).ToArray();
            velocity = (int)(phone.velocity * 100);
            volume = (int)(phone.volume * 100);
            modulation = (int)(phone.modulation * 100);

            preutter = (float)phone.preutterMs;
            overlap = (float)phone.overlapMs;
            var stretchRatio = Math.Pow(2, 1.0 - velocity * 0.01);
            // A preutter past the oto's pulls in the audio before its offset, down to the start of the
            // file, as if the offset were moved earlier: the consonant's end and a negative cutoff keep
            // their place in the file. Rounded so that float noise does not change the hash.
            double pulledMs = Math.Round(phone.leadingMs / stretchRatio - phone.oto.Preutter, 3);
            pulledMs = Math.Clamp(pulledMs, 0, Math.Max(0, phone.oto.Offset));
            offset = phone.oto.Offset - pulledMs;
            double pitchLeadingMs = (phone.oto.Preutter + pulledMs) * stretchRatio;
            skipOver = pitchLeadingMs - phone.leadingMs;
            consonant = phone.oto.Consonant + pulledMs;
            cutoff = phone.oto.Cutoff < 0 ? phone.oto.Cutoff - pulledMs : phone.oto.Cutoff;
            durRequired = phone.endMs - phone.positionMs + phone.durCorrectionMs + skipOver;
            durRequired = Math.Max(durRequired, consonant);
            durRequired = Math.Ceiling(durRequired / 50.0 + 0.5) * 50.0;
            durCorrection = phone.durCorrectionMs;

            tempo = phone.adjustedTempo;
            if (timingOnly) {
                inputTemp = outputFile = string.Empty;
                pitches = [];
                return;
            }
            inputTemp = VoicebankFiles.Inst.GetSourceTempPath(phrase.singer.Id, phone.oto, ".wav");

            double pitchCountMs = (phone.positionMs + phone.envelope[4].X) - (phone.positionMs - pitchLeadingMs);
            int pitchCount = (int)Math.Ceiling(MusicMath.TempoMsToTick(tempo, pitchCountMs) / 5.0);
            pitchCount = Math.Max(pitchCount, 0);
            pitches = new int[pitchCount];

            var phrasePitchStartMs = phrase.positionMs - phrase.leadingMs;
            var phrasePitchStartTick = (int)Math.Floor(phrase.timeAxis.MsPosToNonExactTickPos(phrasePitchStartMs));

            var pitchIntervalMs = MusicMath.TempoTickToMs(tempo, 5);
            var pitchSampleStartMs = phone.positionMs - pitchLeadingMs;

            bool usesCurves = resampler is WorldlineResampler or HifisamplerResampler;
            float[]? phraseGrowl = resampler is HifisamplerResampler
                ? phrase.curves.FirstOrDefault(c => c.Item1 == Core.Format.Ustx.GRWC)?.Item2
                : null;
            float[]? NewCurve(float[]? phraseCurve) => usesCurves && phraseCurve != null ? new float[pitchCount] : null;
            tension = NewCurve(phrase.tension);
            breathiness = NewCurve(phrase.breathiness);
            voicing = NewCurve(phrase.voicing);
            gender = NewCurve(phrase.gender);
            growl = NewCurve(phraseGrowl);

            for (int i = 0; i < pitches.Length; i++) {
                var samplePosMs = pitchSampleStartMs + pitchIntervalMs * i;
                var samplePosTick = (int)Math.Floor(phrase.timeAxis.MsPosToNonExactTickPos(samplePosMs));

                var sampleInterval = phrase.timeAxis.TickPosToMsPos(samplePosTick + 5) - phrase.timeAxis.TickPosToMsPos(samplePosTick);
                var sampleIndex = (samplePosTick - phrasePitchStartTick) / 5.0;
                sampleIndex = Math.Clamp(sampleIndex, 0, phrase.pitches.Length - 1);

                var sampleStart = (int)Math.Floor(sampleIndex);
                var sampleEnd = (int)Math.Ceiling(sampleIndex);

                var diffPitchMs = samplePosMs - phrase.timeAxis.TickPosToMsPos(phrasePitchStartTick + sampleStart * 5);
                var sampleAlpha = diffPitchMs / sampleInterval;

                double Lerp(float[] curve) => curve[sampleStart] + (curve[sampleEnd] - curve[sampleStart]) * sampleAlpha;

                pitches[i] = (int)Math.Round(Lerp(phrase.pitches) - phone.tone * 100);
                if (tension != null) tension[i] = (float)Lerp(phrase.tension!);
                if (breathiness != null) breathiness[i] = (float)Lerp(phrase.breathiness!);
                if (voicing != null) voicing[i] = (float)Lerp(phrase.voicing!);
                if (gender != null) gender[i] = (float)Lerp(phrase.gender!);
                if (growl != null) growl[i] = (float)Lerp(phraseGrowl!);
            }

            hash = Hash();
            outputFile = Path.Join(PathManager.Inst.CachePath,
                $"res-{XXH32.DigestOf(Encoding.UTF8.GetBytes(phrase.singer.Id)):x8}-{hash:x16}.wav");

            phrase.AddCacheFile(inputTemp);
            phrase.AddCacheFile(outputFile);
        }
        public string GetFlagsString() {
            var builder = new StringBuilder();
            foreach (var flag in flags) {
                builder.Append(flag.Item1);
                if (flag.Item2.HasValue) {
                    builder.Append(flag.Item2.Value);
                }
            }
            return builder.ToString();
        }

        ulong Hash() {
            using (var stream = new RenderHashStream()) {
                using (var writer = new BinaryWriter(stream)) {
                    writer.Write(resampler.ToString());
                    writer.Write(inputFile);
                    writer.Write(tone);

                    foreach (var flag in flags) {
                        writer.Write(flag.Item1);
                        if (flag.Item2.HasValue) {
                            writer.Write(flag.Item2.Value);
                        }
                    }
                    writer.Write(velocity);
                    writer.Write(volume);
                    writer.Write(modulation);

                    writer.Write(offset);
                    writer.Write(durRequired);
                    writer.Write(consonant);
                    writer.Write(cutoff);
                    writer.Write(skipOver);

                    writer.Write(tempo);
                    if (BitConverter.IsLittleEndian) {
                        writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pitches.AsSpan()));
                    } else {
                        foreach (int pitch in pitches) writer.Write(pitch);
                    }
                    foreach (var curve in new[] { tension, breathiness, voicing, gender, growl }) {
                        if (curve != null) {
                            RenderHashStream.WriteCurve(writer, curve);
                        }
                    }
                    return stream.Digest();
                }
            }
        }

        // Both executable wavtools share this argument layout. Formatting must not use
        // mutable state on the wavtool instance shared between concurrent phrases.
        internal string GetWavtoolEnvelope() {
            var env = phone.envelope;
            return $"{env[0].X - env[0].X} {env[1].X - env[0].X} {env[4].X - env[3].X} " +
                $"{env[0].Y} {env[1].Y} {env[3].Y} {env[4].Y} {overlap} " +
                $"{env[4].X - env[4].X} {env[2].X - env[1].X} {env[2].Y}";
        }

        public List<Vector2> EnvelopeMsToSamples() {
            int skipOverSamples = (int)(skipOver * 44100 / 1000);
            var envelope = phone.envelope.ToList();
            double shift = -envelope[0].X;
            for (int i = 0; i < envelope.Count; ++i) {
                var point = envelope[i];
                point.X = (float)((point.X + shift) * 44100 / 1000) + skipOverSamples;
                point.Y /= 100;
                envelope[i] = point;
            }
            return envelope;
        }

        public void ApplyEnvelope(float[] samples) {
            ProcessEnvelope(EnvelopeMsToSamples(), samples, samples, 0, mix: false);
        }

        // A shared resample must stay immutable: apply the gain while adding the retained
        // slice, with sample positions still relative to the untrimmed phone.
        internal static void MixEnvelope(List<Vector2> envelope, ReadOnlySpan<float> samples,
                Span<float> destination, int start) {
            ProcessEnvelope(envelope, samples, destination, start, mix: true);
        }

        static void ProcessEnvelope(List<Vector2> envelope, ReadOnlySpan<float> samples,
                Span<float> destination, int start, bool mix) {
            int point = 0;
            while (!samples.IsEmpty) {
                while (point < envelope.Count && start > envelope[point].X) point++;
                var a = envelope[Math.Max(0, point - 1)];
                var b = point < envelope.Count ? envelope[point] : a;
                int end = start + samples.Length;
                if (point < envelope.Count && end - 1 > b.X) {
                    // The old per-sample test was strictly i > X. Include an integer
                    // breakpoint and preserve int-to-float rounding even on long recordings.
                    end = (int)b.X + 1;
                    while (end > start && end - 1 > b.X) end--;
                    while (end <= b.X) end++;
                }
                int count = end - start;
                int i = 0;
                float delta = b.Y - a.Y;
                float width = b.X - a.X;
                bool ramp = point > 0 && point < envelope.Count && !(a.X >= b.X) && delta != 0;
                if (Vector.IsHardwareAccelerated && count >= Vector<float>.Count) {
                    var gain = new Vector<float>(a.Y);
                    var x = new Vector<float>(a.X);
                    var dy = new Vector<float>(delta);
                    var dx = new Vector<float>(width);
                    for (; i <= count - Vector<float>.Count; i += Vector<float>.Count) {
                        if (ramp) {
                            var indices = Vector.ConvertToSingle(new Vector<int>(start + i) + Vector<int>.Indices);
                            // Multiply before dividing, just like the scalar interpolation.
                            gain = new Vector<float>(a.Y) + dy * (indices - x) / dx;
                        }
                        var block = new Vector<float>(samples[i..]) * gain;
                        if (mix) block += new Vector<float>(destination[i..]);
                        block.CopyTo(destination[i..]);
                    }
                }
                for (; i < count; i++) {
                    float gain = ramp ? a.Y + delta * (start + i - a.X) / width : a.Y;
                    float sample = samples[i] * gain;
                    destination[i] = mix ? destination[i] + sample : sample;
                }
                start = end;
                samples = samples[count..];
                destination = destination[count..];
            }
        }
    }
}
