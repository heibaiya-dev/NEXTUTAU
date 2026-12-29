using System;
using System.Collections.Generic;
using System.Linq;
using K4os.Hash.xxHash;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.DiffSinger {
    // 发布后只读：渲染器、LRU 和撤销命令可共享同一份状态；恢复到可写的渲染缓冲时才复制。
    internal sealed class AcousticRetakeState {
        public readonly Dictionary<string, float[]> conditions;
        public readonly float[] mel;
        public readonly int[] melDims;
        public readonly int totalFrames;
        public readonly int melBins;
        public readonly float frameMs;
        /// <summary>Pre-dynamics vocoder output for sample HardCompose.</summary>
        public readonly float[]? rawSamples;
        public readonly int sampleRate;
        public readonly int hopSize;
        /// <summary>Hash of vocoder F0 used to produce <see cref="rawSamples"/> (VPIT-aware).</summary>
        public readonly ulong vocoderF0Hash;
        internal readonly long PayloadBytes;

        public AcousticRetakeState(
            Dictionary<string, float[]> conditions,
            float[] mel,
            int[] melDims,
            int totalFrames,
            int melBins,
            float frameMs,
            float[]? rawSamples = null,
            int sampleRate = 0,
            int hopSize = 0,
            ulong vocoderF0Hash = 0,
            bool takeMelOwnership = false,
            bool takeConditionOwnership = false) {
            // 默认隔离外部可写数组。渲染器移交的乐句私有条件只复制字典，不重复复制音色向量。
            this.conditions = new Dictionary<string, float[]>(conditions.Count, StringComparer.Ordinal);
            foreach (var (name, values) in conditions) {
                this.conditions.Add(name, takeConditionOwnership ? values : (float[])values.Clone());
            }
            this.mel = takeMelOwnership ? mel : (float[])mel.Clone();
            this.melDims = takeMelOwnership ? melDims : (int[])melDims.Clone();
            this.totalFrames = totalFrames;
            this.melBins = melBins;
            this.frameMs = frameMs;
            // 播放路径随后可能原地应用动态增益，历史必须独立保留增益前的 PCM。
            this.rawSamples = rawSamples == null ? null : (float[])rawSamples.Clone();
            this.sampleRate = sampleRate;
            this.hopSize = hopSize;
            this.vocoderF0Hash = vocoderF0Hash;
            PayloadBytes = (mel.LongLength + (rawSamples?.LongLength ?? 0)) * sizeof(float)
                + melDims.LongLength * sizeof(int);
            foreach (var values in this.conditions.Values) {
                PayloadBytes += values.LongLength * sizeof(float);
            }
        }

        public bool HasCompatibleRawSamples(int expectedLength, int hopSize) {
            return rawSamples != null &&
                rawSamples.Length == expectedLength &&
                this.hopSize == hopSize &&
                hopSize > 0;
        }
    }

    // 由 phraseIndexLock 一并保护 LRU、乐句索引和字节计数。淘汰只释放缓存引用，不撤销已有快照。
    internal sealed class AcousticRetakeStateCache {
        readonly record struct Entry(ulong Key, AcousticRetakeState State, (int position, int end)? Bounds);
        readonly int capacity;
        readonly long byteBudget;
        readonly Dictionary<ulong, LinkedListNode<Entry>> entries = new();
        readonly LinkedList<Entry> recency = new();
        readonly Dictionary<(int position, int end), ulong> phraseKeys = new();

        internal AcousticRetakeStateCache(int capacity, long byteBudget = 128L << 20) {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            ArgumentOutOfRangeException.ThrowIfNegative(byteBudget);
            this.capacity = capacity;
            this.byteBudget = byteBudget;
        }

        internal int Count => entries.Count;
        internal long RetainedBytes { get; private set; }

        internal bool TryGetPhraseKey((int position, int end) bounds, out ulong key) =>
            phraseKeys.TryGetValue(bounds, out key);

        internal bool TryGetValue(ulong key, out AcousticRetakeState state) {
            if (!entries.TryGetValue(key, out var node)) {
                state = null!;
                return false;
            }
            recency.Remove(node);
            recency.AddFirst(node);
            state = node.Value.State;
            return true;
        }

        internal void Set(ulong key, AcousticRetakeState state, (int position, int end)? bounds = null) {
            Remove(key);
            // 超大乐句不挤掉其他短句，也不能让该位置的撤销快照指向过期的版本。
            if (state.PayloadBytes > byteBudget) {
                if (bounds.HasValue) phraseKeys.Remove(bounds.Value);
                return;
            }
            while (entries.Count >= capacity || RetainedBytes + state.PayloadBytes > byteBudget) {
                Remove(recency.Last!.Value.Key);
            }
            entries.Add(key, recency.AddFirst(new Entry(key, state, bounds)));
            RetainedBytes += state.PayloadBytes;
            if (bounds.HasValue) phraseKeys[bounds.Value] = key;
        }

        internal bool Remove(ulong key) {
            if (!entries.Remove(key, out var node)) return false;
            recency.Remove(node);
            RetainedBytes -= node.Value.State.PayloadBytes;
            // 同一时间范围可有多个模型或参数版本，只清理仍指向本项的索引。
            if (node.Value.Bounds is { } bounds && phraseKeys.TryGetValue(bounds, out var current) && current == key) {
                phraseKeys.Remove(bounds);
            }
            return true;
        }
    }

    /// <summary>
    /// SynthV-style acoustic local retake: regenerate only frames whose conditions
    /// (pitch/curves/spk) changed, keep the rest via gt_mel + HardCompose (mel and samples).
    /// Also supports explicit note-selection force retake from the piano-roll context menu.
    /// </summary>
    internal static class DiffSingerAcousticRetake {
        public const float ConditionEpsilon = 1e-4f;
        public const float PadMs = 64f;
        public const float FullRetakeFraction = 0.85f;
        /// <summary>Edge crossfade duration for sample HardCompose (equal-power cosine).</summary>
        public const float SampleCrossfadeMs = 60f;
        const int StateCacheCapacity = 32;

        static readonly HashSet<string> StableInputNames = new(StringComparer.Ordinal) {
            "tokens", "durations", "languages", "depth", "steps", "speedup",
        };

        static readonly HashSet<string> ConditionInputNames = new(StringComparer.Ordinal) {
            "f0", "gender", "velocity", "spk_embed",
            "energy", "breathiness", "voicing", "tension", "mouth_opening",
            "shift_mouth_opening",
        };

        static readonly AcousticRetakeStateCache states = new(StateCacheCapacity);
        static readonly object forceLock = new();
        static readonly object phraseIndexLock = new();
        static readonly Dictionary<(int position, int end), ForceAcousticRetakeRequest> pendingForce = new();

        readonly record struct ForceAcousticRetakeRequest(IReadOnlyCollection<int> SelectedAbsoluteNotePositions, uint NoiseNonce);

        /// <summary>Undo snapshot for one phrase's acoustic-retake cache entry.</summary>
        public readonly struct PhraseStateSnapshot {
            public readonly int PhrasePosition;
            public readonly int PhraseEnd;
            public readonly ulong? Key;
            public readonly AcousticRetakeState? State;

            public PhraseStateSnapshot(int phrasePosition, int phraseEnd, ulong? key, AcousticRetakeState? state) {
                PhrasePosition = phrasePosition;
                PhraseEnd = phraseEnd;
                Key = key;
                State = state;
            }
        }

        public static bool Supports(InferenceSession session) =>
            session.InputNames.Contains("retake") && session.InputNames.Contains("gt_mel");

        public static bool Supports(InferenceSession session, DsConfig _) =>
            Supports(session);

        /// <summary>True when the track singer is DiffSinger and acoustic ONNX has retake + gt_mel.</summary>
        public static bool Supports(USinger? singer) {
            if (singer is not DiffSingerSinger dsSinger || !dsSinger.Found) {
                return false;
            }
            try {
                return dsSinger.SupportsAcousticRetake;
            } catch (Exception) {
                return false;
            }
        }

        // 不在缓存锁内执行调用方的迭代器；撤销命令已持有数组时直接使用。
        static T[] MaterializeBatch<T>(IEnumerable<T> source) => source as T[] ?? source.ToArray();

        /// <summary>
        /// Queue an explicit acoustic retake for phrases overlapping the selected notes.
        /// Consumed on the next acoustic render of each phrase.
        /// </summary>
        public static void QueueForceRetake(
            IEnumerable<(int position, int end)> phraseBounds,
            IEnumerable<int> selectedAbsoluteNotePositions,
            uint? noiseNonce = null) {
            var notes = selectedAbsoluteNotePositions.ToHashSet();
            if (notes.Count == 0) {
                return;
            }
            uint nonce = noiseNonce is > 0
                ? noiseNonce.Value
                : (uint)Random.Shared.Next(1, int.MaxValue);
            // 本批次私有的选区只读共享，不按乐句重复复制整个选区。
            var request = new ForceAcousticRetakeRequest(notes, nonce);
            var batch = MaterializeBatch(phraseBounds);
            lock (forceLock) {
                foreach (var bounds in batch) {
                    pendingForce[bounds] = request;
                }
            }
        }

        public static void ClearPendingForceRetake(IEnumerable<(int position, int end)> phraseBounds) {
            var batch = MaterializeBatch(phraseBounds);
            lock (forceLock) {
                foreach (var bounds in batch) {
                    pendingForce.Remove(bounds);
                }
            }
        }

        public static PhraseStateSnapshot[] SnapshotPhraseStates(
            IEnumerable<(int position, int end)> phraseBounds) {
            var batch = MaterializeBatch(phraseBounds);
            var snapshots = new PhraseStateSnapshot[batch.Length];
            lock (phraseIndexLock) {
                for (int i = 0; i < batch.Length; i++) {
                    var (position, end) = batch[i];
                    snapshots[i] = states.TryGetPhraseKey(batch[i], out var key) && states.TryGetValue(key, out var state)
                        ? new PhraseStateSnapshot(position, end, key, state)
                        : new PhraseStateSnapshot(position, end, null, null);
                }
            }
            return snapshots;
        }

        public static void RestorePhraseStates(IEnumerable<PhraseStateSnapshot> snapshots) {
            var batch = MaterializeBatch(snapshots);
            lock (phraseIndexLock) {
                foreach (var snap in batch) {
                    var bounds = (snap.PhrasePosition, snap.PhraseEnd);
                    if (snap.Key is ulong key && snap.State != null) {
                        states.Set(key, snap.State, bounds);
                    } else if (states.TryGetPhraseKey(bounds, out var existingKey)) {
                        states.Remove(existingKey);
                    }
                }
            }
        }

        /// <summary>
        /// Whether an explicit acoustic retake is queued for this phrase (does not consume).
        /// Used to bypass on-disk wav cache so retake always re-runs the acoustic model.
        /// </summary>
        public static bool HasPendingForceRetake(RenderPhrase phrase) {
            lock (forceLock) {
                return pendingForce.ContainsKey((phrase.position, phrase.end));
            }
        }

        /// <summary>
        /// If a force-retake was queued for this phrase, build a padded frame mask and noise nonce.
        /// </summary>
        public static bool TryConsumeForceRetake(
            RenderPhrase phrase,
            IReadOnlyList<int> paddedDurations,
            int totalFrames,
            float frameMs,
            out bool[] mask,
            out uint noiseNonce) {
            mask = Array.Empty<bool>();
            noiseNonce = 0;
            ForceAcousticRetakeRequest req;
            lock (forceLock) {
                if (!pendingForce.Remove((phrase.position, phrase.end), out req)) {
                    return false;
                }
            }
            noiseNonce = req.NoiseNonce;
            var noteRelative = new int[phrase.notes.Length];
            for (int i = 0; i < phrase.notes.Length; i++) {
                noteRelative[i] = phrase.notes[i].position;
            }
            var noteIndexes = DiffSingerRetake.MapSelectedPositionsToNoteIndexes(
                phrase.position, noteRelative, req.SelectedAbsoluteNotePositions);
            if (noteIndexes.Count == 0 || noteIndexes.Count >= phrase.notes.Length) {
                mask = Enumerable.Repeat(true, totalFrames).ToArray();
            } else {
                mask = BuildNoteFrameMask(phrase, paddedDurations, noteIndexes, totalFrames, frameMs);
                int pad = Math.Max(1, (int)Math.Round(PadMs / Math.Max(frameMs, 1e-3f)));
                mask = PadMask(mask, pad);
            }
            return true;
        }

        static bool[] BuildNoteFrameMask(
            RenderPhrase phrase,
            IReadOnlyList<int> paddedDurations,
            ISet<int> selectedNoteIndexes,
            int totalFrames,
            float frameMs) {
            var mask = new bool[totalFrames];
            var segments = DiffSingerUtils.PaddedSegments(
                phrase, frameMs, DiffSingerUtils.headFrames, DiffSingerUtils.tailFrames);
            if (paddedDurations.Count != segments.Count) {
                Array.Fill(mask, true);
                return mask;
            }
            int frame = 0;
            for (int i = 0; i < segments.Count; i++) {
                int dur = Math.Max(0, paddedDurations[i]);
                if (segments[i].PhoneIndex >= 0) {
                    int noteIdx = FindNoteIndex(phrase, phrase.phones[segments[i].PhoneIndex]);
                    bool retake = noteIdx >= 0 && selectedNoteIndexes.Contains(noteIdx);
                    for (int f = 0; f < dur; f++) {
                        int fi = frame + f;
                        if (fi >= 0 && fi < totalFrames) {
                            mask[fi] = retake;
                        }
                    }
                }
                frame += dur;
            }
            return mask;
        }

        static int FindNoteIndex(RenderPhrase phrase, RenderPhone phone) {
            for (int i = 0; i < phrase.notes.Length; i++) {
                var note = phrase.notes[i];
                if (phone.position >= note.position && phone.position < note.end) {
                    return i;
                }
            }
            // Fallback: nearest note by start tick.
            int best = -1;
            int bestDist = int.MaxValue;
            for (int i = 0; i < phrase.notes.Length; i++) {
                int dist = Math.Abs(phrase.notes[i].position - phone.position);
                if (dist < bestDist) {
                    bestDist = dist;
                    best = i;
                }
            }
            return best;
        }

        public static ulong BuildScopeKey(
            ulong acousticHash,
            IEnumerable<NamedOnnxValue> inputs,
            int phrasePosition,
            int phraseEnd, long[]? tokensB = null, float[]? blend = null, ulong vocoderHash = 0) {
            var stable = inputs.Where(v => StableInputNames.Contains(v.Name)).ToList();
            // 相同 A 音素、不同 B 音素/权重不能复用旧谱，换声码器也不能沿用旧 PCM。
            if (tokensB != null) stable.Add(NamedOnnxValue.CreateFromTensor("tokens_b", new DenseTensor<long>(tokensB, [tokensB.Length])));
            if (blend != null) stable.Add(NamedOnnxValue.CreateFromTensor("blend", new DenseTensor<float>(blend, [blend.Length])));
            if (vocoderHash != 0) stable.Add(NamedOnnxValue.CreateFromTensor("vocoder", new DenseTensor<ulong>(new[] { vocoderHash }, [1])));
            var baseHash = new DiffSingerCache(acousticHash, stable).Hash;
            return DiffSingerVariancePatch.BuildStateKey(baseHash, phrasePosition, phraseEnd);
        }

        public static Dictionary<string, float[]> CaptureConditions(IEnumerable<NamedOnnxValue> inputs) {
            var result = new Dictionary<string, float[]>(StringComparer.Ordinal);
            foreach (var input in inputs) {
                if (ConditionInputNames.Contains(input.Name) && input.Value is Tensor<float> values) {
                    // 输入为本句私有的托管张量，构造后只读；不要再按元素枚举大块音色向量。
                    result[input.Name] = DiffSingerInference.ManagedValues(values);
                }
            }
            return result;
        }

        public static bool TryGetState(ulong key, out AcousticRetakeState state) {
            lock (phraseIndexLock) return states.TryGetValue(key, out state);
        }

        public static void SetState(ulong key, AcousticRetakeState state, int phrasePosition, int phraseEnd) {
            lock (phraseIndexLock) {
                states.Set(key, state, (phrasePosition, phraseEnd));
            }
        }

        /// <summary>
        /// Builds a padded frame mask. Returns null when layout is incompatible (caller should full-retake).
        /// Returns all-false when nothing changed (caller may reuse previous mel/samples).
        /// </summary>
        public static bool[]? BuildRetakeMask(
            AcousticRetakeState previous,
            Dictionary<string, float[]> currentConditions,
            int totalFrames,
            float frameMs) {
            if (totalFrames <= 0 || previous.totalFrames != totalFrames ||
                Math.Abs(previous.frameMs - frameMs) > 1e-4f ||
                previous.conditions.Count != currentConditions.Count) {
                return null;
            }

            // 标量曲线和多通道音色向量共用一个掩码，不为每个条件分配整句的临时数组。
            var mask = new bool[totalFrames];
            foreach (var (name, current) in currentConditions) {
                if (!previous.conditions.TryGetValue(name, out var prev) || prev.Length != current.Length ||
                    current.Length == 0 || current.Length % totalFrames != 0) {
                    return null;
                }
                int stride = current.Length / totalFrames;
                for (int frame = 0; frame < totalFrames; frame++) {
                    if (mask[frame]) continue;
                    int start = frame * stride;
                    for (int i = start; i < start + stride; i++) {
                        if (Math.Abs(prev[i] - current[i]) > ConditionEpsilon) {
                            mask[frame] = true;
                            break;
                        }
                    }
                }
            }

            if (!mask.AsSpan().Contains(true)) {
                return mask;
            }

            int pad = Math.Max(1, (int)Math.Round(PadMs / Math.Max(frameMs, 1e-3f)));
            mask = PadMask(mask, pad);

            int changed = mask.Count(x => x);
            if (changed >= (int)Math.Ceiling(totalFrames * FullRetakeFraction)) {
                Array.Fill(mask, true);
            }
            return mask;
        }

        internal static bool[] PadMask(IReadOnlyList<bool> mask, int pad) {
            if (pad <= 0) {
                return mask.ToArray();
            }
            var result = new bool[mask.Count];
            // 相邻扩展区常重叠，只填尚未覆盖的部分；始终从原掩码判断，避免二次扩展。
            int coveredEnd = 0;
            for (int i = 0; i < mask.Count && coveredEnd < mask.Count; i++) {
                if (!mask[i]) continue;
                int start = Math.Max(coveredEnd, i - pad);
                coveredEnd = i + 1 + Math.Min(pad, mask.Count - i - 1);
                result.AsSpan(start, coveredEnd - start).Fill(true);
            }
            return result;
        }

        /// <summary>
        /// Merges contiguous retake frames into half-open sample ranges [start, end).
        /// The last frame group extends to <paramref name="sampleCount"/>.
        /// </summary>
        public static List<(int start, int end)> FramesToSampleRanges(
            IReadOnlyList<bool> frameMask,
            int hopSize,
            int sampleCount) {
            var ranges = new List<(int start, int end)>();
            if (hopSize <= 0 || sampleCount <= 0 || frameMask.Count == 0) {
                return ranges;
            }
            int t = 0;
            while (t < frameMask.Count) {
                if (!frameMask[t]) {
                    t++;
                    continue;
                }
                int t0 = t;
                while (t < frameMask.Count && frameMask[t]) {
                    t++;
                }
                int start = Math.Min(t0 * hopSize, sampleCount);
                int end = t >= frameMask.Count
                    ? sampleCount
                    : Math.Min(t * hopSize, sampleCount);
                if (end > start) {
                    ranges.Add((start, end));
                }
            }
            return ranges;
        }

        /// <summary>
        /// Keep previous samples outside the retake mask; use predicted inside,
        /// with an equal-power cosine crossfade centered on range boundaries
        /// (extends into keep so the splice is not a hard cut).
        /// </summary>
        public static float[] HardComposeSamples(
            float[] previous,
            float[] predicted,
            IReadOnlyList<bool> frameMask,
            int hopSize,
            int crossfadeSamples) {
            if (previous.Length != predicted.Length ||
                hopSize <= 0 ||
                frameMask.Count == 0) {
                return (float[])predicted.Clone();
            }
            if (!frameMask.Any(x => x)) {
                return (float[])previous.Clone();
            }
            if (frameMask.All(x => x)) {
                return (float[])predicted.Clone();
            }

            var result = (float[])previous.Clone();
            int fade = Math.Max(0, crossfadeSamples);
            foreach (var (start, end) in FramesToSampleRanges(frameMask, hopSize, predicted.Length)) {
                ApplyPredictedRangeWithCrossfade(result, predicted, start, end, fade);
            }
            return result;
        }

        public static int DefaultCrossfadeSamples(int hopSize, int sampleRate = 44100) {
            int fromMs = Math.Max(1, (int)Math.Round(Math.Max(1, sampleRate) * SampleCrossfadeMs / 1000.0));
            // At least two hops so the fade covers a meaningful spectral window.
            return Math.Max(fromMs, Math.Max(1, hopSize) * 2);
        }

        /// <summary>
        /// Equal-power weight for predicted in [0,1]: sin(π/2 · t).
        /// </summary>
        internal static float EqualPowerIn(float t) {
            t = Math.Clamp(t, 0f, 1f);
            return MathF.Sin(t * (MathF.PI * 0.5f));
        }

        static void ApplyPredictedRangeWithCrossfade(
            float[] dest,
            float[] predicted,
            int start,
            int end,
            int fade) {
            if (end <= start) {
                return;
            }
            int edge = Math.Max(0, fade);
            int blendStart = Math.Max(0, start - edge);
            int blendEnd = Math.Min(dest.Length, end + edge);
            float denom = Math.Max(1f, 2f * edge);

            for (int i = blendStart; i < blendEnd; i++) {
                float left;
                float right;
                if (edge == 0) {
                    left = i >= start ? 1f : 0f;
                    right = i < end ? 1f : 0f;
                } else {
                    // Soft gate: 0 at start-edge / end+edge, ~1 across the interior.
                    left = (i - (start - edge)) / denom;
                    right = ((end + edge) - i) / denom;
                }
                float t = Math.Min(Math.Clamp(left, 0f, 1f), Math.Clamp(right, 0f, 1f));
                float w = edge == 0 ? t : EqualPowerIn(t);
                float wPrev = MathF.Sqrt(Math.Max(0f, 1f - w * w));
                dest[i] = dest[i] * wPrev + predicted[i] * w;
            }
        }

        public static Tensor<float> RestoreMel(AcousticRetakeState state) {
            return new DenseTensor<float>((float[])state.mel.Clone(), state.melDims);
        }

        public static AcousticRetakeState CaptureState(
            Dictionary<string, float[]> conditions,
            Tensor<float> mel,
            int totalFrames,
            int melBins,
            float frameMs,
            float[]? rawSamples = null,
            int sampleRate = 0,
            int hopSize = 0,
            ulong vocoderF0Hash = 0) {
            // 调用方在声码器结束后移交本句独占的 melForState；若要换底，渲染器已先留出变换前副本。
            // ManagedValues 对切片及原生缓冲会复制；这里不能把后续仍要写入的 rawSamples 一并接管。
            return new AcousticRetakeState(
                conditions,
                DiffSingerInference.ManagedValues(mel),
                mel.Dimensions.ToArray(),
                totalFrames,
                melBins,
                frameMs,
                rawSamples,
                sampleRate,
                hopSize,
                vocoderF0Hash,
                takeMelOwnership: true,
                takeConditionOwnership: true);
        }

        public static ulong HashVocoderF0(float[]? f0) {
            if (f0 == null || f0.Length == 0) {
                return 0;
            }
            return XXH64.DigestOf(System.Runtime.InteropServices.MemoryMarshal.AsBytes(f0.AsSpan()));
        }

        /// <summary>
        /// Keep previous mel where retake is false; use predicted where true.
        /// Expected layout: [1, T, mel_bins].
        /// </summary>
        public static Tensor<float> HardComposeMel(
            Tensor<float> previous,
            Tensor<float> predicted,
            IReadOnlyList<bool> frameMask) {
            if (!IsMelLayoutCompatible(previous, predicted, frameMask.Count)) {
                return predicted.Clone();
            }
            int tFrames = previous.Dimensions[1];
            int bins = previous.Dimensions[2];
            if (previous is DenseTensor<float> prior && predicted is DenseTensor<float> next &&
                    !prior.IsReversedStride && !next.IsReversedStride) {
                // 每段只从对应来源复制一次，不先克隆整份旧谱再覆盖重录区。
                var data = GC.AllocateUninitializedArray<float>(checked(tFrames * bins));
                for (int t = 0; t < tFrames; t++) {
                    int start = t;
                    bool retake = frameMask[start];
                    while (t + 1 < tFrames && frameMask[t + 1] == retake) ++t;
                    int index = start * bins;
                    var source = retake ? next : prior;
                    source.Buffer.Span.Slice(index, (t - start + 1) * bins).CopyTo(data.AsSpan(index));
                }
                return new DenseTensor<float>(data, previous.Dimensions);
            }
            var result = previous.Clone();
            for (int t = 0; t < tFrames; t++) {
                if (!frameMask[t]) {
                    continue;
                }
                for (int c = 0; c < bins; c++) {
                    result[0, t, c] = predicted[0, t, c];
                }
            }
            return result;
        }

        public static bool IsMelLayoutCompatible(
            Tensor<float> previous,
            Tensor<float> predicted,
            int frameCount) {
            return previous.Dimensions.Length == 3 &&
                predicted.Dimensions.Length == 3 &&
                previous.Dimensions[0] == 1 &&
                predicted.Dimensions[0] == 1 &&
                previous.Dimensions[1] == frameCount &&
                predicted.Dimensions[1] == frameCount &&
                previous.Dimensions[2] == predicted.Dimensions[2] &&
                previous.Dimensions[2] > 0;
        }

        public static bool IsMelCompatibleWithState(AcousticRetakeState state, Tensor<float> mel) {
            return mel.Dimensions.Length == 3 &&
                mel.Dimensions[0] == 1 &&
                mel.Dimensions[1] == state.totalFrames &&
                mel.Dimensions[2] == state.melBins &&
                state.melDims.Length == 3 &&
                state.melDims[1] == state.totalFrames &&
                state.melDims[2] == state.melBins;
        }
    }

    /// <summary>Public entry points for acoustic retake (UI / batch edits outside this assembly).</summary>
    public static class DiffSingerAcousticRetakeApi {
        /// <summary>Menu hint only. Never wait for inference or load a model to open a menu.</summary>
        public static bool CanOffer(USinger? singer) =>
            singer is DiffSingerSinger { Found: true } ds &&
            (ds.KnownAcousticRetakeSupport ?? ds.dsConfig.useAcousticRetake);

        public static bool Supports(USinger? singer) =>
            DiffSingerAcousticRetake.Supports(singer);

        public static void QueueForceRetake(
            IEnumerable<(int position, int end)> phraseBounds,
            IEnumerable<int> selectedAbsoluteNotePositions) =>
            DiffSingerAcousticRetake.QueueForceRetake(phraseBounds, selectedAbsoluteNotePositions);
    }
}
