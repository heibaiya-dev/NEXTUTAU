using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    /// <summary>
    /// The per-phrase PCM registry and slot publisher for the transport.
    ///
    /// Two lifetimes:
    ///  <b>Cache</b> — document-lifetime, keyed by (part, phraseHash). Feeds the
    ///  waveform canvas / DAW extraction and seeds new sessions, so a pre-rendered
    ///  phrase plays back instantly. phraseHash is <c>RenderPhrase.Hash(true)</c> —
    ///  a content hash — so an edited phrase never hits a stale entry (moving a
    ///  part keeps the same hash, which is correct: rendered pcm does not depend on
    ///  the part's absolute position).
    ///  <b>Session</b> — one playback at a time. <see cref="BeginSession"/> builds
    ///  Pending slots (or Ready, when the cache already holds the pcm); the render
    ///  pass flips slots Ready as it finishes phrases; <see cref="MarkFailed"/> /
    ///  <see cref="EvictPart"/> handle failures and "clear phrase cache".
    ///
    /// Thread model: every mutating method takes a short lock (callers are the
    /// render-setup thread, the render loop, and the UI scheduler). The audio
    /// callback never takes the lock — it reads a single published slot index.
    /// PCM crosses into the planner only as a frozen/owned array.
    /// </summary>
    public sealed class MixPlanner {
        // ==================== cache ====================

        /// <summary>与 GetTrimmedSamples 的采样取整保持一致；变速和移动都可能改变实际帧数。</summary>
        internal sealed record WaveKey(float[] Source, int Rate, int Channels,
            int SkipFrames, int TrimFrames, int FadeInFrames, int FadeOutFrames);

        /// <summary>冻结后的样本及其最新位置。只有伴奏缓存需要保存裁剪参数。</summary>
        internal sealed record CachedPcm(Frozen<float> pcm, double posMs, double durMs, int channels,
            WaveKey? Wave = null) {
            internal LinkedListNode<(UPart part, ulong hash)>? history;
            internal object? RenderStamp { get; init; }
            internal long Bytes => (long)pcm.Buffer.Length * sizeof(float);
        }

        private readonly Dictionary<UPart, Dictionary<ulong, CachedPcm>> cache =
            new Dictionary<UPart, Dictionary<ulong, CachedPcm>>();
        // 一个片段只缓存当前显示布局，底层引用与渲染缓存共享，内容替换时同步失效。
        private readonly Dictionary<UPart, (RenderProjection snapshot, SlotMixSource source)> displaySources = [];
        private long pcmVersion;

        // Only retired voice PCM counts towards this budget. At 44.1 kHz mono
        // the defaults keep about 48 / 190 seconds of recent edits for undo.
        // A count cap also bounds the overhead of silent/empty renders.
        private const int MaxHistoryEntries = 2048;
        private readonly long historyLimit;
        private long historyBytes;
        private readonly LinkedList<(UPart part, ulong hash)> history = new();
        // A build can finish before the first render, or for a temporary project.
        // Remember the full document layout without keeping such parts alive.
        private readonly ConditionalWeakTable<UVoicePart, HashSet<ulong>> currentPhrases = new();
        private HashSet<ulong> nextPhrases = [];

        public MixPlanner() : this((OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? 8L : 32L) << 20) { }

        internal MixPlanner(long historyLimit) {
            ArgumentOutOfRangeException.ThrowIfNegative(historyLimit);
            this.historyLimit = historyLimit;
        }

        private void Promote(CachedPcm entry) {
            if (entry.history == null) return;
            history.Remove(entry.history);
            entry.history = null;
            historyBytes -= entry.Bytes;
        }

        private void Retire(UPart part, ulong hash, CachedPcm entry) {
            if (entry.history != null) return;
            // One unusually long phrase must not expel every smaller undo entry.
            entry.history = entry.Bytes > historyLimit
                ? history.AddFirst((part, hash)) : history.AddLast((part, hash));
            historyBytes += entry.Bytes;
        }

        private void TrimHistory() {
            while (historyBytes > historyLimit || history.Count > MaxHistoryEntries) {
                var (part, hash) = history.First!.Value;
                var entries = cache[part];
                Promote(entries[hash]);
                entries.Remove(hash);
                if (entries.Count == 0) cache.Remove(part);
                displaySources.Remove(part);
                pcmVersion++;
                // Published session slots own the frozen PCM independently.
                // Never replace a playing slot with Pending on history eviction.
            }
        }

        // Called on document changes, never in the audio callback. A playback
        // request may cover only a range, so it cannot describe the full part.
        internal void SetCurrentPhrases(UVoicePart part, IEnumerable<ulong> hashes) {
            lock (lockObj) {
                completeParts.Remove(part);
                nextPhrases.Clear();
                nextPhrases.UnionWith(hashes);
                currentPhrases.TryGetValue(part, out var previous);
                if (cache.TryGetValue(part, out var entries)) {
                    // Only visit the two layouts, not the accumulated edit history.
                    IEnumerable<ulong> oldHashes = previous != null ? previous : entries.Keys;
                    foreach (var hash in oldHashes) {
                        if (!nextPhrases.Contains(hash) && entries.TryGetValue(hash, out var old)) Retire(part, hash, old);
                    }
                    foreach (var hash in nextPhrases) {
                        if (entries.TryGetValue(hash, out var entry)) Promote(entry);
                    }
                }
                currentPhrases.AddOrUpdate(part, nextPhrases);
                nextPhrases = previous ?? [];
                // Reclaim the entire undo target before trimming the old version.
                TrimHistory();
            }
        }

        // ==================== session ====================

        /// <summary>
        /// One PCM placement in the session. The spec list order within a track is
        /// the mix order (part order, then phrase order). Wave parts use PhraseHash 0.
        /// </summary>
        public readonly struct SlotSpec {
            public readonly UPart Part;
            public readonly int TrackNo;
            public readonly ulong PhraseHash;
            public readonly double OffsetMs;
            public readonly double EstimatedLengthMs;
            public readonly int Channels;
            internal readonly CachedPcm? PreparedWave;

            public SlotSpec(UPart part, int trackNo, ulong phraseHash,
                    double offsetMs, double estimatedLengthMs, int channels) {
                Part = part;
                TrackNo = trackNo;
                PhraseHash = phraseHash;
                OffsetMs = offsetMs;
                EstimatedLengthMs = estimatedLengthMs;
                Channels = channels;
                PreparedWave = null;
            }

            internal SlotSpec(UWavePart part, CachedPcm wave)
                : this(part, part.trackNo, 0, wave.posMs, wave.durMs, wave.channels)
            {
                PreparedWave = wave;
            }
        }

        private sealed class PartSession {
            public readonly TrackState track;
            public PartSession(TrackState track) => this.track = track;
            // 相同内容可以出现在多个位置。按插入顺序反向链接，常见的唯一键不单独分配列表。
            public int TrackOffset;
            public readonly Dictionary<ulong, int> LastSlot = [];
            public readonly List<(int previous, double offsetMs, double estimatedLengthMs, int channels, ulong hash)> specs = [];
            public readonly List<SampleSlot> samples = new List<SampleSlot>();
        }

        private sealed class TrackState {
            public readonly List<PartSession> Parts = [];
            public int SlotCount;
            public readonly SlotMixSource Source = new SlotMixSource();
        }

        private readonly object lockObj = new object();
        private readonly Dictionary<UPart, PartSession> sessionParts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<int, TrackState> tracks = new Dictionary<int, TrackState>();
        // Parts whose last render pass finished every phrase, with the phrase hashes
        // that completion covered. Content-keyed: edited phrases are no longer in the
        // set, so the part reads as unrendered again.
        private readonly Dictionary<UPart, HashSet<ulong>> completeParts = new Dictionary<UPart, HashSet<ulong>>();

        // The render lane owns a session even after its worker has finished (warm
        // pause). A cleared part may be retried within that lane; a replaced lane
        // must never publish into the next session, even for identical hashes.
        private volatile CancellationTokenSource? renderOwner;
        private readonly ConditionalWeakTable<UPart, RenderTicket> renderTickets = new();
        private volatile bool sessionInvalidated;
        internal bool SessionInvalidated => sessionInvalidated;

        // An edit pass only knows the new hashes. It cannot take over the lane
        // until all slots of the device's original snapshot can play on their own.
        internal bool HasPendingSlots {
            get {
                lock (lockObj) {
                    foreach (var part in sessionParts.Values) {
                        foreach (var slot in part.samples) {
                            if (slot.State == SlotState.Pending) return true;
                        }
                    }
                    return false;
                }
            }
        }

        // 分句通知到达时只核对变化的分片。选区外的新乐句不必让短循环重建整条混音链。
        internal bool MatchesLoopLayout(UVoicePart part, int startTick, int endTick) {
            lock (part) {
                lock (lockObj) {
                    sessionParts.TryGetValue(part, out var session);
                    int index = 0;
                    foreach (var phrase in part.renderPhrases) {
                        if (phrase.end <= startTick || phrase.position >= endTick) continue;
                        if (session == null || index >= session.specs.Count) return false;
                        var spec = session.specs[index++];
                        if (spec.hash != phrase.hash || spec.offsetMs != phrase.Layout.StartMs ||
                                spec.estimatedLengthMs != phrase.Layout.EstimatedMs) return false;
                    }
                    return index == (session?.specs.Count ?? 0);
                }
            }
        }

        internal sealed class RenderTicket(MixPlanner planner, CancellationTokenSource owner) {
            internal volatile bool Evicted;
            internal readonly object Stamp = new();
            internal bool IsCurrent => !Evicted && planner.IsCurrent(owner);

            // 早到的曲线由当前写入者发布。交接后仅同一份已提交的 PCM 可以接收迟到的曲线，
            // 淘汰或用相同哈希重新推理都会使旧通知失效，旧票据不再有写入权。
            internal bool CanDeliverCurves(UPart part, ulong hash) {
                lock (planner.lockObj) {
                    return IsCurrent || !Evicted && planner.TryGetCache(part, hash, out var pcm) && pcm.RenderStamp == Stamp;
                }
            }
        }

        internal bool IsCurrent(CancellationTokenSource owner) =>
            ReferenceEquals(renderOwner, owner) && !owner.IsCancellationRequested;

        internal void BeginRender(CancellationTokenSource owner) {
            lock (lockObj) {
                if (owner.IsCancellationRequested) return;
                renderOwner = owner;
                renderTickets.Clear();
            }
        }

        internal RenderTicket? BeginPart(UPart part, CancellationTokenSource owner, bool retry) {
            lock (part) {
                lock (lockObj) {
                    if (!IsCurrent(owner) || (retry && !sessionParts.ContainsKey(part))) return null;
                    var ticket = new RenderTicket(this, owner);
                    renderTickets.AddOrUpdate(part, ticket);
                    return ticket;
                }
            }
        }

        internal void EndSession(bool keepRender = false) {
            lock (lockObj) {
                // 停止输出可以只卸下设备快照，已启动的乐句继续写入同一工程的 PCM 缓存。
                if (!keepRender) {
                    renderOwner = null;
                    renderTickets.Clear();
                }
                sessionInvalidated = false;
                sessionParts.Clear();
                tracks.Clear();
            }
        }

        // ==================== session setup ====================

        /// <summary>
        /// 没有裁剪和淡化时直接共享只读源数组。重播时复用已裁剪的伴奏，
        /// 位置和时长始终取本次工程值。大数组复制在计划锁外进行，与槽位一起发布。
        /// </summary>
        internal SlotSpec PrepareWave(UWavePart part, UProject project)
        {
            TimeAxis axis = project.timeAxis;
            WaveKey Capture()
            {
                int rate = part.sampleRate;
                int Frames(double ms) => (int)(ms * rate / 1000);
                return new WaveKey(part.Samples, rate, part.channels,
                    Frames(part.GetSkipMs(project)), Frames(part.GetTrimMs(project)),
                    Frames(axis.MsBetweenTickPos(part.position, part.position + part.fadein)),
                    Frames(axis.MsBetweenTickPos(part.End - part.fadeout, part.End)));
            }
            WaveKey key = Capture();
            Frozen<float>? samples = null;
            lock (lockObj)
            {
                if (TryGetCache(part, 0, out CachedPcm previous) && previous.Wave == key)
                {
                    samples = previous.pcm;
                }
            }
            // 与 SliceAt 一样只读共享捕获的源。任何实际裁剪或淡化仍使用独立副本。
            if (samples == null && key.SkipFrames == 0 && key.TrimFrames == 0 &&
                key.FadeInFrames == 0 && key.FadeOutFrames == 0)
            {
                samples = key.Source.Freeze();
            }
            if (samples == null)
            {
                var trimmed = part.GetTrimmedSamples(project);
                // 长音频复制期间若源文件或裁剪设置发生变化，本次结果不参与下次复用。
                bool stable = key == Capture() && ReferenceEquals(axis, project.timeAxis);
                return new SlotSpec(part, new CachedPcm(trimmed.pcm.Freeze(), trimmed.offsetMs,
                    trimmed.estimatedLengthMs, trimmed.channels, stable ? key : null));
            }
            double offset = axis.TickPosToMsPos(part.position);
            return new SlotSpec(part, new CachedPcm(samples, offset,
                axis.TickPosToMsPos(part.End) - offset, key.Channels, key));
        }

        /// <summary>
        /// Starts a playback session. Every spec becomes a slot: Ready with cached
        /// pcm when the cache holds the (part, hash) entry, Pending otherwise.
        /// </summary>
        public void BeginSession(IReadOnlyList<SlotSpec> specs) => BeginSession(specs, null);

        internal void BeginSession(IReadOnlyList<SlotSpec> specs, CancellationTokenSource? owner) {
            lock (lockObj) {
                // Preparation can wait for a phrase build. A stop/project change
                // in that interval must not replace the new transport's sources.
                if (owner != null && !IsCurrent(owner)) throw new OperationCanceledException(owner.Token);
                if (owner == null) EndSession();
                sessionInvalidated = false;
                tracks.Clear();
                sessionParts.Clear();
                foreach (var spec in specs) {
                    if (!tracks.TryGetValue(spec.TrackNo, out var track)) {
                        track = new TrackState();
                        tracks[spec.TrackNo] = track;
                    }
                    if (!sessionParts.TryGetValue(spec.Part, out var part)) {
                        part = new PartSession(track);
                        sessionParts[spec.Part] = part;
                        track.Parts.Add(part);
                    }
                    part.track.SlotCount++;
                    int previous = part.LastSlot.TryGetValue(spec.PhraseHash, out int last) ? last : -1;
                    part.LastSlot[spec.PhraseHash] = part.specs.Count;
                    part.specs.Add((previous, spec.OffsetMs, spec.EstimatedLengthMs, spec.Channels, spec.PhraseHash));
                    if (spec.PreparedWave != null) Store(spec.Part, 0, spec.PreparedWave);
                    SampleSlot slot;
                    if (TryGetCache(spec.Part, spec.PhraseHash, out var cached)) {
                        slot = new SampleSlot(spec.OffsetMs, spec.EstimatedLengthMs, spec.Channels,
                            cached.pcm, SlotState.Ready);
                    } else {
                        slot = new SampleSlot(spec.OffsetMs, spec.EstimatedLengthMs, spec.Channels);
                    }
                    part.samples.Add(slot);
                }
                foreach (var track in tracks.Values) PublishTrackSlots(track);
            }
        }

        /// <summary>
        /// The track's slot source. Tracks with no specs (empty tracks) get an
        /// empty slot array — IsReady true, Mix 0.
        /// </summary>
        public SlotMixSource GetTrackSource(int trackNo) {
            lock (lockObj) {
                if (!tracks.TryGetValue(trackNo, out var track)) {
                    track = new TrackState();
                    tracks[trackNo] = track;
                    track.Source.SetSlots(Array.Empty<SampleSlot>());
                }
                return track.Source;
            }
        }

        // ==================== pcm publication ====================

        /// <summary>
        /// Publishes one rendered phrase. Takes ownership of <paramref name="pcm"/>.
        /// Updates the cache and, when the part is in the active session, flips the
        /// matching slot Ready.
        /// </summary>
        public void RegisterPcm(UPart part, ulong phraseHash,
                double posMs, double durMs, int channels, float[] pcm) {
            PublishRenderedPcm(part, phraseHash, posMs, durMs, channels, pcm, CancellationToken.None);
        }

        internal bool PublishRenderedPcm(UPart part, ulong phraseHash, double posMs, double durMs,
                int channels, float[] pcm, CancellationToken cancellation, RenderTicket? ticket = null) {
            Frozen<float> frozen = pcm.Freeze();
            lock (lockObj) {
                cancellation.ThrowIfCancellationRequested();
                if (ticket is { IsCurrent: false }) return false;
                Store(part, phraseHash, new CachedPcm(frozen, posMs, durMs, channels) { RenderStamp = ticket?.Stamp });
                UpdateSlots(part, phraseHash, frozen, SlotState.Ready);
                return true;
            }
        }

        /// <summary>由持有计划锁的调用方发布缓存。</summary>
        private void Store(UPart part, ulong hash, CachedPcm placement)
        {
            if (!cache.TryGetValue(part, out var partCache))
            {
                partCache = [];
                cache.Add(part, partCache);
            }
            if (partCache.TryGetValue(hash, out var previous)) Promote(previous);
            partCache[hash] = placement;
            // A render can finish after its phrase has been edited or deleted.
            if (part is UVoicePart voice && currentPhrases.TryGetValue(voice, out var current) && !current.Contains(hash)) {
                Retire(part, hash, placement);
                TrimHistory();
            }
            displaySources.Remove(part);
            pcmVersion++;
        }

        /// <summary>Publishes a wave part's trimmed pcm (hash 0).</summary>
        public void RegisterWavePcm(UPart part, double posMs, double durMs, int channels, float[] pcm) {
            RegisterPcm(part, 0, posMs, durMs, channels, pcm);
        }

        // ==================== invalidation ====================

        /// <summary>
        /// Marks a phrase failed: drops its cached pcm and flips the session slot to
        /// Failed. A Failed slot never blocks playback; it contributes silence.
        /// </summary>
        public void MarkFailed(UPart part, ulong phraseHash) {
            lock (lockObj) {
                if (cache.TryGetValue(part, out var partCache) && partCache.Remove(phraseHash, out var entry)) {
                    Promote(entry);
                    if (partCache.Count == 0) cache.Remove(part);
                    displaySources.Remove(part);
                    pcmVersion++;
                }
                UpdateSlots(part, phraseHash, null, SlotState.Failed);
            }
        }

        /// <summary>Drop document PCM, not the frozen audio already owned by the device.
        /// The running pass retries evicted requests; after it ends every slot is already
        /// playable and the next Play (including a warm resume) rebuilds the session.</summary>
        public void EvictPart(UPart part) {
            // Same order as a phrase build: part, then planner. Serialize the
            // piano-roll flag with CompletePart as well as the actual PCM.
            lock (part) {
                lock (lockObj) {
                    if (renderTickets.TryGetValue(part, out var ticket)) ticket.Evicted = true;
                    if (cache.Remove(part, out var partCache)) {
                        foreach (var entry in partCache.Values) Promote(entry);
                    }
                    displaySources.Remove(part);
                    pcmVersion++;
                    completeParts.Remove(part);
                    if (renderOwner == null) {
                        // Manually populated plans have no worker; the caller owns re-registration.
                        UpdateSlots(part, null, null, SlotState.Pending);
                    } else if (sessionParts.ContainsKey(part)) {
                        sessionInvalidated = true;
                    }
                }
                if (part is UVoicePart voice) {
                    RenderEngine.InvalidateBlends(voice);
                    voice.SetRenderMixComplete(false);
                }
            }
        }

        private void DropCache() {
            cache.Clear();
            history.Clear();
            historyBytes = 0;
            displaySources.Clear();
            pcmVersion++;
            completeParts.Clear();
        }

        /// <summary>Clear all document PCM without detaching the device's slot sources.</summary>
        internal void EvictAll() {
            lock (lockObj) {
                foreach (var pair in renderTickets) pair.Value.Evicted = true;
                if (sessionParts.Count > 0) sessionInvalidated = true;
                RenderEngine.InvalidateBlends();
                DropCache();
            }
        }

        /// <summary>Drops the cache and the session (project load).</summary>
        public void Clear() {
            lock (lockObj) {
                EndSession();
                DropCache();
            }
        }

        // ==================== completeness ====================

        /// <summary>
        /// Called by the render pass at the moment every phrase of a part has samples.
        /// </summary>
        public void MarkPartComplete(UPart part, IEnumerable<ulong> phraseHashes) {
            TryCompleteRender(part, phraseHashes, CancellationToken.None);
        }

        internal bool TryCompleteRender(UPart part, IEnumerable<ulong> phraseHashes, CancellationToken cancellation,
                RenderTicket? ticket = null) {
            lock (lockObj) {
                cancellation.ThrowIfCancellationRequested();
                if (ticket is { IsCurrent: false }) return false;
                var done = new HashSet<ulong>(phraseHashes);
                if (part is UVoicePart voice && currentPhrases.TryGetValue(voice, out var current)
                        && !done.IsSubsetOf(current)) return false;
                completeParts[part] = done;
                return true;
            }
        }

        /// <summary>
        /// Whether the part can serve a full, correct extraction (DAW gate) or an
        /// authoritative piano-roll mix. When <paramref name="currentHashes"/> is
        /// supplied, completeness is content-keyed: every current hash must be in
        /// <see cref="completeParts"/> and the content cache. The playback session
        /// must not override that — after an edit the session can still hold Ready
        /// slots for stale hashes until the next <see cref="BeginSession"/>.
        /// Without hashes, falls back to session slot readiness for transport hold.
        /// </summary>
        public bool IsPartReady(UPart part, IEnumerable<ulong> currentHashes = null) {
            lock (lockObj) {
                if (currentHashes != null) {
                    if (!completeParts.TryGetValue(part, out var done) || !cache.TryGetValue(part, out var pcm)) {
                        return false;
                    }
                    bool any = false;
                    foreach (var h in currentHashes) {
                        if (!done.Contains(h) || !pcm.ContainsKey(h)) {
                            return false;
                        }
                        any = true;
                    }
                    return any;
                }
                if (sessionParts.TryGetValue(part, out var ps)) {
                    foreach (var slot in ps.samples) {
                        if (slot.State != SlotState.Ready) return false;
                    }
                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Drops the completeness mark for a part so the next document-keyed
        /// <see cref="IsPartReady"/> is false until a render pass calls
        /// <see cref="MarkPartComplete"/>. Does not clear content-cache PCM.
        /// </summary>
        public void InvalidatePartCompleteness(UPart part) {
            lock (lockObj) {
                completeParts.Remove(part);
            }
        }

        // ==================== readers (UI / DAW) ====================

        // RenderView refreshes all projections when any phrase finishes. PCM changes
        // invalidate displaySources separately; these are the ordered inputs to SampleSlot.
        private static bool SameMixLayout(RenderProjection a, RenderProjection b) {
            if (ReferenceEquals(a, b)) return true;
            if (a.Phrases.Count != b.Phrases.Count) return false;
            for (int i = 0; i < a.Phrases.Count; i++) {
                var x = a.Phrases[i];
                var y = b.Phrases[i];
                if (x.Hash != y.Hash || x.Layout.StartMs != y.Layout.StartMs || x.Layout.EndMs != y.Layout.EndMs) {
                    return false;
                }
            }
            return true;
        }

        // Under lockObj: a pending snapshot can lag the live cache. After building an
        // index outside the lock, its slots must still refer to the same frozen PCM.
        private bool HasProjectionPcm(RenderProjection projection, SampleSlot[]? slots = null) {
            if (!cache.TryGetValue(projection.Part, out var pcm)) return false;
            for (int i = 0; i < projection.Phrases.Count; i++) {
                if (!pcm.TryGetValue(projection.Phrases[i].Hash, out var audio)) return false;
                if (slots != null && (slots[i].Channels != audio.channels || !ReferenceEquals(slots[i].Data, audio.pcm))) {
                    return false;
                }
            }
            return true;
        }

        /// <summary>滚动、缩放和淡入复用同一乐句布局的只读混音索引。建索引及混音在锁外完成。</summary>
        public bool TryMixProjection(RenderProjection projection, int position, float[] buffer, int count)
        {
            if (projection.Part is not UVoicePart part || projection.Phrases.Count == 0) return false;
            SlotMixSource source;
            SampleSlot[]? slots = null;
            long version;
            lock (lockObj)
            {
                // A completed range does not imply the whole projection is ready, even on a layout hit.
                if (!projection.Ready && !HasProjectionPcm(projection)) return false;
                version = pcmVersion;
                if (displaySources.TryGetValue(part, out var previous) && SameMixLayout(previous.snapshot, projection))
                {
                    source = previous.source;
                    if (!ReferenceEquals(previous.snapshot, projection)) displaySources[part] = (projection, source);
                }
                else
                {
                    if (!cache.TryGetValue(part, out var pcm)) return false;
                    slots = new SampleSlot[projection.Phrases.Count];
                    for (int i = 0; i < slots.Length; i++)
                    {
                        PhraseView view = projection.Phrases[i];
                        if (!pcm.TryGetValue(view.Hash, out var audio)) return false;
                        slots[i] = new SampleSlot(view.Layout.StartMs, view.Layout.EndMs - view.Layout.StartMs,
                            audio.channels, audio.pcm, SlotState.Ready);
                    }
                    source = new SlotMixSource();
                }
            }
            if (slots != null)
            {
                source.SetSlots(slots);
                lock (lockObj)
                {
                    if (version != pcmVersion && !HasProjectionPcm(projection, slots)) return false;
                    displaySources[part] = (projection, source);
                }
            }
            source.Mix(position, buffer, 0, count);
            return true;
        }

        /// <summary>一次读取整个片段的渲染状态，避免逐乐句加锁，也不在锁内调用渲染器。</summary>
        internal PhraseView[] CapturePhrases(UVoicePart part, out bool ready)
        {
            var phrases = part.renderPhrases;
            var views = new PhraseView[phrases.Count];
            ready = views.Length != 0;
            lock (lockObj)
            {
                cache.TryGetValue(part, out var partCache);
                for (int i = 0; i < views.Length; i++)
                {
                    var phrase = phrases[i];
                    bool rendered = partCache?.ContainsKey(phrase.hash) == true;
                    ready &= rendered;
                    views[i] = new PhraseView(phrase.hash, phrase.Layout, rendered);
                }
            }
            return views;
        }

        /// <summary>
        /// Content lookup: the rendered pcm for one (part, phrase) pair, or the
        /// wave part's whole placement under hash 0. The store is
        /// content-addressed; callers decide which entries are current by asking
        /// about their own phrases — stale entries are simply never asked about.
        /// </summary>
        public bool TryGetPhrasePcm(UPart part, ulong phraseHash,
                out (double posMs, double durMs, int channels, Frozen<float> pcm) placement) {
            lock (lockObj) {
                if (cache.TryGetValue(part, out var partCache) &&
                    partCache.TryGetValue(phraseHash, out var c)) {
                    placement = (c.posMs, c.durMs, c.channels, c.pcm);
                    return true;
                }
                placement = default;
                return false;
            }
        }

        /// <summary>
        /// One placement per phrase the caller currently has, when its pcm has
        /// rendered. Geometry comes from the caller's live phrase ranges, never
        /// from the store, and the playback session is not involved: display and
        /// extraction follow the document, not the playback that happens to run.
        /// </summary>
        public static bool TryGetPartPlacements(MixPlanner planner, UPart part,
                IEnumerable<(ulong hash, double startMs, double endMs)> phrases,
                out List<(double posMs, double durMs, int channels, Frozen<float> pcm)> pcmList) {
            pcmList = new List<(double, double, int, Frozen<float>)>();
            if (part is UWavePart) {
                if (planner.TryGetPhrasePcm(part, 0, out var wave)) {
                    pcmList.Add(wave);
                }
                return pcmList.Count > 0;
            }
            foreach (var (hash, startMs, endMs) in phrases) {
                if (planner.TryGetPhrasePcm(part, hash, out var c)) {
                    pcmList.Add((startMs, endMs - startMs, c.channels, c.pcm));
                }
            }
            return pcmList.Count > 0;
        }

        // ==================== internals ====================

        private bool TryGetCache(UPart part, ulong phraseHash, out CachedPcm pcm) {
            pcm = null;
            return cache.TryGetValue(part, out var partCache) && partCache.TryGetValue(phraseHash, out pcm);
        }

        /// <summary>仅发布命中的轨道。同一音频可以放在多个位置，必须更新所有同键槽位。</summary>
        private void UpdateSlots(UPart part, ulong? hash, Frozen<float>? data, SlotState state) {
            if (!sessionParts.TryGetValue(part, out var session)) return;
            int last = session.specs.Count - 1;
            if (hash.HasValue && !session.LastSlot.TryGetValue(hash.Value, out last)) return;
            int first = last;
            for (int i = last; i >= 0; i = hash.HasValue ? session.specs[i].previous : i - 1)
            {
                first = i;
                var spec = session.specs[i];
                session.samples[i] = new SampleSlot(spec.offsetMs, spec.estimatedLengthMs, spec.channels, data, state);
            }
            // 同键槽位一次发布。索引会在返回前复制引用，不保留会话列表的可写视图。
            session.track.Source.ReplaceSlots(session.TrackOffset + first,
                CollectionsMarshal.AsSpan(session.samples).Slice(first, last - first + 1));
        }

        /// <summary>仅在会话开始时按原分片和乐句顺序建立完整索引，记录各分片的起点。</summary>
        private static void PublishTrackSlots(TrackState track) {
            var slots = new SampleSlot[track.SlotCount];
            int offset = 0;
            foreach (var part in track.Parts) {
                part.TrackOffset = offset;
                part.samples.CopyTo(slots, offset);
                offset += part.samples.Count;
            }
            track.Source.SetSlots(slots);
        }
    }
}
