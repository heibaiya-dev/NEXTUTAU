using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Editing {
    /// <summary>钢琴卷帘、触屏面板与助手共用的力度和音色预设。相同种子可复现同一演唱。</summary>
    public sealed record SmartPitchSettings(int Expression = 64, int Vibrato1 = 36, int Vibrato2 = 24,
            int Transition = 18, int? Seed = null, bool PitchCorrection = true, bool ReplaceExisting = false) {
        /// <summary>借用 DiffSinger 音高源的比例；未配置或缺少发声帧时仍用本地乐句。</summary>
        public int ModelMix { get; init; } = 85;
        /// <summary>起颤位置占发音总时长的百分比，100 表示不自动起颤。</summary>
        public int VibratoStart { get; init; } = 24;
        /// <summary>一轮颤音的周期，单位为毫秒。</summary>
        public int VibratoPeriod { get; init; } = 145;

        public static SmartPitchSettings Gentle { get; } = new(32, 4, -36, -24);
        public static SmartPitchSettings Natural { get; } = new();
        public static SmartPitchSettings Strong { get; } = new(88, 58, 42, 48);

        internal void Validate() {
            if (ModelMix is < 0 or > 100) throw new ArgumentException("模型混合量须为 0–100%。");
            if (VibratoStart is < 0 or > 100 || VibratoPeriod is < 100 or > 240)
                throw new ArgumentException("起颤位置须为 0–100%，颤音周期须为 100–240 毫秒。");
            if (Expression is < 0 or > 100 || Vibrato1 is < -100 or > 100 || Vibrato2 is < -100 or > 100
                    || Transition is < -100 or > 100 || Seed < 0)
                throw new ArgumentException("表现力须为 0–100，颤音和衔接须为 −100–100，随机种子须为 0–2147483647 的整数。");
        }
    }

    /// <summary>预览的片段内位置和相对于默认值的偏移，均可随本地会话保存。</summary>
    public readonly record struct PitchPreviewPoint(int Tick, int Cents);

    /// <summary>一个音符或一个连续区间的真实偏移。很长的区间只预览开头。</summary>
    public sealed record SmartPitchPreview(int NoteIndex, int PeakCents, bool Excerpt,
        IReadOnlyList<PitchPreviewPoint> Points, bool DryRun = false, int? Seed = null) {
        public bool UsedDiffSinger { get; init; }
    }

    /// <summary>本地智能音高线。准备和提交在界面线程执行，生成只访问快照。</summary>
    public static class SmartPitch {
        public const int MaxNotes = 1024;
        public static int NewSeed() => (int)Random.Shared.NextInt64((long)int.MaxValue + 1);

        /// <summary>智能音高沿用片段的 Live 唱法，用户仍可自行换种子重录，不改动 Live 设置。</summary>
        public static SmartPitchSettings DefaultsFor(UVoicePart part) =>
            ClassicLivePitch.GetSettings(part) with { Seed = ClassicLivePitch.Seed };

        /// <summary>锁定目标音符及其前后文，不改变工程。</summary>
        public static Job Prepare(UProject project, UVoicePart part, IReadOnlyCollection<UNote> selection,
                SmartPitchSettings? settings = null) {
            settings ??= DefaultsFor(part);
            settings.Validate();
            var snapshot = new PitchEditSnapshot(project, part, selection, captureArticulations: true);
            return new Job(snapshot, settings, SmartPitchModel.Capture(project, part));
        }

        /// <summary>同音组控制重音；其中每个字与其延音共享一条不重启的持音包络。</summary>
        internal readonly record struct Target(int Index, int First, int Last, int Accent,
                int Head, int Tail, bool HasVibrato, double BendUntil) {
            internal bool Shared => Accent >= 0;
        }

        public sealed class Job {
            readonly PitchEditSnapshot snapshot;
            readonly Score score;
            readonly SmartPitchSettings settings;
            readonly int seed;
            readonly Target[] eligible;
            readonly int selectedCount;
            readonly Target[] unpainted;
            readonly SmartPitchModel? model;
            public string? ModelName => model?.Name;
            public PitchPlaybackHint PlaybackHint => snapshot.PlaybackHint;
            internal string PlaybackNotice => snapshot.PlaybackNotice;

            internal Job(PitchEditSnapshot snapshot, SmartPitchSettings settings, SmartPitchModel? model) {
                this.snapshot = snapshot;
                this.settings = settings;
                seed = settings.Seed ?? ClassicLivePitch.Seed;
                List<int> indices = [];
                for (int i = 0; i < snapshot.Notes.Length; i++) {
                    var n = snapshot.Notes[i];
                    if (n.Selected) selectedCount++;
                    if (!n.Rest && !n.Overlaps && n.Start >= 0 && n.End <= snapshot.Duration && n.End - n.Start >= ToolContext.MinNoteDuration)
                        indices.Add(i);
                }
                score = new Score(snapshot.Notes, snapshot.Axis, snapshot.Position, snapshot.UsesBend, snapshot.Articulations!);
                // Live 在选区外继续唱，保存局部版本不能改变同音重音和延音相位。
                // 没有实时层时仍在保护区边缘收束，以免手绘线和生成线之间突跳。
                bool live = snapshot.LiveEnabled;
                if (!live) indices.RemoveAll(i => !snapshot.Notes[i].Selected);
                var plan = score.Plan(indices);
                eligible = live ? [.. plan.Where(t => snapshot.Notes[t.Index].Selected)] : plan;
                if (snapshot.Original == null) {
                    unpainted = eligible;
                } else {
                    bool Painted(int i) => snapshot.HasCurve(snapshot.Notes[i].Start, snapshot.Notes[i].End);
                    if (live) unpainted = [.. eligible.Where(t => !Painted(t.Index))];
                    else unpainted = indices.RemoveAll(Painted) == 0 ? eligible : score.Plan(indices);
                }
                this.model = model;
            }

            /// <summary>当前覆盖选项下可预览的音符总数，不含重叠和无效音符。</summary>
            public int PreviewCount(bool replaceExisting) => (replaceExisting ? eligible : unpainted).Length;

            /// <summary>只绘制一个音符。模型模式须从后台调用；预览和生成使用相同的整句选区掩码。</summary>
            public SmartPitchPreview? Preview(SmartPitchSettings options, int index = 0, CancellationToken token = default) {
                options.Validate();
                token.ThrowIfCancellationRequested();
                var candidates = options.ReplaceExisting ? eligible : unpainted;
                if ((uint)index >= (uint)candidates.Length) return null;
                Target target = candidates[index];
                int i = target.Index;
                var envelope = score.Shape(target, options, options.Seed ?? seed);
                var prediction = envelope.ModelMix == 0 || options.Expression == 0 ? null
                    : model?.Predict([snapshot.Notes[i].Start], options.Seed ?? seed, token);
                var points = DrawNote(envelope, token, prediction, preview: true);
                return new SmartPitchPreview(i, points.Max(p => Math.Abs(p.Y - snapshot.Baseline)),
                    points[^1].X != snapshot.Notes[i].End - 1,
                    [.. points.Select(p => new PitchPreviewPoint(p.X, p.Y - snapshot.Baseline))]) {
                    UsedDiffSinger = envelope.ModelMix > 0 && prediction?.runs.Any(r => r.x < envelope.End && r.End >= envelope.Start) == true,
                };
            }

            /// <summary>复用预览时的工程快照，避免确认期间的其他操作改变实际编辑目标。</summary>
            public Job WithSettings(SmartPitchSettings options) {
                options.Validate();
                return new Job(this, options);
            }

            private Job(Job original, SmartPitchSettings options) {
                snapshot = original.snapshot;
                score = original.score;
                settings = options;
                seed = options.Seed ?? original.seed;
                eligible = original.eligible;
                selectedCount = original.selectedCount;
                unpainted = original.unpainted;
                model = original.model;
            }

            /// <summary>只替换所选音符的版本偏移，已有音符颤音和手绘 PITD 独立保留。</summary>
            public Result Generate(CancellationToken cancellationToken = default, IProgress<int>? progress = null) {
                cancellationToken.ThrowIfCancellationRequested();
                List<ExpressionCurveShape> shapes = [];
                int processed = 0, reported = 0, peak = 0;
                var candidates = settings.ReplaceExisting ? eligible : unpainted;
                int preserved = eligible.Length - candidates.Length;
                var envelopes = settings.Expression == 0 ? Array.Empty<Score.Envelope>()
                    : candidates.Select(t => score.Shape(t, settings, seed)).ToArray();
                var prediction = settings.ModelMix == 0 || envelopes.Length == 0 ? null
                    : model?.Predict(envelopes.Where(e => e.ModelMix > 0).Select(e => e.Start), seed, cancellationToken, progress);
                if (prediction != null) reported = 80;
                foreach (var envelope in envelopes) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var points = DrawNote(envelope, cancellationToken, prediction);
                    int deviation = points.Max(p => Math.Abs(p.Y - snapshot.Baseline));
                    // 整数预览可能把短促的小幅偏移压成直线，不用它决定是否写入版本。
                    shapes.Add(new ExpressionCurveShape(envelope.Start, envelope.End, points));
                    peak = Math.Max(peak, deviation);
                    int start = prediction == null ? 0 : 80;
                    int percent = start + ++processed * (92 - start) / candidates.Length;
                    if (percent > reported) progress?.Report(reported = percent);
                }
                cancellationToken.ThrowIfCancellationRequested();
                // 压缩折线只用于编辑器预览；保存和 Live 读取相同的浮点采样。
                var samples = new Score.Sampler(envelopes, snapshot.Axis, snapshot.Position,
                    snapshot.Min - snapshot.Baseline, snapshot.Max - snapshot.Baseline, prediction: prediction);
                var take = PitchTakes.Overlay(snapshot.VersionBasis, shapes.Select(s => (s.Start, s.End)),
                    tick => samples.Read(tick), cancellationToken);
                if (take == null) shapes.Clear();
                var curve = take == null ? null
                    : ExpressionCurveEdit.OverlayShapes(snapshot.Descriptor, snapshot.Original, shapes, snapshot.Baseline);
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(100);
                return new Result(snapshot, curve, take, shapes, selectedCount - shapes.Count, preserved, peak, seed,
                    samples.UsedModel ? model : null);
            }

            IReadOnlyList<(int X, int Y)> DrawNote(Score.Envelope shape, CancellationToken token,
                    UMaskedCurve? prediction, bool preview = false) {
                int lastTick = shape.End - 1;
                int step = Math.Clamp((shape.End - shape.Start) / 18, 1, UCurve.interval);
                int previewTicks = 4096 / step * step;
                bool passedPreview = false;
                var line = new PitchLineBuilder(1.2);
                for (int tick = shape.Start; ; tick = (int)Math.Min((long)tick + step, lastTick)) {
                    token.ThrowIfCancellationRequested();
                    double at = snapshot.AtMs(tick);
                    double offset = shape.Sample(tick, at, prediction, out _);
                    // 截断点也必须是最终曲线上的真实锚点，避免压缩改变预览末点。
                    bool cutoff = !passedPreview && (tick - shape.Start >= previewTicks || at - shape.StartMs >= 2500);
                    line.Add(tick, (int)Math.Clamp(Math.Round(snapshot.Baseline + offset), snapshot.Min, snapshot.Max), cutoff);
                    if (tick == lastTick || preview && cutoff) break;
                    passedPreview |= cutoff;
                }
                return line.Finish();
            }
        }

        /// <summary>预览、独立版本和实时模式复用同一组音符与时轴。逐音计算后只保留数值参数。</summary>
        internal sealed class Score(PitchEditSnapshot.Note[] notes, TimeAxis axis, int position, bool usesBend,
                Dictionary<int, PitchEditSnapshot.Articulation> articulations) {
            double AtMs(int tick) => axis.TickPosToMsPos(position + (double)tick);

            // 在裁剪选区前读完整乐句。只存相对音区和两侧气口，局部重录不会把选区边缘当成起句。
            readonly (double Center, double In, double Out)[] phrasing = Phrasing(notes, axis, position);

            static bool Joined(PitchEditSnapshot.Note left, PitchEditSnapshot.Note right) =>
                left.End == right.Start && !left.Overlaps && !right.Overlaps && !left.Rest && !right.Rest;

            static (double Center, double In, double Out)[] Phrasing(PitchEditSnapshot.Note[] notes, TimeAxis axis, int position) {
                var result = new (double Center, double In, double Out)[notes.Length];
                int previous = -1;
                for (int i = 0; i < notes.Length; i++) {
                    if (notes[i].Rest) continue;
                    int first = i;
                    double low = notes[i].Tone, high = low;
                    while (i + 1 < notes.Length && Joined(notes[i], notes[i + 1])) {
                        i++;
                        low = Math.Min(low, notes[i].Tone);
                        high = Math.Max(high, notes[i].Tone);
                    }
                    Array.Fill(result, ((low + high) * .5, 0d, 0d), first, i - first + 1);
                    // 短断音也断开滑音，但不等于重新吸满一口气。连续 SP/AP 与等长空白同样处理。
                    if (previous < 0) result[first].In = 1;
                    else {
                        double gap = axis.TickPosToMsPos(position + (double)notes[first].Start)
                            - axis.TickPosToMsPos(position + (double)notes[previous].End);
                        result[previous].Out = result[first].In = Smooth(gap / 220);
                    }
                    previous = i;
                }
                if (previous >= 0) result[previous].Out = 1;
                return result;
            }

            /// <summary>按升序读取片段网格。每次渲染有自己的游标，版本与 Live 只在此处做限幅。</summary>
            internal struct Sampler(Envelope[] shapes, TimeAxis axis, int position, float min, float max,
                    int first = 0, UMaskedCurve? prediction = null) {
                private int index = first;
                internal bool UsedModel { get; private set; }

                internal float? Read(int tick) {
                    while (index < shapes.Length && shapes[index].End <= tick) index++;
                    if (index == shapes.Length || tick < shapes[index].Start) return null;
                    double ms = axis.TickPosToMsPos(position + (double)tick);
                    double value = shapes[index].Sample(tick, ms, prediction, out bool predicted);
                    UsedModel |= predicted;
                    return (float)Math.Clamp(value, min, max);
                }
            }

            /// <summary>先分同音组，再按实际发音分字。传入的音符序列中断时重新分组。</summary>
            internal Target[] Plan(List<int> indices) {
                Target[] targets = new Target[indices.Count];
                for (int p = 0; p < indices.Count;) {
                    int first = indices[p], last = first;
                    while (p + 1 < indices.Count && indices[p + 1] == last + 1 &&
                            notes[last].End == notes[last + 1].Start && Math.Abs(notes[last + 1].Tone - notes[first].Tone) < .25) {
                        last++;
                        p++;
                    }
                    double start = AtMs(notes[first].Start), end = AtMs(notes[last].End);
                    double best = 0;
                    int accent = -1, syllables = 0;
                    for (int head = first; head <= last;) {
                        int tail = head;
                        while (tail < last && notes[tail + 1].Extender) tail++;
                        double from = AtMs(notes[head].Start), to = AtMs(notes[tail].End);
                        double weight = (to - from) * (1 - .35 * Math.Abs((from - start + to - end) / Math.Max(1, end - start)));
                        if (!notes[head].Extender && weight > best) {
                            best = weight;
                            accent = head;
                        }
                        bool vibrato = false;
                        double bendUntil = 0;
                        for (int i = head; i <= tail; i++) {
                            vibrato |= notes[i].Vibrato;
                            if (notes[i].BendEndMs > 0) bendUntil = Math.Max(bendUntil, AtMs(notes[i].Start) - from + notes[i].BendEndMs);
                        }
                        for (int i = head; i <= tail; i++)
                            targets[p - last + i] = new Target(i, first, last, -1, head, tail, vibrato, bendUntil);
                        syllables++;
                        head = tail + 1;
                    }
                    if (syllables >= 3 && accent >= 0) {
                        for (int i = p - last + first; i <= p; i++) targets[i] = targets[i] with { Accent = accent };
                    }
                    p++;
                }
                return targets;
            }

            /// <summary>同一交界两边共用目标滑音。慢速可超出原生的 ±40 ms，只叠加两者的差值。</summary>
            internal readonly record struct Join(bool Connected, bool Repeat, int Start = 0, int Center = 0, int End = 0,
                    double Rate = 1, double Cents = 0) {
                internal double Correction(int tick, int oppositeEdge) {
                    if (Cents == 0) return 0;
                    double shifted = Center + (tick - Center) * Rate;
                    if (tick <= Start && shifted <= Start || tick >= End && shifted >= End) return 0;
                    double fade = Smooth(2d * (tick - oppositeEdge) / (Center - oppositeEdge));
                    return fade * (MusicMath.SinEasingInOut(Start, End, 0, Cents, Math.Clamp(shifted, Start, End))
                        - MusicMath.SinEasingInOut(Start, End, 0, Cents, Math.Clamp(tick, Start, End)));
                }
            }

            /// <summary>按较短一音限制转音时长，大跳和一字多音略放宽。跨休止符不连滑。</summary>
            Join TransitionAt(int rightIndex, SmartPitchSettings options, double snap) {
                if (rightIndex <= 0 || rightIndex >= notes.Length) return default;
                var left = notes[rightIndex - 1];
                var right = notes[rightIndex];
                if (!Joined(left, right)) return default;
                double delta = right.Tone - left.Tone;
                bool repeat = Math.Abs(delta) < .25;
                if (repeat || !right.StandardBend || !usesBend)
                    return new Join(true, repeat && !right.Extender && right.StandardBend);

                double centerMs = AtMs(right.Start);
                double shorter = Math.Min(centerMs - AtMs(left.Start), AtMs(right.End) - centerMs);
                // 五度以上继续按音程留出行程，避免八度跳进和小六度挤在同一时窗。
                double distance = Math.Abs(delta);
                double width = 58 + 2.5 * Math.Min(7, distance) + 6 * Math.Clamp(distance - 7, 0, 10)
                    + (right.Extender ? 6 : 0);
                if (!right.Extender && articulations.TryGetValue(right.Start, out var timing))
                    width += .08 * timing.LeadMs;
                double stretch = 1 - options.Transition * (options.Transition < 0 ? .0075 : .0045);
                // 咬字时允许快速换音；连元音和刻意的慢滑保持原来的宽度。
                double bite = right.Extender ? 0 : snap * Smooth((shorter - 38) / 65);
                // 密集经过音不强制抢拍，大跳需要更长的过渡而非更陡的台阶。
                double legato = Math.Max(1 - Smooth((shorter - 100) / 210), Smooth((Math.Abs(delta) - 3) / 6));
                stretch *= (1 - .42 * bite) * (1 + .36 * legato);
                width = Math.Clamp(Math.Min(width * stretch, shorter * .8), 18, 144);
                // 与渲染器使用相同的取整和插值。以分界 tick 为轴，变速点处也不移动音头。
                int start = axis.MsPosToTickPos(centerMs - 40) - position;
                int end = axis.MsPosToTickPos(centerMs + 40) - position;
                // 加速时也逐渐交出原生滑音的残余权重，避免到达目标宽度后仍拖着慢尾。
                double blend = 1 - Math.Pow(1 - options.Expression / 100d, 2);
                blend += (1 - blend) * bite * Smooth(options.Transition / 100d);
                // 极短音保留原滑音，不在少量采样点内强行压缩大跳。
                double rate = 80 / width;
                double cents = delta * 100 * blend * Smooth((shorter - 32) / 68);
                // 加速时限制变速量，避免大跳的速度越快反而越晚到音；减速时保留滑音长度。
                double slope = Math.Abs(cents * (rate - 1)) / (300 + 900 * bite);
                if (rate > 1) rate = 1 + (rate - 1) / Math.Sqrt(1 + slope * slope);
                else if (slope > 1) cents /= slope;
                return new Join(true, false, start, right.Start, end, rate, cents);
            }

            // 只在相邻慢速节点间平滑漂移，不按采样点加噪声。相位、深度和音身共用这套插值。
            static double Wander(uint seed, double u) {
                int k = (int)Math.Floor(u);
                double a = (Mix(seed, k, 0, 0) & 65535) / 32767.5 - 1;
                double b = (Mix(seed, k + 1, 0, 0) & 65535) / 32767.5 - 1;
                return a + (b - a) * Smooth(u - k);
            }

            /// <summary>两个深度控制同一相位的尾颤。加强量在后半段渐入，避免两个不同频率互相拍击。</summary>
            internal readonly record struct Tail(double Start, double Duration, double Period, double Depth, double Extra, uint Seed) {
                internal double Sample(double ms) {
                    if (ms <= Start || ms >= Start + Duration) return 0;
                    double t = (ms - Start) / Duration;
                    // 保留短持音中间的一整次摆动；长音的淡入淡出不随音长无限拉宽。
                    double envelope = Smooth((ms - Start) / Math.Min(Duration * .32, Period * 1.4))
                        * Smooth((Start + Duration - ms) / Math.Min(Duration * .16, Period * .7));
                    // 每个元音的气息各自起伏。相位只在标称周期两侧小幅游移，不累积走速。
                    double cycles = (ms - Start) / Period;
                    double phase = cycles + .08 * Wander(Seed, cycles / 2.5);
                    double swell = .94 + .06 * Wander(Seed ^ 0x9e3779b9u, cycles / 3);
                    return envelope * swell * (Depth + Extra * Smooth((t - .1) / .55)) * Math.Sin(Math.Tau * phase);
                }
            }

            /// <summary>按整段同字持音决定起颤时刻，跨延音保持相位，不覆盖手动颤音或尾部弯音。</summary>
            Tail PlanTail(Target target, SmartPitchSettings options, double length, Join outgoing, double delay,
                    double release, bool passing, uint seed) {
                if (target.HasVibrato || options.VibratoStart == 100 ||
                    options.Vibrato1 == -100 && options.Vibrato2 == -100) return default;
                if (outgoing.Connected && notes[target.Tail + 1].Extender) return default;
                // 长字接同音短字时，不能把起颤资格让给最后一个短字。等长连唱不逐字起颤。
                if (target.Shared && target.Head != target.Accent) return default;
                if (target.Tail < target.Last) {
                    double nextLength = AtMs(notes[target.Tail + 1].End) - AtMs(notes[target.Tail].End);
                    if (length < nextLength * 1.25) return default;
                }
                // 颤音在下一次滑音或气口的下落峰前收住，不让最后半轮摆动把尾音又顶起来。
                double period = options.VibratoPeriod;
                double start = delay + (length - delay) * options.VibratoStart / 100;
                double end = length - (outgoing.Cents != 0 ? Math.Clamp(40 / outgoing.Rate, 18, 72) : Math.Max(18, .45 * release));
                double cycles = (end - start) / period;
                if (cycles < 1 || usesBend && target.BendUntil > start) return default;
                // 到达自然力度时已有明显的音身起伏；继续推高力度仍为强唱留出余量。
                double amount = options.Expression / 100d * (1.5 - .5 * options.Expression / 100d)
                    * Smooth((cycles - 1) / .34);
                double primary = (options.Vibrato1 + 100) / 200d;
                double secondary = (options.Vibrato2 + 100) / 200d;
                // 普通持音至少留两轮，顺阶经过音再多等一轮；明确推高深度时仍可唱短颤。
                double explicitDepth = Smooth((Math.Max(options.Vibrato1, options.Vibrato2) - 55) / 45d);
                double held = Smooth((end - delay - 320) / 330) * Smooth((cycles - (passing ? 3 : 2)) / .8);
                amount *= explicitDepth + (1 - explicitDepth) * held * (outgoing.Connected ? .52 : .64);
                if (amount == 0) return default;
                return new Tail(start, end - start, period, amount * 84 * primary, amount * 24 * secondary, seed);
            }

            /// <summary>只在落音附近给一个短促的回弹，不改变音身的音准和尾颤。</summary>
            internal readonly record struct Landing(double Start, double Duration, double Depth) {
                internal double Sample(double ms) => Duration > 0 ? Depth * Gesture((ms - Start) / Duration, .32) : 0;
            }

            /// <summary>在毫秒时轴上采样。短音的换音互相淡出，延音边界不回零、不重启颤音。</summary>
            internal readonly record struct Envelope(int Start, int End, double StartMs, double EndMs,
                    int HeadTick, int TailTick, double From, double Length, Join In, Join Out,
                    double Onset, double DelayMs, double AttackMs, Landing Hit, double Exit, double ReleaseMs, Tail Vibrato,
                    double BodyStart, double BodyLength, double Apex, double Gain, double Drift, uint Seed,
                    double ModelMix, double ModelGain, bool ProtectTail) {
                internal double Sample(int tick, double at, UMaskedCurve? prediction, out bool predicted) {
                    double local = Sample(tick, at);
                    predicted = false;
                    if (ModelMix == 0 || prediction == null || !prediction.TrySample(tick, out float delta) || !float.IsFinite(delta))
                        return local;
                    // 模型的音高已含滑音和尾颤，混合的是相对同一基线的两次演唱，而非两条曲线相加。
                    double mix = ModelMix;
                    if (ProtectTail) mix *= Smooth((From + Length - at) / 85);
                    predicted = mix > 0;
                    return local + mix * (delta * ModelGain - local);
                }

                internal double Sample(int tick, double at) {
                    if (tick == End - 1) at = EndMs;
                    double body = Gesture((at - BodyStart) / BodyLength, Apex);
                    double offset = body * (Gain + Drift * Wander(Seed, (at - BodyStart) / 365));
                    if (tick == HeadTick || tick == TailTick - 1) return offset;
                    double ms = at - From;
                    int joinTick = tick == End - 1 ? End : tick;
                    return offset + In.Correction(joinTick, TailTick - 1) + Out.Correction(joinTick, HeadTick)
                        + Onset * Gesture((ms - DelayMs) / AttackMs, .3) + Hit.Sample(ms)
                        + Exit * Gesture((Length - ms) / ReleaseMs, .34) + Vibrato.Sample(ms);
                }
            }

            /// <summary>音头跟随换气、重音及咬字；同字延音使用整段时长，拆分音符不会改变唱法。</summary>
            internal Envelope Shape(Target target, SmartPitchSettings options, int randomSeed) {
                var note = notes[target.Index];
                var head = notes[target.Head];
                var tail = notes[target.Tail];
                double from = AtMs(head.Start), to = AtMs(tail.End);
                double length = Math.Max(1, to - from);
                double strength = options.Expression / 100d;
                // 轻柔预设保留松弛感，负向衔接逐步退回长滑音，两侧用同一个速度。
                double drive = Smooth((strength - .18) / .76);
                double snap = drive * Smooth((options.Transition + 80) / 80d);
                var incoming = TransitionAt(target.Head, options, snap);
                var outgoing = TransitionAt(target.Tail + 1, options, snap);
                uint hash = Mix((uint)randomSeed, head.Start, tail.End, head.Tone);
                double color = ((hash >> 8) & 255) / 255d - .5;
                double weight = .92 + ((hash >> 16) & 255) / 255d * .16;

                double articulation = strength * weight * Smooth((length - 32) / (135 - 54 * drive));
                double sustain = Smooth((length - 185) / 95);
                double rise = incoming.Connected ? head.Tone - notes[target.Head - 1].Tone : 0;
                double fall = outgoing.Connected ? tail.Tone - notes[target.Tail + 1].Tone : 0;
                bool passing = rise * fall < 0 && Math.Max(Math.Abs(rise), Math.Abs(fall)) < 4;
                double height = Math.Clamp((head.Tone - phrasing[target.Head].Center) / 4, -1, 1);
                double breathIn = phrasing[target.Head].In, breathOut = phrasing[target.Tail].Out;
                // 高处起句少下探。同音换字后若马上下行，先轻提再放松；长串同音只给一个重音。
                double onset = -(48 + 100 * drive) * breathIn * (1 - .3 * Math.Max(0, height));
                if (incoming.Repeat) {
                    onset = target.Shared ? (target.Head == target.Accent ? -(17 + 43 * drive) : 0)
                        : -(30 + 25 * drive) * sustain * (1 - 1.55 * Smooth(fall / 2));
                }
                onset *= articulation;
                // 正偏移的发声点之后再起音；负偏移不越过选区。辅音较长时放宽起音回稳时间。
                var timing = articulations.GetValueOrDefault(head.Start);
                double delay = Math.Clamp(AtMs(head.Start + timing.OffsetTicks) - from, 0, Math.Min(85, length * .2));
                double attackMs = Math.Min(length * (.42 - .12 * drive),
                    (incoming.Repeat ? 82 : 105) * (1 - .48 * drive) * weight + .18 * timing.LeadMs);
                // 低处收句多放一点，长元音提前松气。用户已画到尾部时不再叠一次收音。
                double releaseMs = Math.Min(length * .32, (112 - 32 * drive + 60 * sustain) * weight);
                double exit = usesBend && target.BendUntil > length - releaseMs ? 0
                    : -(28 - 14 * drive - 8 * height) * breathOut * articulation;
                var vibrato = PlanTail(target, options, length, outgoing, delay, releaseMs * breathOut, passing, hash);

                double bodyStart = from, bodyLength = length;
                Landing PlanLanding() {
                    if (!head.StandardBend || head.Extender || drive == 0) return default;
                    if (incoming.Cents == 0) {
                        if (onset == 0) return default;
                        double after = delay + .68 * attackMs;
                        double lift = -onset * (target.Shared ? .32 : .62);
                        return new Landing(after, Math.Min(108, length * .7 - after), drive * lift);
                    }
                    // 经过音直接落稳，把回弹集中在折返、大跳、句尾和较长的音上。
                    bool accent = rise * fall > 0 || Math.Abs(rise) >= 4 || !outgoing.Connected;
                    double emphasis = (accent ? 1 : (passing ? .2 : .55) * sustain) * (.3 + .7 * sustain);
                    double start = Math.Max(delay, 9 + .1 * timing.LeadMs);
                    double depth = (rise > 0 ? 1 : -.8) * (30 + 8 * Math.Min(6, Math.Abs(rise)))
                        * snap * weight * emphasis * Smooth(Math.Abs(incoming.Cents) / 95) * Smooth((length - 50) / 80);
                    // 短音在音头完成动作，避免连续经过音的音身一直晃动。
                    double duration = Math.Min(90 + 24 * emphasis, length * (.31 + .24 * sustain) - start);
                    return new Landing(start, duration, depth);
                }

                // 顺阶时相邻音程往往抵消，借整句音区带出走向；持音和折返不再额外拔高。
                double contour = Math.Clamp((rise + fall) / 7 + (passing ? .45 * height : 0), -.75, .75) + .45 * color;
                double apex = .47 + .18 * color;
                if (target.Shared) {
                    bodyStart = AtMs(notes[target.First].Start);
                    bodyLength = Math.Max(1, AtMs(notes[target.Last].End) - bodyStart);
                    var accent = notes[target.Accent];
                    double center = (AtMs(accent.Start) + AtMs(accent.End)) * .5;
                    apex = Math.Clamp((center - bodyStart) / bodyLength, .3, .7);
                    // 把部分整体抬升分给各字的回弹，避免重音组持续偏高。
                    contour = 1 - .60 * drive;
                    hash = Mix((uint)randomSeed, notes[target.First].Start, notes[target.Last].End, notes[target.First].Tone);
                }
                double gain = (options.PitchCorrection ? 12 : 26) * strength * Smooth((bodyLength - 180) / 140) * contour;
                double drift = (options.PitchCorrection ? 4 : 12) * strength * Smooth((bodyLength - 360) / 700);
                if (target.Shared) drift *= contour;
                return new Envelope(note.Start, note.End, AtMs(note.Start), AtMs(note.End), head.Start, tail.End,
                    from, length, incoming, outgoing, onset, delay, attackMs, PlanLanding(), exit, releaseMs, vibrato,
                    bodyStart, bodyLength, apex, gain, drift, hash,
                    !head.StandardBend || !note.StandardBend || target.HasVibrato ? 0 : options.ModelMix / 100d,
                    Math.Min(1, strength / .64), outgoing.Connected && !notes[target.Tail + 1].StandardBend);
            }
        }

        public sealed class Result {
            readonly PitchEditSnapshot snapshot;
            readonly IReadOnlyList<ExpressionCurveShape> shapes;
            internal UCurve? Curve { get; }
            private readonly UMaskedCurve? take;
            public int GeneratedNotes => shapes.Count;
            public int SkippedNotes { get; }
            public int PreservedNotes { get; }
            public int PeakCents { get; }
            public int Seed { get; }
            public int PointCount => Curve?.xs.Count ?? snapshot.Original?.xs.Count ?? 0;
            public int SampleDeviation(int tick) => Curve?.Sample(tick, snapshot.Baseline) ?? snapshot.Sample(tick);
            readonly SmartPitchModel? predictor;
            public bool UsedDiffSinger => predictor != null;
            internal bool IsCurrent() => (predictor == null || predictor.IsCurrent) && snapshot.IsCurrent(writable: take != null);
            internal UCommand CreateTakeCommand(string source) =>
                PitchTakes.Create(snapshot.Part, take!, Seed, UsedDiffSinger ? "model" : source, shapes[0].Start);

            internal SmartPitchPreview? ToolPreview(bool dryRun) {
                if (Curve == null) return null;
                var first = shapes[0];
                int index = Array.FindIndex(snapshot.Notes, note => note.Start == first.Start);
                return snapshot.ToolPreview(Curve, first.Start, first.End, index, dryRun, Seed);
            }

            internal Result(PitchEditSnapshot snapshot, UCurve? curve, UMaskedCurve? take, IReadOnlyList<ExpressionCurveShape> shapes,
                    int skippedNotes, int preservedNotes, int peakCents, int seed, SmartPitchModel? predictor) {
                this.snapshot = snapshot;
                this.predictor = predictor;
                this.shapes = shapes;
                this.take = take;
                Curve = curve;
                SkippedNotes = skippedNotes;
                PreservedNotes = preservedNotes;
                PeakCents = peakCents;
                Seed = seed;
            }

            /// <summary>整批生成一次提交。无变化、过期或已取消的结果不创建撤销记录。</summary>
            public AssistantToolResult Apply() {
                if (!IsCurrent()) return PitchEditSnapshot.Stale();
                if (Curve == null) return AssistantToolResult.Success(PreservedNotes > 0
                    ? $"已跳过 {PreservedNotes} 个含手绘音高的音符。勾选包含这些音符后可叠加新版本。"
                    : "没有可写入的变化，请检查表现力、音符是否重叠或曲线是否已相同。");
                AssistantPartActivityCapture.Current?.CurveShapes(shapes);
                string summary = $"已生成新音高版本，处理 {GeneratedNotes} 个音符，峰值偏移 {PeakCents} 音分，跳过 {SkippedNotes} 个。手绘音高已保留。";
                return ToolContext.Run(() => new ToolBuild(summary + snapshot.PlaybackNotice, CreateTakeCommand("local")));
            }
        }

        static double Smooth(double t) {
            t = Math.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }

        static double Gesture(double t, double peak) => t is <= 0 or >= 1 ? 0
            : t < peak ? Smooth(t / peak) : Smooth((1 - t) / (1 - peak));

        private static uint Mix(uint seed, int start, int end, double tone) {
            uint h = unchecked((seed ^ (uint)start) * 16777619 ^ (uint)end);
            h = unchecked((h ^ (uint)(tone * 100)) * 16777619);
            h ^= h >> 16;
            return h;
        }
    }
}
