using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.ML.OnnxRuntime.Tensors;
using NumSharp;
using Serilog;

using OpenUtau.Core.Render;

namespace OpenUtau.Core.DiffSinger
{
    public class DiffSingerSpeakerEmbedManager
    {
        DsConfig dsConfig;
        string rootPath;
        public NDArray speakerEmbeds = null;
        const string VoiceColorHeader = DiffSingerUtils.VoiceColorHeader;

        public DiffSingerSpeakerEmbedManager(DsConfig dsConfig, string rootPath) {
            this.dsConfig = dsConfig;
            this.rootPath = rootPath;
        }
        public NDArray loadSpeakerEmbed(string speaker) {
            string path = Path.Join(rootPath, speaker + ".emb");
            if(File.Exists(path)) {
                using var reader = new BinaryReader(File.OpenRead(path));
                return np.array<float>(Enumerable.Range(0, dsConfig.hiddenSize)
                    .Select(i => reader.ReadSingle()));
            } else {
                throw new Exception($"Speaker embed file {path} not found");
            }
        }

        public NDArray getSpeakerEmbeds() {
            if(speakerEmbeds == null) {
                if(dsConfig.speakers == null) {
                    return null;
                } else {
                    var embeds = np.zeros<float>(dsConfig.hiddenSize, dsConfig.speakers.Count);
                    foreach(var spkId in Enumerable.Range(0, dsConfig.speakers.Count)) {
                        embeds[":", spkId] = loadSpeakerEmbed(dsConfig.speakers[spkId]);
                    }
                    speakerEmbeds = embeds;
                }
            }
            return speakerEmbeds;
        }

        private readonly object embeddingLock = new();
        private NDArray? vectorSource;
        private float[][]? vectors;

        /// <summary>每个模型只按列取一次音色向量。后续音素、乐句以只读方式共享，输出张量独立。</summary>
        private float[][] GetSpeakerVectors() {
            lock (embeddingLock) {
                var source = getSpeakerEmbeds();
                if (vectors != null && ReferenceEquals(source, vectorSource)) return vectors;
                var loaded = new float[dsConfig.speakers.Count][];
                for (int i = 0; i < loaded.Length; i++) {
                    loaded[i] = source[":", i].ToArray<float>();
                }
                vectorSource = source;
                return vectors = loaded;
            }
        }

        /// <summary>只为有曲线的音色分配权重。同一音色可能由多个子音源控制，按原顺序相加。</summary>
        private float[]?[]? SampleSpeakerWeights(RenderPhrase phrase, float frameMs, int totalFrames, int headFrames, int tailFrames) {
            float[]?[]? weights = null;
            foreach (var (key, curve) in phrase.curves) {
                if (!IsVoiceColorCurve(key, out int id) || (uint)id >= (uint)phrase.singer.Subbanks.Count) continue;
                int speaker = getSpeakerIndexBySuffix(phrase.singer.Subbanks[id].Suffix);
                weights ??= new float[dsConfig.speakers.Count][];
                var values = DiffSingerUtils.SampleCurveAs<float>(phrase, curve, 0, frameMs, totalFrames,
                    headFrames, tailFrames, static x => (float)(x * 0.01f));
                if (weights[speaker] is { } sum) {
                    for (int i = 0; i < values.Length; i++) sum[i] += values[i];
                } else {
                    weights[speaker] = values;
                }
            }
            return weights;
        }

        public bool IsVoiceColorCurve(string abbr, out int subBankId) {
            subBankId = 0;
            if (abbr.StartsWith(VoiceColorHeader) && int.TryParse(abbr.Substring(2), out subBankId)) {;
                subBankId -= 1;
                return true;
            } else {
                return false;
            }
        }

        static readonly HashSet<string> warnedMissingSpeakerSuffixes = new();

        public int getSpeakerIndexBySuffix(string suffix) {
            var speakerIndex = dsConfig.speakers.IndexOf(suffix);
            if (speakerIndex >= 0) {
                return speakerIndex;
            }
            speakerIndex = dsConfig.speakers.FindIndex(s => {
                var spSegs = s.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var sfSegs = suffix.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return sfSegs.Length <= spSegs.Length
                    && spSegs[^sfSegs.Length..].SequenceEqual(sfSegs);
            });
            if (speakerIndex >= 0) {
                return speakerIndex;
            }
            if (dsConfig.speakers == null || dsConfig.speakers.Count == 0) {
                throw new InvalidOperationException(
                    "Subbanks are defined in character.yaml but \"speakers\" is empty in dsconfig.yaml.");
            }
            var fallback = dsConfig.speakers[0];
            var warnKey = $"{rootPath}|{suffix}|{fallback}";
            lock (warnedMissingSpeakerSuffixes) {
                if (warnedMissingSpeakerSuffixes.Add(warnKey)) {
                    Log.Warning(
                        "Speaker suffix \"{Suffix}\" not found in dsConfig.speakers ({Candidates}). Falling back to \"{Fallback}\".",
                        suffix,
                        string.Join(", ", dsConfig.speakers),
                        fallback);
                }
            }
            return 0;
        }

