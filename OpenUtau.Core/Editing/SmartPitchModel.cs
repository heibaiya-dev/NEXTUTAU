using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Editing {
    /// <summary>借用用户指定的 DiffSinger 音高源。只预测整句，不改 UTAU 声库、音素、手绘曲线或版本。</summary>
    internal sealed class SmartPitchModel {
        // 同一份快照的对话框与 Live 共享默认种子的原始结果。部分模型在图内采样，
        // 即使种子相同也不能假设两次独立推理逐帧相等。界面只读已发布的不可变引用。
        sealed class Session(USinger source, int steps, long generation, Reference? previous) {
            internal readonly USinger Source = source;
            internal readonly int Steps = steps;
            internal readonly long Generation = generation;
            internal readonly SemaphoreSlim Gate = new(1, 1);
            internal readonly Dictionary<ulong, UMaskedCurve> Results = [];
            internal volatile Reference? Published = previous;
            internal bool MatchesSource => Preferences.Default?.DiffSingerPitchSourceSingerId == Source.Id &&
                Preferences.Default.DiffSingerStepsPitch == Steps &&
                SingerManager.Inst.Singers.TryGetValue(Source.Id, out var singer) && ReferenceEquals(Source, singer);
        }

        static readonly ConditionalWeakTable<UVoicePart, Session> sessions = new();
        readonly UVoicePart part;
        readonly int position;
        readonly Session session;
        readonly RenderPhrase[] phrases;
        readonly Func<RenderPhrase, int, CancellationToken, RenderPitchResult?> predict;
        readonly Lazy<Dictionary<int, RenderPhrase>> byStart;
        readonly Dictionary<ulong, UMaskedCurve> alternate = [];
        int alternateSeed;

        internal string Name => session.Source.LocalizedName;
        internal bool IsCurrent => part.PhonemesUpToDate && part.phraseGeneration == session.Generation &&
            session.MatchesSource && sessions.TryGetValue(part, out var current) && current == session;

        // 不把生成的 Live 音高或 PITD 放入键，否则每次刷新都会再次触发推理。
        internal static ulong InputKey(RenderPhrase phrase, int position) {
            using var stream = new RenderHashStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(position);
            writer.Write(phrase.position);
            writer.Write(phrase.leading);
            // 前面插入音符会改变全局索引；音量、重采样器和包络也不是 dspitch 的输入。
            int first = phrase.notes.Length == 0 ? 0 : phrase.notes[0].noteIndex;
            writer.Write(phrase.phones.Length);
            foreach (var phone in phrase.phones) {
                writer.Write(phone.phoneme ?? string.Empty);
                writer.Write(phone.blendPhoneme ?? string.Empty);
                writer.Write(phone.blendWeight);
                writer.Write(phone.positionMs);
                writer.Write(phone.durationMs);
                writer.Write(phone.noteIndex - first);
                foreach (var tempo in phone.tempos) {
                    writer.Write(tempo.position);
                    writer.Write(tempo.bpm);
                }
            }
            foreach (var note in phrase.notes) {
                writer.Write(note.position);
                writer.Write(note.duration);
                writer.Write(note.positionMs);
                writer.Write(note.endMs);
                writer.Write(note.adjustedTone);
                writer.Write(note.extends < 0 ? -1 : note.extends - first);
            }
            RenderHashStream.WriteCurve(writer, phrase.pitchWithoutVersion);
            return stream.Digest();
        }

        internal sealed record Reference(ImmutableDictionary<ulong, UMaskedCurve> Phrases) {
            internal UMaskedCurve? Find(RenderPhrase phrase, int position) => Phrases.GetValueOrDefault(InputKey(phrase, position));
        }

        internal static Reference? Current(UVoicePart part) => sessions.TryGetValue(part, out var session) &&
            session.MatchesSource ? session.Published : null;

        internal static SmartPitchModel? Capture(UProject project, UVoicePart part) {
            if (string.IsNullOrEmpty(Preferences.Default?.DiffSingerPitchSourceSingerId) || !part.PhonemesUpToDate ||
                    (uint)part.trackNo >= (uint)project.tracks.Count) return null;
            var track = project.tracks[part.trackNo];
            if (!ClassicLivePitch.IsSupported(project, track)) return null;
            var graph = ExpressionGraphProgram.ForTrack(project, track);
            if (graph?.DrivesPitch == true && (!graph.PitchReadsBend || !graph.PitchReadsCurve(Format.Ustx.PITD))) return null;
            var source = DiffSingerPitchSource.TryResolveConfigured(load: false);
            if (source == null) return null;
            lock (part) {
                if (part.phraseAppliedGeneration != part.phraseGeneration || part.renderPhrases.Count == 0) return null;
                if (part.renderPhrases.Any(p => p.phones.Length == 0 || !ReferenceEquals(p.singer, track.Singer))) return null;
                return new SmartPitchModel(part, source, [.. part.renderPhrases], (phrase, seed, token) => {
                    if (!source.Loaded) source.EnsureLoaded();
                    token.ThrowIfCancellationRequested();
                    return new DiffSingerRenderer().LoadRenderedPitchFromSource(phrase, [], source, (uint)seed, token);
                });
            }
        }

        internal SmartPitchModel(UVoicePart part, USinger singer, RenderPhrase[] phrases,
                Func<RenderPhrase, int, CancellationToken, RenderPitchResult?> predict) {
            this.part = part;
            position = part.position;
            this.phrases = phrases;
            this.predict = predict;
            int steps = Preferences.Default.DiffSingerStepsPitch;
            sessions.TryGetValue(part, out var prior);
            if (prior?.Source != singer || prior.Steps != steps) prior = null;
            if (prior == null || prior.Generation != part.phraseGeneration) {
                prior = new Session(singer, steps, part.phraseGeneration, prior?.Published);
                sessions.AddOrUpdate(part, prior);
            }
            session = prior;
            byStart = new(() => {
                Dictionary<int, RenderPhrase> index = [];
                foreach (var phrase in phrases) {
                    foreach (var note in DiffSingerUtils.NotesForPitch(phrase))
                        index[phrase.position - position + note.position] = phrase;
                }
                return index;
            });
        }

        // 仅后台等候，且逐句让出锁。滑杆/生成可插入长片段的 Live 队列，无需重跑刚预测的句子。
        UMaskedCurve Cached(RenderPhrase phrase, ulong key, int seed, CancellationToken token) {
            session.Gate.Wait(token);
            try {
                bool normal = seed == ClassicLivePitch.Seed;
                if (normal && session.Published?.Phrases.TryGetValue(key, out var ready) == true) return ready;
                if (!normal && alternateSeed != seed) {
                    alternate.Clear();
                    alternateSeed = seed;
                }
                var cache = normal ? session.Results : alternate;
                if (cache.TryGetValue(key, out var curve)) return curve;
                curve = PredictPhrase(phrase, seed, token);
                token.ThrowIfCancellationRequested();
                if (!curve.IsEmpty) cache[key] = curve;
                return curve;
            } finally {
                session.Gate.Release();
            }
        }

        // 预览、提交和实时采用相同的整句上下文，只在写入时裁剪选区。换种子丢弃本窗口旧预测。
        internal UMaskedCurve Predict(IEnumerable<int> starts, int seed, CancellationToken token, IProgress<int>? progress = null) {
            token.ThrowIfCancellationRequested();
            var index = byStart.Value;
            var selected = starts.Where(index.ContainsKey).Select(x => index[x]).Distinct().ToArray();
            var result = new UMaskedCurve();
            for (int i = 0; i < selected.Length; ++i) {
                token.ThrowIfCancellationRequested();
                var phrase = selected[i];
                var curve = Cached(phrase, InputKey(phrase, position), seed, token);
                result.runs.AddRange(curve.runs);
                progress?.Report((i + 1) * 80 / selected.Length);
            }
            token.ThrowIfCancellationRequested();
            result.runs.Sort((a, b) => a.x.CompareTo(b.x));
            return result;
        }

        internal sealed record LiveBatch(Reference Predictions, Pipeline.PhraseSource Source,
            List<(int Index, RenderPhrase Phrase)> Updated);

        // 先交付播放头附近的第一句，其余合并刷新。只重建变动乐句，不再次捕获整轨或递增编辑代次。
        internal IEnumerable<LiveBatch> PredictLive(Pipeline.PhraseSource source, int focus, CancellationToken token) {
            if (source.Generation != session.Generation || source.Singing == null ||
                    source.PhraseGroups.Length != phrases.Length) yield break;
            var previous = session.Published;
            var ready = ImmutableDictionary.CreateBuilder<ulong, UMaskedCurve>();
            List<(int Index, ulong Key, int Distance)> pending = [];
            for (int i = 0; i < phrases.Length; ++i) {
                token.ThrowIfCancellationRequested();
                var phrase = phrases[i];
                if (!source.Singing.NeedsPrediction(phrase.position - position, phrase.end - position)) continue;
                var key = InputKey(phrase, position);
                if (previous?.Phrases.TryGetValue(key, out var saved) == true) ready[key] = saved;
                else pending.Add((i, key, Math.Max(0, Math.Max(phrase.position - focus, focus - phrase.end))));
            }
            if (pending.Count == 0) yield break;
            pending.Sort((a, b) => a.Distance != b.Distance ? a.Distance.CompareTo(b.Distance) : a.Index.CompareTo(b.Index));
            var timer = Stopwatch.StartNew();
            Pipeline.PhonemeSource[]? phones = null;
            List<int> changed = [];
            bool first = true;
            for (int i = 0; i < pending.Count; ++i) {
                token.ThrowIfCancellationRequested();
                var (index, key, _) = pending[i];
                var curve = Cached(phrases[index], key, ClassicLivePitch.Seed, token);
                if (!curve.IsEmpty) {
                    ready[key] = curve;
                    changed.Add(index);
                }
                if (changed.Count == 0 || i + 1 < pending.Count && (pending.Count <= 2 || !first && timer.ElapsedMilliseconds < 650))
                    continue;
                var predictions = new Reference(ready.ToImmutable());
                var next = source.WithLivePitch(predictions);
                phones ??= source.DrivenPhonemes();
                List<(int, RenderPhrase)> updates = new(changed.Count);
                foreach (int j in changed) {
                    token.ThrowIfCancellationRequested();
                    var group = next.PhraseGroups[j];
                    updates.Add((j, new RenderPhrase(next, phones, group.Start, group.End)));
                }
                token.ThrowIfCancellationRequested();
                yield return new LiveBatch(predictions, next, updates);
                first = false;
                timer.Restart();
                changed.Clear();
            }
        }

        internal bool PublishLive(UProject project, LiveBatch batch, CancellationToken token) {
            if (token.IsCancellationRequested || !project.parts.Contains(part) || !IsCurrent ||
                    !ClassicLivePitch.IsEnabled(part) || (uint)part.trackNo >= (uint)project.tracks.Count ||
                    !ClassicLivePitch.IsSupported(project, project.tracks[part.trackNo])) return false;
            lock (part) {
                if (part.phraseAppliedGeneration != batch.Source.Generation || part.renderPhrases.Count != phrases.Length ||
                        batch.Updated.Any(item => part.renderPhrases[item.Index] != phrases[item.Index])) return false;
                session.Published = batch.Predictions;
                Pipeline.DocumentSnapshotStore.Inst.SetPart(part, batch.Source);
                foreach (var (index, phrase) in batch.Updated) part.renderPhrases[index] = phrase;
                PlaybackManager.Inst.MixPlanner.SetCurrentPhrases(part, part.renderPhrases.Select(p => p.hash));
                part.SetRenderMixComplete(false);
            }
            RenderView.Inst.InvalidateAll();
            DocManager.Inst.ExecuteCmd(new PhrasesUpdatedNotification(part) { LivePitchOnly = true });
            DocManager.Inst.ExecuteCmd(new PreRenderNotification(part));
            return true;
        }

        UMaskedCurve PredictPhrase(RenderPhrase phrase, int seed, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var curve = new UMaskedCurve();
            try {
                var prediction = predict(phrase, seed, token);
                token.ThrowIfCancellationRequested();
                if (prediction == null) return curve;
                int origin = phrase.position - position;
                List<(int x, float y)> frames = [];
                LoadRenderedPitch.CollectRenderedPitch(prediction, origin, phrase.duration, [], frames);
                LoadRenderedPitch.RepairBorrowedAttack(phrase, origin, frames);
                Dictionary<int, float> offsets = [];
                LoadRenderedPitch.CollectTakeOffsets(phrase, origin, frames, 0, offsets, -1200, 1200);
                curve.SetValues(offsets.Select(p => (p.Key, p.Value)));
                foreach (var run in curve.runs) {
                    // 外借模型把填充/气口的 F0 带到可发声区时，末端偶尔会在几十毫秒内掉一个八度。
                    // 仅处理发声段边缘，不压缩音身或跨音滑动；无声帧仍保持空缺。
                    EaseEdge(run, phrase, position, release: false);
                    EaseEdge(run, phrase, position, release: true);
                }
                GuardRegister(curve, phrase, position);
            } catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException)) {
                Log.Warning(error, "UTAU pitch source unavailable at {Position}; using local pitch.", phrase.position);
            }
            return curve;
        }

        // 外借模型可能把辅音或填充段误唱成低八度，且常在首帧之后才到达谷底。
        // 看前后真实音程给滑音留空间，只在超出谱面可达音区时柔和收束，不硬裁整条曲线。
        static void GuardRegister(UMaskedCurve curve, RenderPhrase phrase, int position) {
            var notes = DiffSingerUtils.NotesForPitch(phrase);
            if (notes.Length == 0) return;
            int note = 0;
            foreach (var run in curve.runs) {
                for (int i = 0; i < run.ys.Length; ++i) {
                    float delta = run.ys[i];
                    if (Math.Abs(delta) <= 125) continue;
                    int tick = position + run.x + i * UCurve.interval;
                    double ms = phrase.timeAxis.TickPosToMsPos(tick);
                    while (note + 1 < notes.Length && ms >= notes[note + 1].positionMs) note++;
                    double frame = (tick - phrase.position + phrase.leading) / (double)UCurve.interval;
                    int k = Math.Clamp((int)frame, 0, phrase.pitchWithoutVersion.Length - 1);
                    double basis = phrase.pitchWithoutVersion[k];
                    if (k + 1 < phrase.pitchWithoutVersion.Length) basis += (frame - k) * (phrase.pitchWithoutVersion[k + 1] - basis);
                    int sign = Math.Sign(delta);
                    double Reach(int n, double gap) {
                        double weight = Math.Clamp(1 - Math.Max(0, gap - 35) / 100, 0, 1);
                        return (notes[n].adjustedTone * 100 - basis) * sign * weight * weight * (3 - 2 * weight);
                    }
                    double room = Math.Max(0, Reach(note, 0));
                    if (note > 0) room = Math.Max(room, Reach(note - 1, ms - notes[note - 1].endMs));
                    if (note + 1 < notes.Length) room = Math.Max(room, Reach(note + 1, notes[note + 1].positionMs - ms));
                    double excess = Math.Abs(delta) - room - 125;
                    if (excess > 0) run.ys[i] = (float)(sign * (room + 125 + 65 * Math.Tanh(excess / 65)));
                }
            }
        }

        static void EaseEdge(UMaskedRun run, RenderPhrase phrase, int position, bool release) {
            int edge = release ? run.End : run.x;
            double edgeMs = phrase.timeAxis.TickPosToMsPos(position + edge);
            double span = Math.Abs(edgeMs - phrase.timeAxis.TickPosToMsPos(position + (release ? run.x : run.End)));
            if (span <= 0) return;
            float peak = 0;
            int index = release ? run.ys.Length - 1 : 0;
            int step = release ? -1 : 1;
            double Distance(int i) => Math.Abs(phrase.timeAxis.TickPosToMsPos(position + run.x + i * UCurve.interval) - edgeMs);
            for (int i = index; (uint)i < run.ys.Length && Distance(i) < Math.Min(55, span * .3); i += step)
                peak = Math.Max(peak, Math.Abs(run.ys[i]));
            double severity = Math.Clamp((peak - (release ? 65 : 145)) / 225d, 0, 1);
            if (severity == 0) return;
            double fade = Math.Min(span * .4, (release ? 42 : 30) + 90 * severity);
            for (int i = index; (uint)i < run.ys.Length; i += step) {
                double t = Distance(i) / fade;
                if (t >= 1) break;
                run.ys[i] *= (float)(1 - severity * (1 - t * t * (3 - 2 * t)));
            }
        }
    }
}
