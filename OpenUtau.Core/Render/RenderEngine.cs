using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Classic;
using Serilog;

namespace OpenUtau.Core.Render {
    public class Progress {
        readonly int total;
        readonly bool reportToEditor;
        int completed = 0;

        // Coalesced dispatch: at most one UI post is in flight; pings that
        // arrive while it is running only update the pending values.
        Task? pending;
        double pendingProgress;
        string pendingInfo = string.Empty;

        internal bool DispatchInFlight => Volatile.Read(ref pending) is { IsCompleted: false };

        public Progress(int total, bool reportToEditor = true) {
            this.total = total;
            this.reportToEditor = reportToEditor;
        }

        public void Complete(int n, string info) {
            Interlocked.Add(ref completed, n);
            Notify(total <= 0 ? 0 : completed * 100.0 / total, info);
        }

        /// <summary>Update progress text without advancing the bar.</summary>
        public void Info(string info) {
            Notify(total <= 0 ? 0 : completed * 100.0 / total, info);
        }

        public void Clear() {
            Notify(0, string.Empty);
        }

        private void Notify(double progress, string info) {
            if (!reportToEditor) return;
            lock (this) {
                pendingProgress = progress;
                pendingInfo = info;
                if (pending == null || pending.IsCompleted) {
                    StartPending();
                }
            }
        }

        // Under lock.
        private void StartPending() {
            pending = new Task(Dispatch);
            // MainScheduler is null only in test hosts without a UI thread.
            pending.Start(DocManager.Inst.MainScheduler ?? TaskScheduler.Default);
        }

