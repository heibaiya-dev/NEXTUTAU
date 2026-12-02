using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FftFlat;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>Read project geometry on the editor thread; analyze bounded PCM snapshots on a worker.</summary>
    internal static class CompareAudioTool {
        const int SampleRate = 44100;
        const int HopMs = 100;
        const int OnsetBlockMs = 10;
        const double GateDb = -45;
        public const string Name = "compare_audio_timing";
        public static readonly AssistantToolSpec Spec = new(Name, AssistantToolCategory.Project, "对比伴奏与渲染人声",
            "在本地对比指定伴奏片段与已渲染的人声片段：可听起点、波形峰值、RMS、分频能量。"
            + "用 get_project_info 获取两种片段的索引。只读；没有实际渲染采样时，不用音符时间冒充音频数据。"
            + "测得的两路起点时间差不是对齐建议，不能据此自动移动音符或片段。",
            """{"type":"object","properties":{"accompaniment_part":{"type":"integer","minimum":0,"description":"工程片段索引（0 起算，type=audio）"},"vocal_part":{"type":"integer","minimum":0,"description":"工程片段索引（0 起算，type=voice）"},"start_ms":{"type":"number","minimum":0,"description":"从工程零点算起的起始毫秒数；默认从与伴奏重叠的首个人声短句之前开始"},"duration_ms":{"type":"integer","minimum":500,"maximum":12000,"description":"窗口长度，默认 4000 毫秒"}},"required":["accompaniment_part","vocal_part"],"additionalProperties":false}""");

        // These buffers are published by the wave loader and MixPlanner, then never modified.
        internal readonly record struct Source(float[] Samples, int Length, int Channels, double PositionMs,
            int FirstFrame, int FrameCount, int FadeIn = 0, int FadeOut = 0);
        internal readonly record struct EnvelopeFrame(double rms_dbfs, double peak_dbfs, int[]? band_energy_percent);
        internal sealed record SignalSummary(double? first_active_ms, EnvelopeFrame[] frames);

        public static Func<CancellationToken, AssistantToolResult> Prepare(AssistantContext context, JsonElement args) {
            var project = DocManager.Inst.Project;
            if (project == null || !ReferenceEquals(project, context.Project)) throw new AssistantToolException("工程已切换，无法分析旧工程。");
            T Read<T>(string key, string type) where T : UPart {
                if (!args.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var index)
                    || (uint)index >= (uint)project.parts.Count || project.parts[index] is not T part)
                    throw new AssistantToolException($"{key} 必须是在工程概况中对应「{type}」的片段索引（从 0 起）。");
                return part;
            }
            var accompaniment = Read<UWavePart>("accompaniment_part", "伴奏音频");
            var vocal = Read<UVoicePart>("vocal_part", "人声");
            RenderPhrase[] allPhrases;
            lock (vocal) {
                if (vocal.phraseAppliedGeneration < vocal.phraseGeneration)
                    throw new AssistantToolException("当前人声短句仍在计算，请等它完成后播放并重试。");
                allPhrases = vocal.GetRenderRequest().phrases;
            }
            double backingStart = project.timeAxis.TickPosToMsPos(accompaniment.position);
            var wave = CaptureWave(accompaniment, project, backingStart);
            double backingEnd = BackingEnd(wave);
            int duration = ToolArgs.RequireIntRange(ToolArgs.GetIntOrNull(args, "duration_ms") ?? 4000, 500, 12000, "分析时长 duration_ms");
            double? firstOverlap = allPhrases.Where(p => p.Layout.StartMs < backingEnd && p.Layout.EndMs > backingStart)
                .Select(p => (double?)p.Layout.StartMs).Min();
            double start = ToolArgs.GetDoubleOrNull(args, "start_ms") ?? Math.Max(0, Math.Max(backingStart,
                (firstOverlap ?? backingStart) - Math.Min(1000, duration / 3d)));
            if (!double.IsFinite(start) || start < 0 || start > Math.Max(project.timeAxis.TickPosToMsPos(accompaniment.End), project.timeAxis.TickPosToMsPos(vocal.End)))
                throw new AssistantToolException("分析起点须在所选片段的时间范围内（工程毫秒数）。");
            double end = start + duration;
            if (start >= backingEnd || end <= backingStart)
                throw new AssistantToolException("分析窗口没有覆盖伴奏；请调整起点或时长。");
            var phrases = allPhrases.Where(p => p.Layout.StartMs < end && p.Layout.EndMs > start).ToArray();
            if (phrases.Length == 0) throw new AssistantToolException("窗口内没有可分析的人声短句。请选择含有人声的时间段，检查音源与音素是否就绪。");
            var copies = new List<Source>();
            int missing = 0;
            foreach (var phrase in phrases) {
                if (phrase.renderer is SineRenderer) throw new AssistantToolException("该片段使用的是无音源的正弦预览，不是渲染人声。请分配音源后播放渲染。");
                if (!PlaybackManager.Inst.MixPlanner.TryGetPhrasePcm(vocal, phrase.hash, out var pcm) || pcm.channels <= 0 || pcm.pcm.Length == 0) {
                    missing++;
                    continue;
                }
                int frames = pcm.pcm.Length / pcm.channels;
                copies.Add(new(pcm.pcm.Buffer, pcm.pcm.Length, pcm.channels, phrase.Layout.StartMs, 0, frames));
            }
            if (missing > 0) throw new AssistantToolException($"窗口内有 {missing}/{phrases.Length} 个当前人声短句没有渲染缓存。请播放该段，等待渲染完成后再比较；不会用旧缓存或音符位置代替。");
            return token => {
                var backingSignal = Analyze(new[] { wave }, start, duration, token);
                var voiceSignal = Analyze(copies, start, duration, token);
                double? entryDifference = backingSignal.first_active_ms is double b && voiceSignal.first_active_ms is double v
                    && b > Round(start) && v > Round(start) ? Round(v - b) : null;
                return AssistantToolResult.Success("已对比真实伴奏采样与当前已渲染人声。起点差仅表示能量进入时间的差，不等于歌声应移动的时差。",
                    JsonSerializer.Serialize(new {
                        start_ms = start, duration_ms = duration, envelope_step_ms = HopMs, onset_resolution_ms = OnsetBlockMs,
                        threshold_dbfs = GateDb, sustained_ms = 30,
                        freq_bands_hz = new[] { "0–250", "250–1000", "1000–4000", "4000–22050" },
                        measured_entry_difference_ms = entryDifference,
                        frame_columns = new[] { "rms_dbfs", "peak_dbfs", "band_energy_percent" },
                        accompaniment = Encode(backingSignal), vocal = Encode(voiceSignal),
                        limitations = "波形为峰值/RMS 包络，频谱为四段相对能量（占比），仅窗口内，均在最终轨道混音 FX 前。first_active_ms 等于窗口起点时，不能判定声音何时真正开始。不同素材的起音不一定是同一节拍事件；如需估计歌声偏移，应核对可对应的拍点或地标。",
                    }, ProjectToolSupport.JsonOptions));
            };
        }

        static object Encode(SignalSummary summary) => new {
            summary.first_active_ms,
            frames = summary.frames.Select(frame => new object?[] { frame.rms_dbfs, frame.peak_dbfs, frame.band_energy_percent }).ToArray(),
        };

        static double BackingEnd(Source wave) => wave.PositionMs + wave.FrameCount * 1000d / SampleRate;
        static Source CaptureWave(UWavePart wave, UProject project, double start) {
            var samples = wave.Samples;
            if (samples == null || samples.Length == 0 || wave.sampleRate != SampleRate || wave.channels is < 1 or > 2)
                throw new AssistantToolException("伴奏采样未就绪或不是可分析的单/双声道。请等待波形加载并检查音频是否存在。");
            int full = samples.Length / wave.channels;
            int skip = Math.Clamp(ToSamples(wave.GetSkipMs(project)), 0, full);
            int trim = Math.Clamp(ToSamples(wave.GetTrimMs(project)), 0, full - skip);
            return new Source(samples, samples.Length, wave.channels, start, skip, full - skip - trim,
                Math.Max(0, ToSamples(project.timeAxis.MsBetweenTickPos(wave.position, wave.position + wave.fadein))),
                Math.Max(0, ToSamples(project.timeAxis.MsBetweenTickPos(wave.End - wave.fadeout, wave.End))));
        }
        static int ToSamples(double ms) => (int)Math.Clamp(ms * SampleRate / 1000, int.MinValue, int.MaxValue);
        static double Round(double value) => Math.Round(value, 1);
        static double Db(double meanSquare) => Round(10 * Math.Log10(Math.Max(meanSquare, 1e-12)));

        internal static SignalSummary Analyze(IReadOnlyList<Source> sources, double start, int duration, CancellationToken token) {
            // Keep stereo channels separate so an out-of-phase backing is not mistaken for silence.
            int samples = ToSamples(duration);
            float[] left = new float[samples], right = new float[samples];
            foreach (var source in sources) {
                token.ThrowIfCancellationRequested();
                if (source.PositionMs >= start + duration || source.PositionMs + source.FrameCount * 1000d / SampleRate <= start) continue;
                int offset = ToSamples(source.PositionMs - start);
                int first = Math.Max(0, -offset), last = Math.Min(source.FrameCount, samples - offset);
                for (int i = first; i < last; i++) {
                    if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                    int index = (source.FirstFrame + i) * source.Channels;
                    if (index + source.Channels > source.Length) break;
                    float gain = source.FadeIn > 0 ? Math.Min(1, (float)i / source.FadeIn) : 1;
                    if (source.FadeOut > 0) gain *= Math.Min(1, (float)(source.FrameCount - i - 1) / source.FadeOut);
                    float l = source.Samples[index], r = source.Samples[index + (source.Channels > 1 ? 1 : 0)];
                    if (float.IsFinite(l)) left[offset + i] += gain * l;
                    if (float.IsFinite(r)) right[offset + i] += gain * r;
                }
            }
            int gateSize = ToSamples(OnsetBlockMs), hopSize = ToSamples(HopMs);
            double? onset = null;
            int run = 0, fftSize = 2048;
            var fft = new RealFourierTransform(fftSize);
            var buffer = new double[fftSize + 2];
            var hann = Enumerable.Range(0, fftSize).Select(i => .5 - .5 * Math.Cos(Math.Tau * i / (fftSize - 1))).ToArray();
            var frames = new List<EnvelopeFrame>();
            var channels = new[] { left, right };
            for (int offset = 0; offset < samples; offset += hopSize) {
                token.ThrowIfCancellationRequested();
                double total = 0, peak = 0;
                int count = Math.Min(hopSize, samples - offset);
                for (int j = 0; j < count; j += gateSize) {
                    double power = 0;
                    int length = Math.Min(gateSize, count - j);
                    for (int k = offset + j; k < offset + j + length; k++) {
                        double l = left[k], r = right[k];
                        power += (l * l + r * r) * .5;
                        peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
                    }
                    total += power;
                    run = length == gateSize && power / length >= Math.Pow(10, GateDb / 10) ? run + 1 : 0;
                    if (onset == null && run == 3) onset = Round(start + (offset + j) * 1000d / SampleRate - (run - 1) * OnsetBlockMs);
                }
                var bands = new double[4];
                if (total > 1e-10) {
                    for (int j = 0; j < count; j += fftSize) {
                        foreach (float[] channel in channels) {
                            for (int k = 0; k < fftSize; k++) buffer[k] = j + k < count ? channel[offset + j + k] * hann[k] : 0;
                            var bins = fft.Forward(buffer);
                            for (int k = 1; k < bins.Length; k++) {
                                double hz = (double)k * SampleRate / fftSize;
                                double mag = bins[k].Magnitude;
                                bands[hz < 250 ? 0 : hz < 1000 ? 1 : hz < 4000 ? 2 : 3] += mag * mag;
                            }
                        }
                    }
                }
                double sum = bands.Sum();
                frames.Add(new(Db(total / count), Db(peak * peak), sum > 1e-9 ? bands.Select(b => (int)Math.Round(b * 100 / sum)).ToArray() : null));
            }
            return new(onset, frames.ToArray());
        }
    }
}