        //used by phonemizer (duration model)
        public Tensor<float> PhraseSpeakerEmbedByPhone(string[] speakerByPhone){
            var hiddenSize = dsConfig.hiddenSize;
            var embeddings = GetSpeakerVectors();
            var result = new float[checked(speakerByPhone.Length * hiddenSize)];
            for (int i = 0; i < speakerByPhone.Length; i++) {
                int id = getSpeakerIndexBySuffix(speakerByPhone[i]);
                embeddings[id].CopyTo(result, i * hiddenSize);
            }
            return new DenseTensor<float>(result, [1, speakerByPhone.Length, hiddenSize]);
        }

        /// <summary>
        /// Pitch models destabilize when voice-color amounts exceed ~160%.
        /// Acoustic/variance keep the full UI range; only pitch clamps here (no UI change).
        /// </summary>
        public const float PitchVoiceColorAmountMax = 1.6f;

        //used by variance, pitch and acoustic
        public Tensor<float> PhraseSpeakerEmbedByFrame(
                RenderPhrase phrase,
                IList<int> durations,
                float frameMs,
                int totalFrames,
                int headFrames,
                int tailFrames,
                float? maxSpeakerAmount = null,
                bool useDefaultSpeakerOnly = false) {
            var singer = phrase.singer;
            var hiddenSize = dsConfig.hiddenSize;
            var embeddings = GetSpeakerVectors();
            // Linear embed mix from the first vocal mode (usually "01: standard"), not CLR:
            //   out = base + Σ a_i * (spk_i − base),  a = curve%/100, no L1 normalize.
            //   a=0 → base, a=1 → pure target, a>1 → extrapolate past target.
            // When all |a| ≈ 0, fall back to one-hot CLR / phoneme suffix so note-level
            // voice color and "Default voice color for new notes" stay pure.
            int baseSpkId = 0;
            if (!useDefaultSpeakerOnly && singer.Subbanks != null && singer.Subbanks.Count > 0) {
                baseSpkId = getSpeakerIndexBySuffix(singer.Subbanks[0].Suffix);
            }
            var baseEmbed = embeddings[baseSpkId];
            var result = new float[checked(totalFrames * hiddenSize)];
            if (useDefaultSpeakerOnly) {
                for (int i = 0; i < totalFrames; i++) baseEmbed.CopyTo(result, i * hiddenSize);
                return new DenseTensor<float>(result, [1, totalFrames, hiddenSize]);
            }
            var segments = DiffSingerUtils.PaddedSegments(phrase, frameMs, headFrames, tailFrames);
            var weights = SampleSpeakerWeights(phrase, frameMs, totalFrames, headFrames, tailFrames);
            int currentSpk = getSpeakerIndexBySuffix(phrase.phones[0].suffix);
            int frame = 0;
            for (int i = 0; i < segments.Count; ++i) {
                if (segments[i].PhoneIndex >= 0) {
                    currentSpk = getSpeakerIndexBySuffix(phrase.phones[segments[i].PhoneIndex].suffix);
                }
                int end = frame + durations[i];
                for (; frame < end; ++frame) {
                    var dest = result.AsSpan(frame * hiddenSize, hiddenSize);
                    bool mixed = false;
                    if (weights != null) {
                        for (int spk = 0; spk < weights.Length; ++spk) {
                            if (weights[spk] is not { } curve) continue;
                            float amount = curve[frame];
                            if (Math.Abs(amount) < 1e-8f) continue;
                            // 基础音色的非零曲线也会切换到混合模式，但不额外叠加自身。
                            if (!mixed) {
                                baseEmbed.CopyTo(dest);
                                mixed = true;
                            }
                            if (spk == baseSpkId) continue;
                            if (maxSpeakerAmount is float cap && cap > 0) amount = Math.Clamp(amount, -cap, cap);
                            var target = embeddings[spk];
                            for (int j = 0; j < dest.Length; j++) {
                                dest[j] += amount * (target[j] - baseEmbed[j]);
                            }
                        }
                    }
                    if (!mixed) embeddings[currentSpk].CopyTo(dest);
                }
            }
            return new DenseTensor<float>(result, [1, totalFrames, hiddenSize]);
        }
    }
}
