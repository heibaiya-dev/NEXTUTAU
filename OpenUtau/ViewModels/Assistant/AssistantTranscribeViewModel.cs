using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Transcribe;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>
    /// 「扒谱」页：选音频 → 设参数 → RMVPE 扒谱（预览）→ 满意后写入工程。
    /// <para>
    /// 预览走 <see cref="AssistantTranscribeService.TranscribeAsync"/>（只算不动工程），
    /// 写工程走 <see cref="AssistantTranscribeService.Apply"/>；
    /// 两者都必须在 UI 线程等待，因为最终会下发 <c>UCommand</c>。
    /// </para>
    /// </summary>
    public sealed class AssistantTranscribeViewModel : ViewModelBase {
        const double DefaultBpm = 120;
        static readonly string[] ToneNames = {
            "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B",
        };

        bool engineReady;
        int modeIndex = 2;
        PitchTrackOption? pitchTarget;
        public Func<string, Task<bool>>? ConfirmModelDownload { get; set; }
        public IReadOnlyList<string> Modes { get; } = ["只扒音符", "只扒 PIT（音高线）", "音符 + PIT"];
        public int ModeIndex {
            get => modeIndex;
            set {
                if (isRunning || value < 0 || value >= Modes.Count || value == modeIndex) return;
                this.RaiseAndSetIfChanged(ref modeIndex, value);
                this.RaisePropertyChanged(nameof(PitchOnly));
                this.RaisePropertyChanged(nameof(StartLabel));
                ClearPreview();
                RefreshPitchTargets();
                NotifyAvailability();
                StatusText = ReadyText;
            }
        }
        public bool PitchOnly => modeIndex == 1;
        public string StartLabel => PitchOnly ? "提取 PIT" : "开始扒谱";
        string ReadyText => PitchOnly ? "提取后仍可调整目标轨道和时间偏移，确认后再写入。" : "确认音符参数后开始扒谱。";
        public PitchTrackOption[] PitchTargets { get; private set; } = [];
        public PitchTrackOption? SelectedPitchTarget {
            get => pitchTarget;
            set {
                this.RaiseAndSetIfChanged(ref pitchTarget, value);
                NotifyAvailability();
            }
        }

        void RefreshPitchTargets() {
            if (!PitchOnly) return;
            var options = context.Project == null ? [] : PitchTrackOption.ForProject(context.Project);
            if (options.SequenceEqual(PitchTargets)) return;
            var selected = pitchTarget?.Track ?? (PitchTargets.Length == 0 ? context.Track : null);
            PitchTargets = options;
            this.RaisePropertyChanged(nameof(PitchTargets));
            SelectedPitchTarget = options.FirstOrDefault(option => option.Track == selected);
        }

        void ClearPreview() {
            transcribed = null;
            previewRequest = null;
            previewProject = null;
            SummaryText = string.Empty;
            this.RaisePropertyChanged(nameof(HasResult));
        }
        AssistantContext context = AssistantContext.Empty;
        AssistantTranscribeResult? transcribed;
        AssistantTranscribeRequest? previewRequest;
        UProject? previewProject;
        bool isolateVocals;
        public bool IsolateVocals { get => isolateVocals; set => this.RaiseAndSetIfChanged(ref isolateVocals, value); }
        public string SeparationEngineText => VocalSeparationService.IsInstalled() ? "人声分离模型已就绪" : "人声分离首次使用下载模型（约 64 MiB）";
        public bool CanSeparate => !isRunning && !string.IsNullOrEmpty(AudioPath);

        CancellationTokenSource? cancellation;
        string audioPath = string.Empty;
        double minNoteMs = 80;
        double splitSemitones = 0.7;
        double offsetSeconds = 0;
        string defaultLyric = "a";
        bool quantize = true;
        int selectedDivisor = 16;
        int selectedTargetIndex;
        bool isRunning;
        double progress;
        string statusText;
        string summaryText = string.Empty;

        public AssistantTranscribeViewModel() {
            engineReady = RmvpeTranscriber.IsInstalled();
            statusText = engineReady
                ? "选一个音频文件，设好参数就能扒谱。"
                : "首次开始扒谱时会提示下载 RMVPE 模型。";
            StartCommand = ReactiveCommand.CreateFromTask(StartAsync);
            CancelCommand = ReactiveCommand.Create(Cancel);
            WriteCommand = ReactiveCommand.Create(WriteToProject);
        }

        /// <summary>量化网格（1/4、1/8、1/16、1/32）。</summary>
        public IReadOnlyList<int> QuantizeDivisors { get; } = new[] { 4, 8, 16, 32 };

        /// <summary>写入目标，顺序与 <see cref="TranscribeTarget"/> 的映射见 <see cref="BuildRequest"/>。</summary>
        public IReadOnlyList<string> TargetOptions { get; } = new[] {
            "新建轨道", "当前轨新建 part", "当前 part 追加",
        };

        public ICommand StartCommand { get; }

        public ICommand CancelCommand { get; }

        public ICommand WriteCommand { get; }

        public string AudioPath {
            get => audioPath;
            private set {
                audioPath = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(AudioDisplay));
                NotifyAvailability();
            }
        }

        /// <summary>路径显示（没选时给一句提示）。</summary>
        public string AudioDisplay => audioPath.Length == 0 ? "还没有选择音频" : audioPath;

        /// <summary>最小时值（ms），短于它的碎片会被丢掉。</summary>
        public double MinNoteMs {
            get => minNoteMs;
            set => this.RaiseAndSetIfChanged(ref minNoteMs, value);
        }

        /// <summary>半音跳变阈值：跳超过这个值就切一个新音符。</summary>
        public double SplitSemitones {
            get => splitSemitones;
            set => this.RaiseAndSetIfChanged(ref splitSemitones, value);
        }

        /// <summary>整体时间偏移（秒），负数表示提前。</summary>
        public double OffsetSeconds {
            get => offsetSeconds;
            set => this.RaiseAndSetIfChanged(ref offsetSeconds, value);
        }

        /// <summary>生成的音符默认歌词。</summary>
        public string DefaultLyric {
            get => defaultLyric;
            set => this.RaiseAndSetIfChanged(ref defaultLyric, value ?? string.Empty);
        }

        public bool Quantize {
            get => quantize;
            set => this.RaiseAndSetIfChanged(ref quantize, value);
        }

        /// <summary>网格下拉框的下标（0..3 ↔ 1/4、1/8、1/16、1/32）。</summary>
        public int QuantizeDivisorIndex {
            get => selectedDivisor switch {
                4 => 0,
                8 => 1,
                32 => 3,
                _ => 2,
            };
            set {
                int divisor = value switch {
                    0 => 4,
                    1 => 8,
                    3 => 32,
                    _ => 16,
                };
                if (selectedDivisor == divisor) {
                    return;
                }
                selectedDivisor = divisor;
                this.RaisePropertyChanged();
            }
        }

        /// <summary>当前网格（1/4、1/8、1/16、1/32）。</summary>
        public int SelectedDivisor => selectedDivisor;

        public int SelectedTargetIndex {
            get => selectedTargetIndex;
            set => this.RaiseAndSetIfChanged(ref selectedTargetIndex, value);
        }

        public bool IsRunning {
            get => isRunning;
            private set {
                this.RaiseAndSetIfChanged(ref isRunning, value);
                NotifyAvailability();
            }
        }

        public double Progress {
            get => progress;
            private set => this.RaiseAndSetIfChanged(ref progress, value);
        }

        public string StatusText {
            get => statusText;
            private set => this.RaiseAndSetIfChanged(ref statusText, value);
        }

        public string SummaryText {
            get => summaryText;
            private set => this.RaiseAndSetIfChanged(ref summaryText, value);
        }

        public bool HasResult {
            get => transcribed != null;
        }

        public bool IsEngineReady => engineReady;

        /// <summary>模型缺失（引擎状态用红色显示）。</summary>
        public bool IsEngineMissing => !engineReady;

        public string EngineText => engineReady ? "RMVPE 已就绪" : "RMVPE · 首次使用需下载";

        bool HasPitchTarget => pitchTarget != null && context.Project?.tracks.Contains(pitchTarget.Track) == true;
        public bool CanRun => !isRunning && audioPath.Length > 0 && context.Project != null && (!PitchOnly || HasPitchTarget);

        public bool CanWrite => !isRunning && transcribed is { Ok: true } && ReferenceEquals(previewProject, context.Project)
            && (PitchOnly ? HasPitchTarget && transcribed.PitchTrack != null : transcribed.Notes.Count > 0);

        /// <summary>按钮禁用时的原因说明。</summary>
        public string ContextHint {
            get {
                if (context.Project == null) {
                    return "先打开一个工程。";
                }
                if (audioPath.Length == 0) {
                    return "先选择一个音频文件。";
                }
                if (PitchOnly && !HasPitchTarget) {
                    return PitchTargets.Length == 0 ? "工程里还没有音符，请先添加或扒取音符。" : "请选择目标轨道。";
                }
                return isRunning ? "正在扒谱…" : string.Empty;
            }
        }

        public bool IsHintVisible => !CanRun;

        void NotifyAvailability() {
            this.RaisePropertyChanged(nameof(CanRun));
            this.RaisePropertyChanged(nameof(CanSeparate));
            this.RaisePropertyChanged(nameof(CanWrite));
            this.RaisePropertyChanged(nameof(IsHintVisible));
            this.RaisePropertyChanged(nameof(ContextHint));
        }

        /// <summary>上下文变了（工程 / 片段），写入目标与可用性跟着变。</summary>
        public void UpdateContext(AssistantContext context) {
            var previousProject = this.context.Project;
            this.context = context ?? AssistantContext.Empty;
            if (!ReferenceEquals(previousProject, this.context.Project)) {
                ClearPreview();
                SelectedPitchTarget = null;
                PitchTargets = [];
                this.RaisePropertyChanged(nameof(PitchTargets));
            }
            RefreshPitchTargets();
            NotifyAvailability();
            if (this.context.Project == null && statusText.Length == 0) {
                StatusText = "先打开一个工程。";
            }
        }

        /// <summary>文件选择器选完音频后写进这里。</summary>
        public void SetAudioPath(string? path) {
            if (string.IsNullOrWhiteSpace(path)) {
                return;
            }
            if (IsRunning) return;
            AudioPath = path.Trim();
            ClearPreview();
            NotifyAvailability();
            StatusText = ReadyText;
        }

        /// <summary>取消正在跑的扒谱。</summary>
        public void Cancel() {
            if (cancellation == null) {
                return;
            }
            StatusText = "正在取消…";
            cancellation.Cancel();
        }

        /// <summary>把当前参数拼成 Core 的请求对象。</summary>
        public AssistantTranscribeRequest BuildRequest() => new AssistantTranscribeRequest {
            AudioPath = audioPath,
            PitchCurveAmount = modeIndex == 0 ? 0 : 1,
            PitchTarget = PitchOnly ? pitchTarget?.Track : null,
            OffsetSeconds = offsetSeconds,
            MinNoteMs = minNoteMs,
            SplitSemitones = splitSemitones,
            Quantize = quantize,
            QuantizeDivisor = selectedDivisor,
            DefaultLyric = string.IsNullOrWhiteSpace(defaultLyric) ? "a" : defaultLyric.Trim(),
            Target = PitchOnly ? TranscribeTarget.PitchOnly : selectedTargetIndex switch {
                1 => TranscribeTarget.NewPartOnSelectedTrack,
                2 => TranscribeTarget.SelectedTrack,
                _ => TranscribeTarget.NewTrack,
            },
        };

        async Task StartAsync() {
            if (isRunning) {
                return;
            }
            var project = context.Project;
            if (project == null) {
                StatusText = "先打开一个工程再扒谱。";
                return;
            }
            if (audioPath.Length == 0) {
                StatusText = "先选择一个音频文件。";
                return;
            }
            if (!CanRun) {
                StatusText = ContextHint;
                return;
            }
            using var cts = new CancellationTokenSource();
            cancellation = cts;
            IsRunning = true;
            Progress = 0;
            ClearPreview();
            StatusText = "正在用 RMVPE 扒谱…";
            var stopwatch = Stopwatch.StartNew();
            var request = BuildRequest();
            bool useIsolation = IsolateVocals;
            DirectoryInfo? temporary = null;
            IProgress<double> progressReporter =
                new System.Progress<double>(value => Progress = Math.Clamp(value * 100.0, 0.0, 100.0));
            try {
                if (!await EnsureRmvpe(cts.Token)) return;
                var analysisRequest = request;
                if (useIsolation) {
                    if (!await EnsureSeparation(cts.Token)) return;
                    temporary = Directory.CreateTempSubdirectory("nextutau-vocals-");
                    string vocals = Path.Combine(temporary.FullName, "vocals.wav");
                    StatusText = "正在分离人声…";
                    Progress = 0;
                    await VocalSeparationService.SeparateAsync(request.AudioPath, vocals, vocalsOnly: true, progressReporter, cts.Token);
                    analysisRequest = request with { AudioPath = vocals };
                }
                StatusText = "正在用 RMVPE 扒谱…";
                Progress = 0;
                var result = await AssistantTranscribeService.Shared
                    .TranscribeAsync(analysisRequest, project, progressReporter, cts.Token)
                    .ConfigureAwait(true);
                stopwatch.Stop();
                cts.Token.ThrowIfCancellationRequested();
                if (!result.Ok) {
                    StatusText = result.Summary;
                    return;
                }
                if (!ReferenceEquals(project, context.Project)) { StatusText = "已切换工程，丢弃旧工程的扒谱结果。"; return; }
                transcribed = result;
                previewProject = project;
                previewRequest = request;
                SummaryText = BuildSummary(result, stopwatch.Elapsed);
                StatusText = PitchOnly ? "请确认目标轨道和时间偏移后写入。" : "扒谱完成，先看结果，满意再写入工程。";
                Progress = 100;
            } catch (OperationCanceledException) {
                transcribed = null;
                StatusText = "已取消。";
            } catch (Exception e) {
                transcribed = null;
                StatusText = "扒谱失败：" + e.Message;
            } finally {
                if (temporary != null) { try { temporary.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                cancellation = null;
                IsRunning = false;
                this.RaisePropertyChanged(nameof(HasResult));
                NotifyAvailability();
            }
        }

        public async Task RemoveVocalsAsync(string destination) {
            if (!CanSeparate) return;
            var path = AudioPath;
            using var cts = new CancellationTokenSource();
            cancellation = cts;
            IsRunning = true;
            Progress = 0;
            try {
                if (!await EnsureSeparation(cts.Token)) return;
                StatusText = "正在去除人声，生成伴奏…";
                Progress = 0;
                await VocalSeparationService.ExportInstrumentalAsync(path, destination,
                    new System.Progress<double>(p => Progress = p * 100), cts.Token);
                StatusText = "已保存伴奏：" + destination;
                Progress = 100;
            } catch (OperationCanceledException) { StatusText = "已取消。"; }
            catch (Exception ex) { StatusText = "去除人声失败：" + ex.Message; }
            finally { cancellation = null; IsRunning = false; }
        }

        async Task<bool> EnsureSeparation(CancellationToken token) {
            if (VocalSeparationService.IsInstalled()) return true;
            if (ConfirmModelDownload == null || !await ConfirmModelDownload("人声分离（约 64 MiB）")) {
                StatusText = "已跳过分离模型下载。";
                return false;
            }
            token.ThrowIfCancellationRequested();
            StatusText = "正在下载人声分离模型…";
            await VocalSeparationService.DownloadAsync(new System.Progress<double>(p => Progress = p * 100), token);
            this.RaisePropertyChanged(nameof(SeparationEngineText));
            return true;
        }

        async Task<bool> EnsureRmvpe(CancellationToken token) {
            RefreshEngineStatus();
            if (engineReady) return true;
            if (ConfirmModelDownload == null || !await ConfirmModelDownload("RMVPE 音高识别")) {
                StatusText = "已跳过 RMVPE 下载。";
                return false;
            }
            token.ThrowIfCancellationRequested();
            StatusText = "正在下载 RMVPE 模型…";
            try {
                await OpenUtau.Core.ModelAssets.EnsureAsync("rmvpe", new System.Progress<double>(p => {
                    Progress = p * 100;
                    if (p >= .97 && !token.IsCancellationRequested && StatusText == "正在下载 RMVPE 模型…") {
                        StatusText = "正在校验并安装 RMVPE 模型…";
                    }
                }), token);
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                throw new InvalidOperationException(
                    $"RMVPE 模型下载失败：{e.Message}\n也可以手动把 rmvpe.onnx 放到 {RmvpeTranscriber.GetModelPath()}", e);
            }
            RefreshEngineStatus();
            if (!engineReady) throw new InvalidOperationException("模型下载完成，但未找到 rmvpe.onnx。");
            return true;
        }

        internal void RefreshEngineStatus() {
            engineReady = RmvpeTranscriber.IsInstalled();
            this.RaisePropertyChanged(nameof(SeparationEngineText));
            this.RaisePropertyChanged(nameof(EngineText));
            this.RaisePropertyChanged(nameof(IsEngineReady));
            this.RaisePropertyChanged(nameof(IsEngineMissing));
        }

        // 写入工程：一条 undo 记录（新建轨/片段 + 批量加音）。
        void WriteToProject() {
            var project = context.Project;
            var preview = transcribed;
            if (!CanWrite || project == null || preview == null || previewRequest == null) {
                StatusText = "还没有可写入的结果。";
                return;
            }
            try {
                // PIT 预览是绝对音高帧；换轨或微调对齐不必重新推理。
                var request = PitchOnly ? BuildRequest() : previewRequest;
                var applied = AssistantTranscribeService.Shared.Apply(request, preview, project, context.Part);
                StatusText = applied.Summary;
                if (applied.Ok) {
                    ClearPreview();
                    NotifyAvailability();
                }
            } catch (Exception e) {
                StatusText = "写入失败：" + e.Message;
            }
        }

        string BuildSummary(AssistantTranscribeResult result, TimeSpan elapsed) {
            if (result.Notes.Count == 0) {
                return result.Summary;
            }
            int minTone = int.MaxValue;
            int maxTone = int.MinValue;
            int endTick = 0;
            foreach (var note in result.Notes) {
                minTone = Math.Min(minTone, note.Tone);
                maxTone = Math.Max(maxTone, note.Tone);
                endTick = Math.Max(endTick, note.Position + note.Duration);
            }
            double seconds = TicksToSeconds(context.Project, endTick);
            return $"音符 {result.Notes.Count} 个 · 音域 {ToneName(minTone)}–{ToneName(maxTone)}"
                + $" · 时长 {seconds.ToString("F1", CultureInfo.InvariantCulture)} s"
                + $" · 耗时 {elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} s";
        }

        static string ToneName(int tone) {
            int index = ((tone % 12) + 12) % 12;
            int octave = tone / 12 - 1;
            return ToneNames[index] + octave.ToString(CultureInfo.InvariantCulture);
        }

        // tick → 秒：按工程的 tempo 列表分段累加，和钢琴卷帘上的时间轴保持一致。
        static double TicksToSeconds(UProject? project, int ticks) {
            if (project == null || ticks <= 0) {
                return 0;
            }
            int resolution = project.resolution;
            var tempos = project.tempos;
            if (tempos == null || tempos.Count == 0) {
                return ticks * 60.0 / (DefaultBpm * resolution);
            }
            double seconds = 0;
            for (int i = 0; i < tempos.Count; i++) {
                int start = tempos[i].position;
                int end = i + 1 < tempos.Count ? tempos[i + 1].position : int.MaxValue;
                if (ticks <= start) {
                    break;
                }
                double bpm = tempos[i].bpm > 0 ? tempos[i].bpm : DefaultBpm;
                int span = Math.Min(ticks, end) - start;
                seconds += span * 60.0 / (bpm * resolution);
            }
            return seconds;
        }
    }
}
