using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Editing {
    /// <summary>
    /// When enabled, regenerates DiffSinger pitch curves (Ctrl+R) after relevant piano roll edits.
    /// </summary>
    public sealed class RealTimePitchGenerationService : ICmdSubscriber, IDisposable {
        public static RealTimePitchGenerationService Inst { get; } = new();

        internal static bool SuppressCallbacks;

        static readonly HashSet<Type> TriggerCommandTypes = new HashSet<Type> {
            typeof(AddNoteCommand),
            typeof(RemoveNoteCommand),
            typeof(ResizeNoteCommand),
            typeof(MoveNoteCommand),
            typeof(PhonemeOffsetCommand),
            typeof(PhonemePreutterCommand),
            typeof(PhonemeOverlapCommand),
            typeof(ClearPhonemeTimingCommand),
            typeof(ChangePhonemeAliasCommand),
        };

        readonly object scheduleLock = new();
        readonly Dictionary<UVoicePart, CancellationTokenSource> debounceTokens = new();
        readonly Dictionary<UVoicePart, HashSet<UNote>> pendingNotesByPart = new();
        readonly HashSet<UVoicePart> lyricPendingParts = new();
        readonly LoadRenderedPitch pitchLoader = new();
        readonly Dictionary<UVoicePart, CancellationTokenSource> classicPending = new();
        readonly SemaphoreSlim classicWorker = new(1);
        bool initialized;
        bool disposed;

        readonly struct RealtimePitchSettings {
            public double PitchSteps { get; init; }
            public int DebounceMs { get; init; }
            public int LyricFallbackMs { get; init; }
            public int AfterPhonemizeMs { get; init; }
            public bool FastRealtime { get; init; }
        }

        static LivePitchMode ActiveMode =>
            (LivePitchMode)Preferences.Default.RealTimePitchMode;

        static bool IsEnabled => ActiveMode != LivePitchMode.Off;

        static RealtimePitchSettings GetSettings() => ActiveMode switch {
            LivePitchMode.Normal => new RealtimePitchSettings {
                PitchSteps = 2,
                DebounceMs = 200,
                LyricFallbackMs = 1200,
                AfterPhonemizeMs = 50,
                FastRealtime = false,
            },
            LivePitchMode.SuperFast => new RealtimePitchSettings {
                PitchSteps = 0.1,
                DebounceMs = 80,
                LyricFallbackMs = 800,
                AfterPhonemizeMs = 30,
                FastRealtime = true,
            },
            _ => default,
        };

        RealTimePitchGenerationService() { }

        public void Initialize() {
            if (disposed || initialized) {
                return;
            }
            initialized = true;
            DocManager.Inst.AddSubscriber(this);
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (disposed) {
                return;
            }
            if (cmd is PhrasesUpdatedNotification { part: UVoicePart ready } update) {
                if (!update.LivePitchOnly) ScheduleClassic(ready);
                return;
            }
            // Classic 的实时开关独立于 DiffSinger 全局模式。拖动时立即中止上一句，
            // 不必等下一次音素化结束；后续只由有效乐句快照重新排队。
            if (cmd is NoteCommand change) {
                lock (scheduleLock) {
                    if (classicPending.Remove(change.Part, out var classic)) classic.Cancel();
                }
            }
            if (cmd is LoadProjectNotification or RemoveTrackCommand or TrackChangeRenderSettingCommand or TrackChangeSingerCommand) {
                CancelPending();
                return;
            }
            if (cmd is PartCommand { part: UVoicePart changed }) {
                CancelPending(changed);
                return;
            }
            if (cmd is ExpCommand { Key: Format.Ustx.PITD } edit) {
                CancelPending(edit.Part);
                return;
            }
            if (isUndo || SuppressCallbacks || !IsEnabled) {
                if (isUndo && cmd is NoteCommand undone) CancelPending(undone.Part);
                return;
            }
            var settings = GetSettings();
            if (cmd is ChangeNoteLyricCommand lyricCmd) {
                if (!IsDiffSingerPart(lyricCmd.Part)) return;
                lock (scheduleLock) {
                    lyricPendingParts.Add(lyricCmd.Part);
                    TrackAffectedNotes(lyricCmd.Part, lyricCmd.Notes);
                }
                SchedulePart(lyricCmd.Part, settings.LyricFallbackMs);
                return;
            }
            if (cmd is PhonemizedNotification phonemized) {
                bool schedule;
                lock (scheduleLock) {
                    schedule = lyricPendingParts.Remove(phonemized.part);
                }
                if (schedule) {
                    SchedulePart(phonemized.part, settings.AfterPhonemizeMs);
                }
                return;
            }
            if (cmd is NoteCommand noteCmd && TriggerCommandTypes.Contains(cmd.GetType())) {
                if (!IsDiffSingerPart(noteCmd.Part)) return;
                lock (scheduleLock) {
                    TrackAffectedNotes(noteCmd.Part, noteCmd.Notes);
                }
                SchedulePart(noteCmd.Part, settings.DebounceMs);
            }
        }

        /// <summary>先显示本地曲线。等音素和乐句稳定后，只在后台补算变动的句子，不占用乐句构建线程。</summary>
        void ScheduleClassic(UVoicePart part) {
            lock (scheduleLock) {
                if (classicPending.Remove(part, out var old)) old.Cancel();
                if (disposed || !ClassicLivePitch.IsEnabled(part) ||
                        string.IsNullOrEmpty(Preferences.Default?.DiffSingerPitchSourceSingerId) ||
                        ClassicLivePitch.GetSettings(part) is { Expression: 0 } or { ModelMix: 0 }) return;
                var cts = new CancellationTokenSource();
                classicPending.Add(part, cts);
                _ = PredictClassicAsync(DocManager.Inst.Project, part, cts);
            }
        }

        async Task PredictClassicAsync(UProject project, UVoicePart part, CancellationTokenSource cts) {
            var token = cts.Token;
            var scheduler = DocManager.Inst.MainScheduler;
            try {
                await Task.Delay(160, token).ConfigureAwait(false);
                var (model, focus) = await Task.Factory.StartNew(() =>
                    (SmartPitchModel.Capture(project, part), DocManager.Inst.playPosTick),
                    token, TaskCreationOptions.None, scheduler).ConfigureAwait(false);
                if (model == null || !Pipeline.DocumentSnapshotStore.Inst.TryGetPart(part.Id, out var snapshot)) return;
                using var batches = model.PredictLive(snapshot.Source, focus, token).GetEnumerator();
                while (true) {
                    await classicWorker.WaitAsync(token).ConfigureAwait(false);
                    try {
                        if (!await Task.Run(batches.MoveNext, token).ConfigureAwait(false)) return;
                    } finally {
                        classicWorker.Release();
                    }
                    bool applied = await Task.Factory.StartNew(() => project == DocManager.Inst.Project &&
                        model.PublishLive(project, batches.Current, token), token, TaskCreationOptions.None, scheduler).ConfigureAwait(false);
                    if (!applied) return;
                }
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            } catch (Exception e) {
                Log.Warning(e, "Real-time UTAU pitch prediction failed.");
            } finally {
                lock (scheduleLock) {
                    if (classicPending.GetValueOrDefault(part) == cts) classicPending.Remove(part);
                }
                cts.Dispose();
            }
        }

        /// <summary>切换工程、删除片段或手工改音高时，废弃尚未提交的预测并释放待处理音符。</summary>
        void CancelPending(UVoicePart? part = null) {
            lock (scheduleLock) {
                if (part != null) {
                    if (classicPending.Remove(part, out var classic)) classic.Cancel();
                    if (debounceTokens.Remove(part, out var current)) current.Cancel();
                    pendingNotesByPart.Remove(part);
                    lyricPendingParts.Remove(part);
                    return;
                }
                foreach (var pending in classicPending.Values.ToArray()) pending.Cancel();
                classicPending.Clear();
                foreach (var pending in debounceTokens.Values) pending.Cancel();
                debounceTokens.Clear();
                pendingNotesByPart.Clear();
                lyricPendingParts.Clear();
            }
        }

        void TrackAffectedNotes(UVoicePart part, UNote[] notes) {
            if (notes == null || notes.Length == 0) {
                return;
            }
            if (!pendingNotesByPart.TryGetValue(part, out var set)) {
                set = new HashSet<UNote>();
                pendingNotesByPart[part] = set;
            }
            foreach (var note in notes) {
                set.Add(note);
            }
        }

        void SchedulePart(UVoicePart part, int delayMs) {
            if (disposed || !IsDiffSingerPart(part)) {
                CancelPending(part);
                return;
            }
            CancellationTokenSource cts;
            lock (scheduleLock) {
                if (disposed) {
                    return;
                }
                if (debounceTokens.TryGetValue(part, out var existing)) {
                    existing.Cancel();
                }
                cts = new CancellationTokenSource();
                debounceTokens[part] = cts;
            }
            var token = cts.Token;
            _ = Task.Run(async () => {
                try {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                    RunForPart(part, token);
                } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                } catch (Exception e) {
                    Log.Warning(e, "Real-time pitch generation failed.");
                } finally {
                    lock (scheduleLock) {
                        if (debounceTokens.TryGetValue(part, out var current) && current == cts) {
                            debounceTokens.Remove(part);
                            pendingNotesByPart.Remove(part);
                            lyricPendingParts.Remove(part);
                        }
                    }
                    cts.Dispose();
                }
            });
        }

        void RunForPart(UVoicePart part, CancellationToken cancellationToken) {
            if (cancellationToken.IsCancellationRequested || !IsEnabled) {
                return;
            }
            var settings = GetSettings();
            var project = DocManager.Inst.Project;
            if (!project.parts.Contains(part) || !IsDiffSingerPart(part)) {
                return;
            }
            List<UNote> affectedNotes;
            lock (scheduleLock) {
                if (cancellationToken.IsCancellationRequested || !pendingNotesByPart.TryGetValue(part, out var set) || set.Count == 0) {
                    return;
                }
                affectedNotes = [.. set];
                pendingNotesByPart.Remove(part);
            }
            if (affectedNotes.Count == 0) {
                return;
            }
            pitchLoader.RunLive(project, part, affectedNotes, DocManager.Inst,
                cancellationToken, settings.PitchSteps, settings.FastRealtime);
        }

        public void Dispose() {
            List<CancellationTokenSource> pending;
            lock (scheduleLock) {
                if (disposed) {
                    return;
                }
                disposed = true;
                foreach (var classic in classicPending.Values.ToArray()) classic.Cancel();
                classicPending.Clear();
                pending = debounceTokens.Values.ToList();
                debounceTokens.Clear();
                pendingNotesByPart.Clear();
                lyricPendingParts.Clear();
            }
            foreach (var cts in pending) {
                try {
                    cts.Cancel();
                } catch (ObjectDisposedException) {
                } finally {
                    cts.Dispose();
                }
            }
            if (initialized) {
                DocManager.Inst.RemoveSubscriber(this);
            }
        }

        /// <summary>Classic 由画布直接预览。已有手选音高版本的片段也不接受自动 PITD 回写。</summary>
        internal static bool IsDiffSingerPart(UVoicePart part) {
            if (part == null || part.trackNo < 0 || part.trackNo >= DocManager.Inst.Project.tracks.Count) {
                return false;
            }
            var renderer = DocManager.Inst.Project.tracks[part.trackNo].RendererSettings.Renderer;
            return renderer != null
                && renderer.SupportsRenderPitch
                && renderer.SingerType == USingerType.DiffSinger
                && !PitchTakes.HasVersions(part) && !SingingStore.HasControls(part);
        }
    }
}