        private void Dispatch() {
            double progress;
            string info;
            lock (this) {
                progress = pendingProgress;
                info = pendingInfo;
            }
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(progress, info));
            lock (this) {
                // A newer update piled up while dispatching: this task's work is
                // done, hand the slot to a follow-up. The restart decision lives
                // here — inside the task — so no update can be lost in the
                // window between task completion and the next notify.
                if (progress != pendingProgress || info != pendingInfo) {
                    StartPending();
                } else {
                    // Release the slot before leaving the lock, not when the Task
                    // finishes: a final Clear in between must schedule a new post.
                    pending = null;
                }
            }
        }
    }

    class RenderPartRequest {
        public UVoicePart part;
        public long timestamp;
        public int trackNo;
        public RenderPhrase[] phrases;
        /// <summary>复用乐句快照的布局，保留原来按整个分片起止范围筛选的规则。</summary>
        public bool Intersects(double startMs, double endMs) {
            bool afterStart = false, beforeEnd = double.IsPositiveInfinity(endMs);
            foreach (var phrase in phrases) {
                afterStart |= phrase.Layout.EndMs > startMs;
                beforeEnd |= phrase.Layout.StartMs < endMs;
                if (afterStart && beforeEnd) return true;
            }
            return false;
        }
        // Phrases finished in the current render pass. The request is freshly created
        // per pass, so plain per-pass state is safe.
        public int completedPhrases = 0;
        internal MixPlanner.RenderTicket? ticket;
    }

    class RenderEngine {
        readonly UProject project;
        readonly int startTick;
        readonly int endTick;
        readonly int trackNo;
        readonly UVoicePart focusPart;
        readonly int focusTick;

        static readonly CrossSynthCache XsyBlendCache = new(128L * 1024 * 1024);

        internal static void InvalidateBlends(UVoicePart? part = null) {
            var hashes = part?.renderPhrases.Where(p => p.xsy != null).Select(p => $"{p.hash:x16}").ToHashSet();
            if (hashes == null || hashes.Count > 0) XsyBlendCache.Invalidate(hashes);
        }

        public RenderEngine(
            UProject project,
            int startTick = 0,
            int endTick = -1,
            int trackNo = -1,
            UVoicePart focusPart = null,
            int focusTick = -1) {
            this.project = project;
            this.startTick = startTick;
            this.endTick = endTick;
            this.trackNo = trackNo;
            this.focusPart = focusPart;
            this.focusTick = focusTick;
        }

        /// <summary>
        /// For playback or export. The track tree is built over <paramref name="planner"/>'s
        /// per-track slot sources and the render pass publishes each finished phrase into
        /// the planner. Export passes its own throwaway planner so a long export does not
        /// clobber the live playback session.
        /// <paramref name="applyMixFx"/> is explicit: the export dialog passes false to keep dry stems.
        /// </summary>
        public (WaveMix Mix, List<Fader> Faders, Task Rendering) RenderMixdown(
                RenderCancellation render, bool wait, bool applyMixFx, MixPlanner planner) {
            var newCancellation = render.Source;
            bool workerStarted = false;
            try {
                if (!wait) planner.BeginRender(newCancellation);
                double startMs = project.timeAxis.TickPosToMsPos(startTick);
                double endMs = endTick == -1 ? double.PositiveInfinity : project.timeAxis.TickPosToMsPos(endTick);
                var faders = new List<Fader>();
                // Each track is wrapped with its own UMixFx (no global FX bus).
                // Tracks with MixFx == null or Enabled = false pass through unchanged
                // (zero-overhead bypass).  All tracks sum into a single mix.
                var trackOutputs = new List<ISignalSource>();
                var requests = PrepareRequests(newCancellation.Token)
                    .Where(request => request.Intersects(startMs, endMs))
                    .ToArray();
                // Session: specs for every voice phrase plus every loaded wave part.
                var specs = new List<MixPlanner.SlotSpec>();
                foreach (var request in requests) {
                    for (int i = 0; i < request.phrases.Length; ++i) {
                        specs.Add(new MixPlanner.SlotSpec(
                            request.part, request.trackNo, request.phrases[i].hash,
                            request.phrases[i].Layout.StartMs, request.phrases[i].Layout.EstimatedMs, 1));
                    }
                }
                foreach (var part in project.parts.OfType<UWavePart>()) {
                    if (trackNo != -1 && part.trackNo != trackNo) {
                        continue;
                    }
                    if (part.Samples == null) {
                        continue;
                    }
                    specs.Add(planner.PrepareWave(part, project));
                }
                planner.BeginSession(specs, wait ? null : newCancellation);
                for (int i = 0; i < project.tracks.Count; ++i) {
                    if (trackNo != -1 && trackNo != i) {
                        continue;
                    }
                    var track = project.tracks[i];
                    var fader = new Fader(planner.GetTrackSource(i));
                    fader.Scale = PlaybackManager.DecibelToVolume(track.Muted ? -24 : track.Volume);
                    fader.Pan = (float)track.Pan;
                    fader.SetScaleToTarget();
                    faders.Add(fader);

                    // Playback follows the track's MixFx live so Track Polish
                    // edits are heard while playing; export uses a fixed snapshot.
                    ISignalSource trackOut = !applyMixFx ? fader
                        : wait ? MixFxSource.WrapWith(fader, track.MixFx)
                        : MixFxSource.WrapLive(fader, track);
                    trackOutputs.Add(trackOut);
                }
                var task = Task.Run(async () => {
                    using (render) {
                        await RenderRequests(requests, newCancellation, playing: !wait, planner, exporting: wait).ConfigureAwait(false);
                    }
                });
                workerStarted = true;
                // Playback owns the device and observes completion off the UI thread.
                // Export still waits for all slots before writing the output file.
                if (wait) {
                    task.Wait();
                }
                // Build the final mix.  All tracks (FX-wrapped or dry) sum into
                // a single WaveMix.  Bypass-as-pointer-identity in WrapWith keeps
                // disabled tracks zero-cost on export.
                var resultMix = new WaveMix(trackOutputs);
                return (resultMix, faders, task);
            } finally {
                if (!workerStarted) render.Dispose();
            }
        }

        // for export
        public List<SlotMixSource> RenderTracks(TaskScheduler uiScheduler, ref RenderCancellation? cancellation, MixPlanner planner) {
            using var render = RenderCancellation.Replace(ref cancellation);
            var newCancellation = render.Source;
            var trackMixes = new List<SlotMixSource>();
            var requests = PrepareRequests();
            if (requests.Length == 0) {
                return trackMixes;
            }
            var specs = new List<MixPlanner.SlotSpec>();
            foreach (var request in requests) {
                for (int i = 0; i < request.phrases.Length; ++i) {
                    specs.Add(new MixPlanner.SlotSpec(
                        request.part, request.trackNo, request.phrases[i].hash,
                        request.phrases[i].Layout.StartMs, request.phrases[i].Layout.EstimatedMs, 1));
                }
            }
            planner.BeginSession(specs);
            // 所有轨道共用一次有界调度，单乐句轨道不再让其余核心空等。输出仍按原轨号留空占位。
            RenderRequests(requests, newCancellation, false, planner, exporting: true).GetAwaiter().GetResult();
            var renderedTracks = requests.Select(r => r.trackNo).ToHashSet();
            int lastTrack = renderedTracks.Max();
            for (int number = 0; number <= lastTrack; number++) {
                trackMixes.Add(renderedTracks.Contains(number) ? planner.GetTrackSource(number) : null);
            }
            return trackMixes;
        }

        public Task PreRenderProject(RenderCancellation render, MixPlanner planner) {
            var cancellation = render.Source;
            planner.BeginRender(cancellation);
            return Task.Run(async () => {
                using var lifetime = render;
                try {
                    // 打开工程不等防抖，也不为尚在分句的轨道阻塞其他轨道。分句完成通知会补齐。
                    var requests = PrepareRequests(cancellation.Token, readyOnly: true);
                    await RenderRequests(requests, cancellation, false, planner).ConfigureAwait(false);
                } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
                } catch (Exception e) {
                    if (planner.IsCurrent(cancellation)) {
                        Log.Error(e, "Failed to pre-render.");
                        // 补渲染不负责填充未就绪的播放槽，选区外的失败不能打断已就绪的播放。
                        DocManager.Inst.ExecuteCmd(new ToastNotification("Pianoroll", "Failed to pre-render.", "errors.failed.prerender", e));
                    }
                }
            });
        }

        private RenderPartRequest[] PrepareRequests(CancellationToken token = default, bool readyOnly = false) {
            UVoicePart[] parts;
            lock (project) {
                parts = project.parts
                    .Where(part => part is UVoicePart && (trackNo == -1 || part.trackNo == trackNo))
                    .Where(part => !Preferences.Default.SkipRenderingMutedTracks || !project.tracks[part.trackNo].Muted)
                    .Select(part => part as UVoicePart)
                    .ToArray();
            }
            // Wait for each part's latest phrase build, outside the project
            // lock, so the pass renders the newest phrases.
            if (!readyOnly) {
                foreach (var part in parts) {
                    token.ThrowIfCancellationRequested();
                    part.WaitPhraseSource(TimeSpan.FromSeconds(10));
                }
            }
            token.ThrowIfCancellationRequested();
            RenderPartRequest[] requests;
            lock (project) {
                requests = parts
                    .Where(part => !readyOnly || part.PhonemesUpToDate && part.WaitPhraseSource(TimeSpan.Zero))
                    .Select(part => part.GetRenderRequest())
                    .Where(request => request != null)
                    .ToArray();
            }
            foreach (var request in requests) {
                if (endTick != -1) {
                    request.phrases = request.phrases
                        .Where(phrase => phrase.end > startTick && (endTick == -1 || phrase.position < endTick))
                        .ToArray();
                }
            }
            return requests;
        }

        private async Task RenderRequests(
            RenderPartRequest[] requests,
            CancellationTokenSource cancellation,
            bool playing,
            MixPlanner planner,
            bool exporting = false) {
            if (requests.Length == 0 || cancellation.IsCancellationRequested) {
                return;
            }
            using var renderScope = new DiffSinger.PerformanceProfile.RenderScope();
            // Export owns a separate planner. Its partial range and PCM must never
            // replace the editor's cached waveform, curves or completion flags.
            if (!exporting) {
                foreach (var request in requests) {
                    request.ticket = planner.BeginPart(request.part, cancellation, retry: false);
                    if (request.ticket == null) return;
                }
                foreach (var group in requests.GroupBy(request => request.trackNo)) {
                    PhraseWaveformCache.RemoveStaleForTrack(group.Key, group.SelectMany(request =>
                        request.phrases.Select(phrase => (phrase.hash, phrase.Layout.StartMs))),
                        () => planner.IsCurrent(cancellation));
                }
            }
            while (true) {
                await RenderBatch(requests, cancellation, playing, planner, exporting).ConfigureAwait(false);
                if (exporting || !planner.IsCurrent(cancellation)) return;
                // Cache hits were deliberately omitted from the worker queue. Re-scan
                // only parts cleared during this batch, coalescing repeated clears.
                // Reuse the session's exact range/layout and the normal worker budget.
                List<RenderPartRequest>? retry = null;
                foreach (var request in requests) {
                    if (request.ticket?.Evicted != true) continue;
                    request.ticket = planner.BeginPart(request.part, cancellation, retry: true);
                    if (request.ticket == null) continue;
                    request.completedPhrases = 0;
                    (retry ??= new()).Add(request);
                }
                if (retry == null) return;
                requests = retry.ToArray();
            }
        }

        private async Task RenderBatch(RenderPartRequest[] requests, CancellationTokenSource cancellation,
                bool playing, MixPlanner planner, bool exporting) {
            void CompletePart(RenderPartRequest request) {
                lock (request.part) {
                    if (!planner.TryCompleteRender(request.part, request.phrases.Select(p => p.hash),
                            cancellation.Token, request.ticket) || exporting) return;
                    request.part.SetRenderMixComplete(true);
                }
                DocManager.Inst.ExecuteCmd(new PartRenderedNotification(request.part), request.ticket);
            }
            var tupleArray = new (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[requests.Sum(r => r.phrases.Length)];
            if (tupleArray.Length == 0) return;
            int next = 0, totalPhones = 0, cachedPhones = 0;
            foreach (var req in requests) {
                cancellation.Token.ThrowIfCancellationRequested();
                if (req.phrases.Length == 0) continue;
                // BeginSession already seeded ready slots. Send a single snapshot per
                // part, rather than thousands of dispatcher calls on a warm replay.
                HashSet<ulong>? cached = null;
                foreach (var phrase in req.phrases) {
                    totalPhones += phrase.phones.Length;
                    if (planner.TryGetPhrasePcm(req.part, phrase.hash, out _)) {
                        if (!exporting) (cached ??= new()).Add(phrase.hash);
                        cachedPhones += phrase.phones.Length;
                        req.completedPhrases++;
                    } else {
                        tupleArray[next++] = (phrase, phrase.Layout.StartMs, phrase.Layout.EstimatedMs, req);
                    }
                }
                if (!exporting) {
                    if (req.completedPhrases != req.phrases.Length) {
                        lock (req.part) {
                            if (req.ticket!.IsCurrent) req.part.SetRenderMixComplete(false);
                        }
                    }
                    DocManager.Inst.ExecuteCmd(new RebuildPhraseBlocksNotification(req.part) { Cached = cached }, req.ticket);
                }
                if (req.completedPhrases == req.phrases.Length) CompletePart(req);
            }
            if (next != tupleArray.Length) Array.Resize(ref tupleArray, next);
            if (playing) {
                tupleArray = OrderForPlayback(tupleArray);
            } else if (focusPart != null || focusTick >= 0) {
                tupleArray = OrderForPreRender(tupleArray);
            }
            var progress = new Progress(totalPhones);
            try {
                if (tupleArray.Length == 0) return;
                if (cachedPhones > 0) progress.Complete(cachedPhones, string.Empty);
                await RenderWork.ForEachPhraseAsync(tupleArray, playing, exporting,
                    tupleArray.All(t => t.phrase.renderer is DiffSinger.DiffSingerRenderer),
                    tupleArray.All(t => t.phrase.renderer is SineRenderer),
                    cancellation.Token, async (tuple, token) => {
                    token.ThrowIfCancellationRequested();
                    var phrase = tuple.phrase;
                    var request = tuple.request;
                    var ticket = request.ticket;
                    if (ticket is { IsCurrent: false }) return;
                    // Another occurrence of the same audio can finish while this
                    // one is waiting for a worker. Don't publish its PCM twice.
                    if (planner.TryGetPhrasePcm(request.part, phrase.hash, out _)) {
                        progress.Complete(phrase.phones.Length, string.Empty);
                        if (!exporting) DocManager.Inst.ExecuteCmd(new PhraseRenderStateNotification(request.part, phrase, true), ticket);
                        if (Interlocked.Increment(ref request.completedPhrases) == request.phrases.Length) CompletePart(request);
                        return;
                    }
                    bool realCurvesPublished = false;
                    var renderEvents = !exporting && phrase.renderer.SupportsRealCurve
                        ? new RenderPhraseEvents(realCurves => {
                            if (!token.IsCancellationRequested && ticket!.IsCurrent) {
                                realCurvesPublished = PublishRealCurveUpdates(request.part, phrase, realCurves, ticket);
                            }
                        }) : null;
                    RenderResult result;
                    if (!exporting) PhraseWaveformCache.MarkRendering(request.trackNo, phrase.hash, [phrase.Layout.Range], ticket);
                    try {
                        result = await RenderPhraseAudio(phrase, project.timeAxis, progress, request.trackNo,
                            cancellation, renderEvents, ticket).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (!planner.PublishRenderedPcm(request.part, phrase.hash, tuple.offsetMs, tuple.estimatedLengthMs,
                                1, result.samples, cancellation.Token, ticket)) return;
                        if (!exporting && result.samples != null) {
                            PhraseWaveformCache.Put(request.trackNo, phrase.hash, tuple.offsetMs,
                                result.samples, result.waveformSamples, ticket);
                        }
                    } finally {
                        // A cancelled worker must not remove a newer worker's placeholder.
                        if (!exporting) PhraseWaveformCache.ClearRendering(phrase.hash, ticket);
                    }
                    if (!exporting && ticket!.IsCurrent) {
                        WaveformRefresh.Request();
                        DocManager.Inst.ExecuteCmd(new PhraseRenderedNotification(request.part, phrase, result, request.trackNo), ticket);
                        DocManager.Inst.ExecuteCmd(new PhraseRenderStateNotification(request.part, phrase, true), ticket);
                        if (!realCurvesPublished) PublishRealCurveUpdates(request.part, phrase, ticket);
                    }
                    if (Interlocked.Increment(ref request.completedPhrases) == request.phrases.Length) CompletePart(request);
                }).ConfigureAwait(false);
            } finally {
                // A superseding pass owns the progress bar after cancellation.
                if (!cancellation.IsCancellationRequested && (exporting || planner.IsCurrent(cancellation))) {
                    progress.Clear();
                    if (!exporting) DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
                }
            }
        }

        // Shared by playback and read-only audio analysis; no live mix slots are touched here.
        internal static async Task<RenderResult> RenderPhraseAudio(RenderPhrase phrase, TimeAxis axis, Progress progress,
                int trackNo, CancellationTokenSource cancellation, RenderPhraseEvents? events = null,
                MixPlanner.RenderTicket? ticket = null) {
            long blendVersion = 0;
            bool useXsy = phrase.xsy != null && phrase.xsy.Any(x => x > 0);
            string? key = useXsy ? $"{phrase.hash:x16}|" + string.Join(",", phrase.phones.Select(p => $"{p.oto2?.Set}:{p.oto2?.Alias}")) : null;
            if (key != null && phrase.renderer is DiffSinger.DiffSingerRenderer) {
                var prefs = Util.Preferences.Default;
                key += $"|{prefs.DiffSingerSteps}|{prefs.DiffSingerStepsVariance}|{prefs.DiffSingerDepth:R}";
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (key != null && XsyBlendCache.TryGetValue(key, out var cached, out blendVersion)) return new RenderResult { samples = cached };
            var primary = await phrase.renderer.Render(phrase, progress, trackNo, cancellation, true, events).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (key == null || primary.samples == null) return primary;

            var variant = RenderPhrase.BuildXsyVariant(phrase);
            var secondary = await phrase.renderer.Render(variant, progress, trackNo, cancellation, true).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (secondary.samples == null) return secondary;

            const int fftSize = 2048, hopSize = 512;
            int totalSamples = Math.Max(primary.samples.Length, secondary.samples.Length);
            var ratios = new float[Math.Max(1, (totalSamples - fftSize) / hopSize + 1)];
            int pitchStart = phrase.position - phrase.leading;
            for (int f = 0; f < ratios.Length; f++) {
                double timeMs = phrase.positionMs - phrase.leadingMs + (double)(f * hopSize) / 44100 * 1000;
                int curveIndex = Math.Max(0, (axis.MsPosToTickPos(timeMs) - pitchStart) / 5);
                ratios[f] = Math.Clamp(phrase.xsy[Math.Min(curveIndex, phrase.xsy.Length - 1)] / 100f, 0f, 1f);
            }
            var blended = CrossSynthDSP.Blend(primary.samples, secondary.samples, ratios, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            XsyBlendCache.Put(key, blended, blendVersion, ticket);
            return new RenderResult { samples = blended };
        }

        private static void DispatchRealCurves(UVoicePart part, RealCurveUpdate[] updates, MixPlanner.RenderTicket ticket) {
            var doc = DocManager.Inst;
            void Deliver() {
                if (ticket.CanDeliverCurves(part, updates[0].phraseHash)) {
                    doc.ExecuteCmd(new RealCurvesUpdatedNotification(part, updates));
                }
            }
            if (doc.PostOnUIThread is { } post) post(Deliver);
            else Deliver();
        }

        private bool PublishRealCurveUpdates(UVoicePart part, RenderPhrase phrase, MixPlanner.RenderTicket ticket) {
            if (!phrase.renderer.SupportsRealCurve) {
                return false;
            }
            try {
                var updates = RealCurveUpdater.LoadPhraseUpdates(part, phrase);
                if (updates.Length > 0) {
                    DispatchRealCurves(part, updates, ticket);
                    return true;
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to refresh rendered real curves.");
            }
            return false;
        }

        private bool PublishRealCurveUpdates(
            UVoicePart part,
            RenderPhrase phrase,
            IReadOnlyList<RenderRealCurveResult> realCurves, MixPlanner.RenderTicket ticket) {
            if (realCurves.Count == 0) {
                return false;
            }
            try {
                var updates = RealCurveUpdater.BuildUpdates(part, phrase, realCurves);
                if (updates.Length > 0) {
                    DispatchRealCurves(part, updates, ticket);
                    return true;
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to publish rendered real curves.");
            }
            return false;
        }

        private (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] OrderForPlayback(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] tuples) {
            double playbackStartMs = project.timeAxis.TickPosToMsPos(startTick);
            return tuples
                .Select((tuple, index) => (tuple, index))
                .OrderBy(item => RenderPriority.PlaybackBucket(
                    item.tuple.offsetMs, item.tuple.offsetMs + item.tuple.estimatedLengthMs, playbackStartMs))
                .ThenBy(item => RenderPriority.PlaybackDistance(
                    item.tuple.offsetMs, item.tuple.offsetMs + item.tuple.estimatedLengthMs, playbackStartMs))
                .ThenBy(item => item.index)
                .Select(item => item.tuple)
                .ToArray();
        }

        private (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] OrderForPreRender(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] tuples) {
            return tuples
                .Select((tuple, index) => (tuple, index))
                .OrderBy(item => PreRenderAttentionBucket(item.tuple))
                .ThenBy(item => PreRenderAttentionDistance(item.tuple.phrase))
                .ThenBy(item => item.index)
                .Select(item => item.tuple)
                .ToArray();
        }

        private int PreRenderAttentionBucket(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request) tuple) {
            bool isPriorityPart = focusPart != null && ReferenceEquals(tuple.request.part, focusPart);
            bool overlapsPriority = focusTick >= 0 &&
                tuple.phrase.position <= focusTick &&
                tuple.phrase.end > focusTick;
            bool isAfterPriorityStart = focusTick < 0 || tuple.phrase.end > focusTick;
            return RenderPriority.PreRenderBucket(
                isPriorityPart,
                overlapsPriority,
                isAfterPriorityStart);
        }

        private int PreRenderAttentionDistance(RenderPhrase phrase) {
            return focusTick >= 0
                ? RenderPriority.PreRenderDistance(phrase.position, phrase.end, focusTick)
                : 0;
        }

        public static void ReleaseSourceTemp() {
            VoicebankFiles.Inst.ReleaseSourceTemp();
        }
    }
}
