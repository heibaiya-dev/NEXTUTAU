using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace OpenUtau.Core.Render {
    /// <summary>Per-phrase rendered audio used for incremental piano-roll waveform display.</summary>
    public static class PhraseWaveformCache {
        public const double FadeDurationMs = 220;
        const double SameSlotPosEpsilonMs = 1.0;

        public readonly struct Entry {
            public readonly int TrackNo;
            public readonly double PosMs;
            /// <summary>Play-seed samples (authoritative audio).</summary>
            public readonly float[] Samples;
            /// <summary>Piano-roll display samples (may be locally composed).</summary>
            public readonly float[] WaveformSamples;
            public readonly DateTime RenderTime;
            public readonly DateTime? FadeOutSince;

            internal Entry(CacheEntry entry) {
                TrackNo = entry.TrackNo;
                PosMs = entry.PosMs;
                Samples = entry.Samples;
                WaveformSamples = entry.WaveformSamples ?? entry.Samples;
                RenderTime = entry.RenderTime;
                FadeOutSince = entry.FadeOutSince;
            }
        }

        public readonly struct RenderingRange {
            public readonly int TrackNo;
            public readonly ulong PhraseHash;
            public readonly double StartMs;
            public readonly double EndMs;

            public RenderingRange(int trackNo, ulong phraseHash, double startMs, double endMs) {
                TrackNo = trackNo;
                PhraseHash = phraseHash;
                StartMs = startMs;
                EndMs = endMs;
            }
        }

        sealed class RenderingEntry {
            public int TrackNo;
            public ulong PhraseHash;
            public MixPlanner.RenderTicket? Owner;
            public required List<(double startMs, double endMs)> Ranges;
        }

        internal sealed class CacheEntry {
            public int TrackNo;
            public double PosMs;
            public float[] Samples = Array.Empty<float>();
            public volatile float[]? WaveformSamples;
            public bool DisplayMasked;
            public DateTime RenderTime;
            private long fadeTicks;
            public DateTime? FadeOutSince {
                get {
                    long ticks = Volatile.Read(ref fadeTicks);
                    return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Local);
                }
                set => Volatile.Write(ref fadeTicks, value?.Ticks ?? 0);
            }
        }

        static readonly ConcurrentDictionary<ulong, CacheEntry> entries = new();
        static readonly ConcurrentDictionary<ulong, RenderingEntry> rendering = new();
        // 同一时刻可能有多条待替换的乐句。按轨道与时间分桶只检查相邻桶，精确判断仍用毫秒差。
        static readonly Dictionary<(int track, long bucket), HashSet<ulong>> positions = [];
        static readonly HashSet<ulong> fading = [];

        static long Bucket(double ms) => (long)Math.Floor(ms / (2 * SameSlotPosEpsilonMs));

        /// <summary>位置索引和缓存始终在同一把写锁内更新，读波形无需持锁。</summary>
        static bool RemoveEntry(ulong key) {
            if (!entries.TryRemove(key, out var entry)) return false;
            var bin = (entry.TrackNo, Bucket(entry.PosMs));
            if (positions.TryGetValue(bin, out var keys)) {
                keys.Remove(key);
                if (keys.Count == 0) positions.Remove(bin);
            }
            fading.Remove(key);
            return true;
        }

        public static event Action? Changed;

        public static void Clear() => Clear(null);

        internal static void Clear(MixPlanner? playback) {
            lock (positions) {
                // A replacement worker may start as soon as EvictAll returns.
                // Its waveform must land after, not inside, this clear.
                playback?.EvictAll();
                entries.Clear();
                positions.Clear();
                fading.Clear();
                rendering.Clear();
            }
            Changed?.Invoke();
        }

        public static bool Remove(ulong phraseHash) {
            bool changed;
            lock (positions) {
                changed = RemoveEntry(phraseHash);
                changed |= rendering.TryRemove(phraseHash, out _);
            }
            if (changed) Changed?.Invoke();
            return changed;
        }

        /// <summary>
        /// Mark absolute-ms ranges as currently rendering (waveform placeholder animation).
        /// Does not replace ranges already marked for this phrase (e.g. retake holes).
        /// </summary>
        public static void MarkRendering(int trackNo, ulong phraseHash,
                IEnumerable<(double startMs, double endMs)> absoluteRanges) =>
            MarkRendering(trackNo, phraseHash, absoluteRanges, null);

        internal static void MarkRendering(int trackNo, ulong phraseHash,
                IEnumerable<(double startMs, double endMs)> absoluteRanges, MixPlanner.RenderTicket? ticket) {
            var ranges = MergeRanges(absoluteRanges);
            lock (positions) {
                if (ticket is { IsCurrent: false }) return;
                if (rendering.TryGetValue(phraseHash, out var existing)) {
                    existing.Owner = ticket; // Keep retake holes when another pass takes over.
                } else if (ranges.Count > 0) {
                    rendering[phraseHash] = new RenderingEntry {
                        TrackNo = trackNo, PhraseHash = phraseHash, Ranges = ranges, Owner = ticket,
                    };
                } else {
                    return;
                }
            }
            Changed?.Invoke();
        }

        /// <summary>
        /// Replace rendering ranges for a phrase (used when clearing display for retake).
        /// Overlapping / adjacent note holes are merged into contiguous spans.
        /// </summary>
        public static void SetRendering(
            int trackNo,
            ulong phraseHash,
            IEnumerable<(double startMs, double endMs)> absoluteRanges) {
            var ranges = MergeRanges(absoluteRanges);
            if (ranges.Count == 0) {
                ClearRendering(phraseHash);
                return;
            }
            rendering[phraseHash] = new RenderingEntry {
                TrackNo = trackNo,
                PhraseHash = phraseHash,
                Ranges = ranges,
            };
            Changed?.Invoke();
        }

        public static bool ClearRendering(ulong phraseHash) => ClearRendering(phraseHash, null);

        internal static bool ClearRendering(ulong phraseHash, MixPlanner.RenderTicket? ticket) {
            lock (positions) {
                if (!rendering.TryGetValue(phraseHash, out var entry) ||
                        (ticket != null && entry.Owner != ticket) ||
                        !rendering.TryRemove(new KeyValuePair<ulong, RenderingEntry>(phraseHash, entry))) return false;
            }
            Changed?.Invoke();
            return true;
        }

        public static bool HasRendering(int trackNo) {
            foreach (var pair in rendering)
                if (pair.Value.TrackNo == trackNo) return true;
            return false;
        }

        public static IReadOnlyList<RenderingRange> GetRenderingRanges(int trackNo) {
            if (rendering.IsEmpty) return Array.Empty<RenderingRange>();
            var list = new List<RenderingRange>();
            foreach (var pair in rendering) {
                var entry = pair.Value;
                if (entry.TrackNo != trackNo) {
                    continue;
                }
                foreach (var (startMs, endMs) in entry.Ranges) {
                    list.Add(new RenderingRange(entry.TrackNo, entry.PhraseHash, startMs, endMs));
                }
            }
            // Merge across phrases on the same track so contiguous retake holes
            // draw as one animation band.
            return MergeRenderingRanges(list);
        }

        /// <summary>
        /// Merge overlapping or touching absolute-ms ranges (pad gap ≤ 1 ms).
        /// </summary>
        static List<(double startMs, double endMs)> MergeRanges(
            IEnumerable<(double startMs, double endMs)> absoluteRanges) {
            const double gapMs = 1.0;
            // MarkRendering normally supplies one phrase. Only retake holes need sorting.
            var ranges = new List<(double startMs, double endMs)>(1);
            foreach (var range in absoluteRanges) {
                if (range.endMs > range.startMs) ranges.Add(range);
            }
            if (ranges.Count <= 1) return ranges;
            ranges.Sort(static (a, b) => a.startMs.CompareTo(b.startMs));
            int last = 0;
            for (int i = 1; i < ranges.Count; i++) {
                var current = ranges[last];
                var next = ranges[i];
                if (next.startMs <= current.endMs + gapMs) {
                    ranges[last] = (current.startMs, Math.Max(current.endMs, next.endMs));
                } else {
                    ranges[++last] = next;
                }
            }
            ranges.RemoveRange(last + 1, ranges.Count - last - 1);
            return ranges;
        }

        static IReadOnlyList<RenderingRange> MergeRenderingRanges(
            List<RenderingRange> ranges) {
            if (ranges.Count <= 1) {
                return ranges;
            }
            const double gapMs = 1.0;
            // Keep the first phrase hash for equal starts; reuse the private result list.
            var sorted = ranges.OrderBy(r => r.StartMs).ToArray();
            ranges.Clear();
            var cur = sorted[0];
            for (int i = 1; i < sorted.Length; i++) {
                var next = sorted[i];
                if (next.StartMs <= cur.EndMs + gapMs) {
                    cur = new RenderingRange(
                        cur.TrackNo,
                        cur.PhraseHash,
                        cur.StartMs,
                        Math.Max(cur.EndMs, next.EndMs));
                } else {
                    ranges.Add(cur);
                    cur = next;
                }
            }
            ranges.Add(cur);
            return ranges;
        }

        /// <summary>
        /// Zero piano-roll display samples over absolute-ms ranges, keeping the rest
        /// of the phrase visible (e.g. during acoustic retake of selected notes).
        /// Does not drop the entry or touch play-seed <see cref="CacheEntry.Samples"/>.
        /// </summary>
        public static bool ClearDisplayRanges(
            ulong phraseHash,
            IEnumerable<(double startMs, double endMs)> absoluteRanges) {
            lock (positions) {
                if (!entries.TryGetValue(phraseHash, out var entry)) {
                    return false;
                }
                float[] source = entry.WaveformSamples ?? entry.Samples;
                if (source.Length == 0) {
                    return false;
                }
                float[]? display = null;
                foreach (var (startMs, endMs) in absoluteRanges) {
                    if (!(endMs > startMs)) {
                        continue;
                    }
                    int start = (int)Math.Floor((startMs - entry.PosMs) * 44100.0 / 1000.0);
                    int end = (int)Math.Ceiling((endMs - entry.PosMs) * 44100.0 / 1000.0);
                    start = Math.Clamp(start, 0, source.Length);
                    end = Math.Clamp(end, 0, source.Length);
                    if (end > start) {
                        display ??= (float[])source.Clone();
                        Array.Clear(display, start, end - start);
                    }
                }
                if (display == null) {
                    return false;
                }
                entry.WaveformSamples = display;
                entry.DisplayMasked = true;
            }
            Changed?.Invoke();
            return true;
        }

        /// <summary>Zero the entire piano-roll display buffer for a phrase.</summary>
        public static bool ClearDisplayAll(ulong phraseHash) {
            lock (positions) {
                if (!entries.TryGetValue(phraseHash, out var entry)) {
                    return false;
                }
                float[] source = entry.WaveformSamples ?? entry.Samples;
                if (source.Length == 0) {
                    return false;
                }
                entry.WaveformSamples = new float[source.Length];
                entry.DisplayMasked = true;
            }
            Changed?.Invoke();
            return true;
        }

        public static bool TryGet(ulong phraseHash, out Entry entry) {
            if (entries.TryGetValue(phraseHash, out var cached)) {
                entry = new Entry(cached);
                return true;
            }
            entry = default;
            return false;
        }

        /// <summary>
        /// Drop phrases no longer in the layout. Same-slot predecessors (same PosMs)
        /// are left for <see cref="Put"/> to replace without a full-phrase fade.
        /// </summary>
        public static void RemoveStaleForTrack(int trackNo, IEnumerable<ulong> keepHashes) {
            RemoveStaleForTrack(trackNo, keepHashes.Select(hash => (hash, double.NaN)));
        }

        public static void RemoveStaleForTrack(int trackNo, IEnumerable<(ulong hash, double posMs)> keepSlots) =>
            RemoveStaleForTrack(trackNo, keepSlots, null);

        internal static void RemoveStaleForTrack(int trackNo,
                IEnumerable<(ulong hash, double posMs)> keepSlots, Func<bool>? isCurrent) {
            var keep = new HashSet<ulong>();
            var keepPositions = new List<double>();
            foreach (var slot in keepSlots) {
                keep.Add(slot.hash);
                if (double.IsFinite(slot.posMs)) keepPositions.Add(slot.posMs);
            }
            keepPositions.Sort();
            bool anyChanged = false;
            lock (positions) {
                if (isCurrent?.Invoke() == false) return;
                DateTime now = DateTime.Now;
                foreach (var pair in entries) {
                    if (pair.Value.TrackNo != trackNo || keep.Contains(pair.Key) || fading.Contains(pair.Key)) continue;
                    double pos = pair.Value.PosMs;
                    int i = keepPositions.BinarySearch(pos);
                    if (i >= 0) continue;
                    i = ~i;
                    if ((i > 0 && pos - keepPositions[i - 1] <= SameSlotPosEpsilonMs) ||
                        (i < keepPositions.Count && keepPositions[i] - pos <= SameSlotPosEpsilonMs)) continue;
                    pair.Value.FadeOutSince = now;
                    fading.Add(pair.Key);
                    anyChanged = true;
                }
            }
            if (PurgeCompletedFadeOuts()) {
                anyChanged = true;
            }
            if (anyChanged) {
                Changed?.Invoke();
            }
        }

        public static void Put(int trackNo, ulong phraseHash, double posMs, float[] samples) {
            Put(trackNo, phraseHash, posMs, samples, waveformSamples: null);
        }

        /// <summary>
        /// Store phrase audio. When a same-slot entry exists (track + pos + length),
        /// replaces it without fade-out/fade-in. Returns whether the piano-roll
        /// display buffer changed (false on replay wav-cache hits that only refresh play samples).
        /// </summary>
        public static bool Put(
            int trackNo,
            ulong phraseHash,
            double posMs,
            float[] samples,
            float[]? waveformSamples) => Put(trackNo, phraseHash, posMs, samples, waveformSamples, null);

        internal static bool Put(int trackNo, ulong phraseHash, double posMs, float[] samples,
                float[]? waveformSamples, MixPlanner.RenderTicket? ticket) {
            bool changed;
            lock (positions) {
                if (ticket is { IsCurrent: false }) return false;
                changed = Store(trackNo, phraseHash, posMs, samples, waveformSamples);
            }
            if (changed) Changed?.Invoke();
            return changed;
        }

        private static bool Store(int trackNo, ulong key, double posMs, float[] samples, float[]? waveformSamples) {
            DateTime now = DateTime.Now;
            DateTime renderTime = now;
            bool continuity = false;
            CacheEntry? replay = null;
            long bucket = Bucket(posMs);
            for (int offset = -1; offset <= 1; offset++) {
                if (!positions.TryGetValue((trackNo, bucket + offset), out var keys)) continue;
                foreach (var other in keys.ToArray()) {
                    if (!entries.TryGetValue(other, out var entry) ||
                        Math.Abs(entry.PosMs - posMs) > SameSlotPosEpsilonMs) continue;
                    if (entry.Samples.Length == samples.Length) {
                        continuity = true;
                        // A matching slot preserves the fade, but only the same unmasked phrase can replay its display.
                        if (other == key && !entry.DisplayMasked) replay = entry;
                        renderTime = (now - entry.RenderTime).TotalMilliseconds >= FadeDurationMs
                            ? now.AddMilliseconds(-FadeDurationMs - 1)
                            : entry.RenderTime;
                    }
                    if (other == key) continue;
                    RemoveEntry(other);
                    rendering.TryRemove(other, out _);
                }
            }

            float[]? storedWave;
            bool visualChanged;
            if (waveformSamples != null && !ReferenceEquals(waveformSamples, samples)) {
                // Explicit display buffer (e.g. DiffSinger local retake HardCompose).
                storedWave = waveformSamples;
                visualChanged = true;
            } else if (waveformSamples == null &&
                       replay?.WaveformSamples is { } composed && composed.Length == samples.Length) {
                // Replay / wav-cache hit: keep the composed display so the wave doesn't flash again.
                storedWave = composed;
                visualChanged = false;
            } else {
                // A temporary retake mask must not survive a completed full render.
                storedWave = null;
                visualChanged = replay == null || replay.WaveformSamples != null;
            }

            var bin = (trackNo, bucket);
            if (entries.TryGetValue(key, out var old) && (old.TrackNo, Bucket(old.PosMs)) != bin)
                RemoveEntry(key);
            if (!positions.TryGetValue(bin, out var binKeys)) positions[bin] = binKeys = [];
            binKeys.Add(key);
            fading.Remove(key);
            entries[key] = new CacheEntry {
                TrackNo = trackNo,
                PosMs = posMs,
                Samples = samples,
                WaveformSamples = storedWave,
                DisplayMasked = false,
                RenderTime = continuity ? renderTime : now,
                FadeOutSince = null,
            };
            bool clearedRendering = rendering.TryRemove(key, out _);
            return visualChanged || !continuity || clearedRendering;
        }

        public static IEnumerable<Entry> GetForTrack(int trackNo) {
            PurgeCompletedFadeOuts();
            foreach (var pair in entries) {
                if (pair.Value.TrackNo == trackNo) yield return new Entry(pair.Value);
            }
        }

        public static float GetVisualScale(in Entry entry, ref bool needsAnotherFrame) {
            if (entry.FadeOutSince.HasValue) {
                double fadeOutAge = (DateTime.Now - entry.FadeOutSince.Value).TotalMilliseconds;
                double fadeOutProgress = Math.Clamp(fadeOutAge / FadeDurationMs, 0.0, 1.0);
                if (fadeOutProgress < 1.0) {
                    needsAnotherFrame = true;
                }
                return 1.0f - EaseOutCubic((float)fadeOutProgress);
            }
            double fadeInAge = (DateTime.Now - entry.RenderTime).TotalMilliseconds;
            double fadeInProgress = Math.Clamp(fadeInAge / FadeDurationMs, 0.0, 1.0);
            if (fadeInProgress < 1.0) {
                needsAnotherFrame = true;
            }
            return EaseOutCubic((float)fadeInProgress);
        }

        static bool PurgeCompletedFadeOuts() {
            lock (positions) {
                if (fading.Count == 0) return false;
                DateTime now = DateTime.Now;
                List<ulong>? expired = null;
                foreach (var key in fading) {
                    if (entries.TryGetValue(key, out var entry) && entry.FadeOutSince is DateTime start &&
                        (now - start).TotalMilliseconds >= FadeDurationMs)
                        (expired ??= []).Add(key);
                }
                if (expired == null) return false;
                foreach (var key in expired) {
                    RemoveEntry(key);
                    rendering.TryRemove(key, out _);
                }
                return true;
            }
        }

        static float EaseOutCubic(float t) {
            return 1.0f - (float)Math.Pow(1.0 - t, 3);
        }
    }
}
