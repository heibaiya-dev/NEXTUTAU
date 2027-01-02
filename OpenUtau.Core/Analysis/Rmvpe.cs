using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Analysis;

public readonly record struct RmvpeApplySummary(int VoicedSamples, int ClampedSamples);
public readonly record struct RmvpeGameApplySummary(
    int VoicedSamples, int AcceptedSamples, int RejectedSamples);

public class RmvpeResult {
    public double TimeStepSeconds { get; init; } = 0.01;
    public float[] MidiPitch { get; init; } = Array.Empty<float>();
    /// <summary>Original detections, before short unvoiced gaps were interpolated.</summary>
    public bool[]? VoicedFrames { get; init; }

    /// <summary>
    /// Adds only supported local detuning to freshly transcribed notes. Keeps their
    /// detected tones, bends and vibrato; unlike explicit pitch copying, never fits octaves.
    /// </summary>
    public RmvpeGameApplySummary ApplyToGamePart(UProject project, UVoicePart part,
            double offsetMs = 0) {
        var command = BuildApplyToGameCommand(project, part, out var summary, offsetMs);
        if (command != null) DocManager.Inst.ExecuteCmd(command);
        return summary;
    }

    internal MergedSetCurveCommand? BuildApplyToGameCommand(UProject project, UVoicePart part,
            out RmvpeGameApplySummary summary, double offsetMs = 0) {
        // GAME supplies the stable note centers. RMVPE is only used for a restrained
        // local gesture; unfiltered 10 ms F0 samples make the singer wobble and can
        // approach two semitones even when they are technically near the note center.
        const double maxObservedResidual = 200;
        const double maxAppliedResidual = 120;
        const double fadeMs = 30;
        const int minObservedFrames = 5; // 50 ms at RMVPE's 10 ms frame step.
        const int medianRadius = 2; // five frames / approximately 50 ms.
        summary = default;
        var notes = part.notes.OrderBy(note => note.position).ToArray();
        if (MidiPitch.Length == 0 || notes.Length == 0
                || !double.IsFinite(TimeStepSeconds) || TimeStepSeconds <= 0
                || !project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) {
            return null;
        }
        double origin = project.timeAxis.TickPosToMsPos(part.position) + offsetMs;
        double frameMs = TimeStepSeconds * 1000;
        var centers = new double[MidiPitch.Length];
        Array.Fill(centers, double.NaN);
        foreach (var note in notes) {
            double start = project.timeAxis.TickPosToMsPos(part.position + note.position);
            double end = project.timeAxis.TickPosToMsPos(part.position + note.End);
            int first = Math.Clamp((int)Math.Ceiling((start - origin) / frameMs), 0, MidiPitch.Length);
            int last = Math.Clamp((int)Math.Ceiling((end - origin) / frameMs), first, MidiPitch.Length);
            for (int frame = first; frame < last; frame++) {
                centers[frame] = note.AdjustedTone;
            }
        }
        var supported = new bool[MidiPitch.Length];
        for (int frame = 0; frame < supported.Length; frame++) {
            supported[frame] = double.IsFinite(centers[frame])
                && IsObserved(frame)
                && Math.Abs((MidiPitch[frame] - centers[frame]) * 100) <= maxObservedResidual;
        }
        // Isolated detections are not evidence of an intended local pitch gesture.
        for (int first = 0; first < supported.Length;) {
            if (!supported[first]) { first++; continue; }
            int last = first + 1;
            while (last < supported.Length && supported[last]
                    && centers[last] == centers[first]) last++;
            if (last - first < minObservedFrames) Array.Clear(supported, first, last - first);
            first = last;
        }
        // Median filtering is deliberately limited to each supported run so a rest,
        // unvoiced frame, or changed GAME note cannot leak into a neighboring note.
        var smoothed = new double[MidiPitch.Length];
        Array.Fill(smoothed, double.NaN);
        for (int first = 0; first < supported.Length;) {
            if (!supported[first]) { first++; continue; }
            int last = first + 1;
            while (last < supported.Length && supported[last]
                    && centers[last] == centers[first]) last++;
            for (int frame = first; frame < last; frame++) {
                int from = Math.Max(first, frame - medianRadius);
                int to = Math.Min(last, frame + medianRadius + 1);
                var values = new List<double>(to - from);
                for (int i = from; i < to; i++) {
                    if (IsObserved(i) && double.IsFinite(MidiPitch[i])) values.Add(MidiPitch[i]);
                }
                if (values.Count > 0) {
                    values.Sort();
                    smoothed[frame] = values[values.Count / 2];
                }
            }
            first = last;
        }
        var accepted = new List<(int Tick, double Time, double Residual, double Center)>();
        int voiced = 0;
        foreach (var note in notes) {
            for (int tick = note.position; tick < note.End; tick++) {
                double time = project.timeAxis.TickPosToMsPos(part.position + tick);
                double frame = (time - origin) / frameMs;
                if (!TrySamplePitch(frame, out _)) continue;
                int left = (int)Math.Floor(frame);
                int right = frame - left <= 1e-7 ? left : Math.Min(left + 1, MidiPitch.Length - 1);
                if (!IsObserved(left) || !IsObserved(right)) continue;
                voiced++;
                // Check both source endpoints: interpolating an octave jump must not
                // manufacture an apparently plausible pitch halfway through the jump.
                if (!supported[left] || !supported[right]
                        || centers[left] != note.AdjustedTone
                        || centers[right] != note.AdjustedTone) continue;
                if (!TrySampleOverlayPitch(frame, note.AdjustedTone, out double pitch)) continue;
                double residual = Math.Clamp((pitch - note.AdjustedTone) * 100,
                    -maxAppliedResidual, maxAppliedResidual);
                if (residual < descriptor.min || residual > descriptor.max) continue;
                accepted.Add((tick, time, residual, note.AdjustedTone));
            }
        }
        summary = new RmvpeGameApplySummary(voiced, accepted.Count, voiced - accepted.Count);
        Log.Information("RMVPE local overlay: voiced={Voiced} accepted={Accepted} rejected={Rejected}",
            summary.VoicedSamples, summary.AcceptedSamples, summary.RejectedSamples);
        if (accepted.Count == 0) return null;
        var existing = part.curves.FirstOrDefault(curve => curve.abbr == Format.Ustx.PITD);
        var points = new SortedDictionary<int, int>();
        if (existing != null) {
            for (int i = 0; i < existing.xs.Count; i++) points[existing.xs[i]] = existing.ys[i];
        }
        foreach (var note in notes) {
            for (int tick = note.position; tick < note.End; tick++) points[tick] = 0;
            // This API is for new transcription results; rejected or unvoiced input
            // leaves the original note baseline, not a clipped or interpolated F0.
            points[note.position - 1] = 0;
            points[note.End] = 0;
        }
        for (int first = 0; first < accepted.Count;) {
            int last = first + 1;
            while (last < accepted.Count && accepted[last].Tick == accepted[last - 1].Tick + 1
                    && accepted[last].Center == accepted[last - 1].Center) last++;
            double start = accepted[first].Time;
            double end = accepted[last - 1].Time;
            for (int i = first; i < last; i++) {
                var sample = accepted[i];
                double weight = Math.Min(1, Math.Min(sample.Time - start, end - sample.Time) / fadeMs);
                points[sample.Tick] = (int)Math.Round(sample.Residual * weight);
            }
            first = last;
        }
        return CreateApplyCommand(project, part, existing, points);

        bool IsObserved(int frame) => float.IsFinite(MidiPitch[frame])
            && (VoicedFrames == null || (frame < VoicedFrames.Length && VoicedFrames[frame]));

        bool TrySampleOverlayPitch(double frame, double center, out double pitch) {
            pitch = 0;
            if (!double.IsFinite(frame) || frame < 0 || frame >= smoothed.Length) return false;
            int left = (int)Math.Floor(frame);
            int right = Math.Min(left + 1, smoothed.Length - 1);
            if (!supported[left] || centers[left] != center || !double.IsFinite(smoothed[left])) {
                return false;
            }
            if (frame - left <= 1e-7 || left == right) {
                pitch = smoothed[left];
                return true;
            }
            if (!supported[right] || centers[right] != center || !double.IsFinite(smoothed[right])) {
                return false;
            }
            pitch = smoothed[left] + (smoothed[right] - smoothed[left]) * (frame - left);
            return true;
        }
    }

    /// <summary>Correct only clear octave errors in newly generated notes, never an edited score.</summary>
    public int AlignGeneratedNoteTones(UProject project, UVoicePart part, double offsetMs = 0) {
        if (!double.IsFinite(TimeStepSeconds) || TimeStepSeconds <= 0) return 0;
        double origin = project.timeAxis.TickPosToMsPos(part.position) + offsetMs;
        double frameMs = TimeStepSeconds * 1000;
        int changed = 0;
        foreach (var note in part.notes) {
            double start = project.timeAxis.TickPosToMsPos(part.position + note.position);
            double end = project.timeAxis.TickPosToMsPos(part.position + note.End);
            int first = Math.Clamp((int)Math.Ceiling((start - origin) / frameMs), 0, MidiPitch.Length);
            int last = Math.Clamp((int)Math.Ceiling((end - origin) / frameMs), first, MidiPitch.Length);
            var voiced = MidiPitch.Skip(first).Take(last - first).Where(float.IsFinite)
                .OrderBy(pitch => pitch).ToArray();
            if (voiced.Length < 3) continue;
            double median = (voiced[(voiced.Length - 1) / 2] + voiced[voiced.Length / 2]) / 2d;
            double difference = median - note.AdjustedTone;
            int octaves = (int)Math.Round(difference / 12);
            if (Math.Abs(difference) < 9 || Math.Abs(difference - octaves * 12) > 2) continue;
            int corrected = note.tone + octaves * 12;
            if (corrected < 0 || corrected > 127 || corrected == note.tone) continue;
            double correctedCenter = note.AdjustedTone + octaves * 12;
            // A median alone can select the accompaniment in competing F0 clusters.
            // Require the large majority of observed frames to support this octave.
            int supporting = voiced.Count(pitch => Math.Abs(pitch - correctedCenter) <= 2);
            if ((long)supporting * 5 < (long)voiced.Length * 4) continue;
            note.tone = corrected;
            changed++;
        }
        Log.Information("RMVPE corrected {NoteCount} clear octave errors in generated notes", changed);
        return changed;
    }

    public RmvpeApplySummary ApplyToPart(UProject project, UVoicePart part, double offsetMs = 0) {
        double originMs = project.timeAxis.TickPosToMsPos(part.position) + offsetMs;
        var command = BuildPitchCommand(project, part, originMs, double.PositiveInfinity, out var summary);
        if (command != null) DocManager.Inst.ExecuteCmd(command);
        return summary;
    }

    /// <summary>按工程绝对时间把同一次分析写入指定轨道。反向菜单可限定为单个片段。</summary>
    public int ApplyToTrack(UProject project, UTrack track, double originMs, double endMs,
            UVoicePart? onlyPart = null) {
        var doc = DocManager.Inst;
        int trackNo = project.tracks.IndexOf(track);
        if (doc.Project != project || doc.HasOpenUndoGroup || trackNo < 0 || endMs <= originMs) return 0;
        var commands = new List<UCommand>();
        foreach (var part in project.parts.OfType<UVoicePart>()) {
            if (part.trackNo != trackNo || onlyPart != null && part != onlyPart || part.notes.Count == 0
                    || project.timeAxis.TickPosToMsPos(part.End) <= originMs
                    || project.timeAxis.TickPosToMsPos(part.position) >= endMs) continue;
            var command = BuildPitchCommand(project, part, originMs, endMs, out _);
            if (command != null) commands.Add(command);
        }
        if (commands.Count == 0) return 0;
        doc.StartUndoGroup("context.part.applypitch", deferValidate: true);
        try {
            foreach (var command in commands) doc.ExecuteCmd(command);
        } catch {
            doc.RollBackUndoGroup();
            throw;
        } finally {
            doc.EndUndoGroup();
        }
        return commands.Count;
    }

    UCommand? BuildPitchCommand(UProject project, UVoicePart part, double originMs,
            double endMs, out RmvpeApplySummary summary) {
        summary = default;
        if (MidiPitch.Length == 0 || part.notes.Count == 0 || !double.IsFinite(originMs)
                || !double.IsFinite(TimeStepSeconds) || TimeStepSeconds <= 0
                || !project.tracks[part.trackNo].TryGetExpDescriptor(project, Format.Ustx.PITD, out var descriptor)) {
            return null;
        }
        double frameMs = TimeStepSeconds * 1000;
        endMs = Math.Min(endMs, originMs + MidiPitch.Length * frameMs);
        var axis = project.timeAxis;
        var notes = part.notes.ToArray();
        int startTick = Math.Max(notes[0].position, axis.MsPosToTickPos(originMs) - part.position - 1);
        int endTick = Math.Min(notes.Max(n => n.End), axis.MsPosToTickPos(endMs) - part.position + 1);
        if (endTick <= startTick) return null;
        var baseline = BuildNoteBaseline(project, part, notes, startTick, endTick);
        var shapes = new List<ExpressionCurveShape>();
        int count = 0, clamped = 0, last = int.MinValue;
        PitchLineBuilder? line = null;
        foreach (var note in notes) {
            int from = Math.Max(Math.Max(startTick, note.position), last + 1);
            int to = Math.Min(endTick, note.End);
            for (int tick = from; tick < to; tick++) {
                double time = axis.TickPosToMsPos(part.position + tick);
                if (time >= endMs || !TrySamplePitch((time - originMs) / frameMs, out double pitch)) continue;
                if (tick != last + 1) FinishLine();
                double deviation = pitch * 100 - baseline[tick - startTick];
                if (deviation < descriptor.min || deviation > descriptor.max) clamped++;
                line ??= new PitchLineBuilder(.49);
                line.Add(tick, (int)Math.Round(Math.Clamp(deviation, descriptor.min, descriptor.max)));
                last = tick;
                count++;
            }
        }
        FinishLine();
        summary = new RmvpeApplySummary(count, clamped);
        if (count == 0) return null;
        var existing = part.curves.Find(curve => curve.abbr == Format.Ustx.PITD);
        int empty = ExpressionDefaultResolver.GetEffectiveDefaultInt(project, project.tracks[part.trackNo], descriptor.abbr);
        var result = ExpressionCurveEdit.OverlayShapes(descriptor, existing, shapes, empty);
        return ExpressionCurveEdit.Replace(part, existing, result, shapes[0].Start);

        // 只替换连续发声区间；保留原有的休止、擦除断点和区间外的插值。
        void FinishLine() {
            if (line == null) return;
            var points = line.Finish();
            shapes.Add(new ExpressionCurveShape(points[0].X, last + 1, points));
            line = null;
        }
    }

    static MergedSetCurveCommand CreateApplyCommand(UProject project, UVoicePart part,
            UCurve? existing, SortedDictionary<int, int> points) {
        // Keep exact integer-tick values: simplifying a steep correction at an off-grid
        // note boundary can reintroduce an octave spike on RenderPhrase's shifted grid.
        var xs = new List<int>();
        var ys = new List<int>();
        foreach (var point in points) {
            while (xs.Count >= 2
                    && (long)(ys[^1] - ys[^2]) * (point.Key - xs[^1])
                        == (long)(point.Value - ys[^1]) * (xs[^1] - xs[^2])) {
                xs.RemoveAt(xs.Count - 1);
                ys.RemoveAt(ys.Count - 1);
            }
            xs.Add(point.Key);
            ys.Add(point.Value);
        }
        return new MergedSetCurveCommand(project, part, Format.Ustx.PITD,
            existing?.xs.ToArray(), existing?.ys.ToArray(), xs.ToArray(), ys.ToArray());
    }

    bool TrySamplePitch(double frame, out double pitch) {
        pitch = 0;
        if (!double.IsFinite(frame) || frame < 0 || frame >= MidiPitch.Length) return false;
        int left = (int)Math.Floor(frame);
        int right = Math.Min(left + 1, MidiPitch.Length - 1);
        double fraction = frame - left;
        bool Voiced(int i) => float.IsFinite(MidiPitch[i])
            && (VoicedFrames == null || i < VoicedFrames.Length && VoicedFrames[i]);
        if (!Voiced(left)) return false;
        if (fraction <= 1e-7 || left == right) {
            pitch = MidiPitch[left];
            return true;
        }
        if (!Voiced(right)) return false;
        pitch = MidiPitch[left] + (MidiPitch[right] - MidiPitch[left]) * fraction;
        return true;
    }

    // RenderPhrase adds note bends and vibrato before PITD. Evaluate that same baseline
    // on every possible five-tick grid phase, without requiring a loaded singer/model.
    static float[] BuildNoteBaseline(UProject project, UVoicePart part, UNote[] notes,
            int startTick, int endTick) {
        var pitches = new float[endTick - startTick];
        int cursor = startTick;
        foreach (var note in notes) {
            int end = Math.Min(note.End, endTick);
            while (cursor < end) pitches[cursor++ - startTick] = note.AdjustedTone * 100;
        }
        foreach (var note in notes) {
            if (note.vibrato.length <= 0) continue;
            double durationMs = project.timeAxis.MsBetweenTickPos(
                part.position + note.position, part.position + note.End);
            float period = (float)(note.vibrato.period / durationMs);
            for (int tick = Math.Max(startTick, note.position); tick < endTick && tick + UCurve.interval <= note.End; tick++) {
                float position = (float)(tick - note.position) / note.duration;
                pitches[tick - startTick] = note.vibrato.Evaluate(position, period, note).Y * 100;
            }
        }
        int groupStart = 0;
        while (groupStart < notes.Length) {
            int groupEnd = groupStart + 1;
            while (groupEnd < notes.Length && notes[groupEnd - 1].End == notes[groupEnd].position) {
                groupEnd++;
            }
            for (int n = groupStart; n < groupEnd; n++) {
                var note = notes[n];
                var previous = n > 0 ? notes[n - 1] : null;
                double onsetMs = project.timeAxis.TickPosToMsPos(part.position + note.position);
                var points = note.pitch.data.Select(point => new Ustx.PitchPoint(
                    project.timeAxis.MsPosToTickPos(onsetMs + point.X) - part.position,
                    point.Y * 10 + note.AdjustedTone * 100, point.shape)).ToList();
                if (points.Count == 0) {
                    points.Add(new Ustx.PitchPoint(note.position, note.AdjustedTone * 100,
                        PitchPointShape.io, true));
                    points.Add(new Ustx.PitchPoint(note.End, note.AdjustedTone * 100,
                        PitchPointShape.io, true));
                } else if (note.pitch.snapFirst) {
                    // The next document validation derives this value after an octave correction.
                    points[0].Y = previous != null && previous.End == note.position
                        ? previous.AdjustedTone * 100 : note.AdjustedTone * 100;
                }
                if (points[0].X > note.position) {
                    points.Insert(0, new Ustx.PitchPoint(note.position, points[0].Y,
                        PitchPointShape.io, true));
                }
                if (points[^1].X < note.End) {
                    points.Add(new Ustx.PitchPoint(note.End, points[^1].Y,
                        PitchPointShape.io, true));
                }
                for (int i = 0; i < points.Count - 1; i++) {
                    var left = points[i];
                    var right = points[i + 1];
                    var before = points[Math.Max(0, i - 1)];
                    var after = points[Math.Min(points.Count - 1, i + 2)];
                    var spline = note.pitch.data.Count > 2 && left.shape == PitchPointShape.sp
                        && !right.autoCompleted
                        ? new CubicSplineSegment(before.X, before.Y, left.X, left.Y,
                            right.X, right.Y, after.X, after.Y) : null;
                    // RenderPhrase floors the first point's index to its own five-tick grid.
                    int first = Math.Max(notes[groupStart].position,
                        (int)left.X - (i == 0 ? UCurve.interval - 1 : 0));
                    int last = Math.Min(notes[groupEnd - 1].End, (int)right.X);
                    for (int tick = Math.Max(first, startTick); tick < Math.Min(last, endTick); tick++) {
                        float value = (float)(spline != null ? spline.GetY(tick)
                            : MusicMath.InterpolateShape(left.X, right.X, left.Y, right.Y,
                                tick, left.shape));
                        float flat = previous != null && tick < previous.End
                            ? previous.AdjustedTone * 100 : note.AdjustedTone * 100;
                        pitches[tick - startTick] += value - flat;
                    }
                }
            }
            groupStart = groupEnd;
        }
        return pitches;
    }
}

public class RmvpeTranscriber : IDisposable {
    const int SampleRate = 16000;
    const int HopLength = 160;
    const float Threshold = 0.03f;
    const int ChunkFrames = 500;
    const int ContextFrames = 50;

    readonly InferenceSession session;
    readonly string waveformInputName;
    readonly string thresholdInputName;
    readonly string f0OutputName;
    readonly string uvOutputName;
    readonly string modelPath;
    RunOptions? runOptions;
    readonly CancellationTokenSource interruption = new();
    bool disposed;

    public RmvpeTranscriber(CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        modelPath = ResolveModelPath();
        if (!File.Exists(modelPath)) {
            throw new MessageCustomizableException(
                "RMVPE not found",
                "<translate:errors.failed.transcribe.rmvpe>",
                new FileNotFoundException(modelPath),
                false,
                new[] { modelPath });
        }
        Log.Information("RMVPE loading model from {ModelPath}", modelPath);
        // Pitch extraction is a long-running model on typical songs. Honor
        // the intelligent-agent backend preference while retaining the safe
        // provider fallback when the requested GPU runtime is unavailable.
        var runnerChoice = OnnxRunnerChoice.CPU;
        session = Onnx.getInferenceSession(modelPath, runnerChoice);
        if (cancellationToken.IsCancellationRequested) {
            session.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        waveformInputName = ResolveWaveformInputName(session);
        thresholdInputName = ResolveThresholdInputName(session);
        f0OutputName = ResolveF0OutputName(session);
        uvOutputName = ResolveUvOutputName(session);
        Log.Information(
            "RMVPE session ready. inputWaveform={WaveformInput} inputThreshold={ThresholdInput} outputF0={F0Output} outputUv={UvOutput}",
            waveformInputName,
            thresholdInputName,
            f0OutputName,
            uvOutputName);
        runOptions = new RunOptions();
    }

    public static bool IsInstalled() {
        return new FileInfo(ResolveModelPath()) is { Exists: true, Length: > 0 };
    }

    public static string GetModelPath() {
        return ResolveModelPath();
    }

    static string ResolveModelPath() {
        var candidates = new List<string> {
            Path.Combine(PathManager.Inst.DependencyPath, "rmvpe", "rmvpe.onnx"),
            Path.Combine(PathManager.Inst.DependencyPath, "RMVPE", "rmvpe.onnx"),
            // Portable/release builds keep bundled dependencies next to the
            // executable.  Installed builds use the per-user dependency path
            // above, but developers and portable users should not have to
            // install RMVPE a second time when it was shipped with the build.
            Path.Combine(PathManager.Inst.RootPath, "Dependencies", "rmvpe", "rmvpe.onnx"),
            Path.Combine(PathManager.Inst.RootPath, "Dependencies", "RMVPE", "rmvpe.onnx"),
        };
        return candidates.FirstOrDefault(path => new FileInfo(path) is { Exists: true, Length: > 0 })
            ?? Path.Combine(PathManager.Inst.DependencyPath, "rmvpe", "rmvpe.onnx");
    }

    public RmvpeResult? Infer(UWavePart wavePart, double startMs = 0, double endMs = 0,
            CancellationToken cancellationToken = default, Action<int, int>? progress = null) {
        using var registration = cancellationToken.Register(Interrupt);
        interruption.Token.ThrowIfCancellationRequested();
        int startSample = 0;
        int endSample = wavePart.Samples.Length / wavePart.channels;
        int totalSamples = endSample;
        if (startMs > 0 || endMs > 0) {
            if (startMs > 0) {
                startSample = (int)(startMs * wavePart.sampleRate / 1000);
            }
            if (endMs > 0) {
                endSample = (int)(endMs * wavePart.sampleRate / 1000);
            }
            startSample = Math.Clamp(startSample, 0, totalSamples);
            endSample = Math.Clamp(endSample, startSample, totalSamples);
        }
        if (endSample <= startSample) {
            return null;
        }
        try {
            bool[]? voiced = null;
            var midiPitch = InferInChunks(wavePart.Samples, wavePart.channels,
                wavePart.sampleRate, startSample, endSample, InferChunk,
                interruption.Token, progress, frames => voiced = frames);
            return new RmvpeResult {
                TimeStepSeconds = (double)HopLength / SampleRate,
                MidiPitch = midiPitch,
                VoicedFrames = voiced,
            };
        } catch (OnnxRuntimeException) {
            if (interruption.IsCancellationRequested) {
                return null;
            }
            throw;
        }
    }

    float[] InferChunk(float[] samples) {
        for (var i = 0; i < samples.Length; ++i) {
            samples[i] = Math.Clamp(samples[i], -1f, 1f);
        }
        var waveform = new DenseTensor<float>(samples, new[] { 1, samples.Length });
        var threshold = new DenseTensor<float>(new[] { Threshold }, Array.Empty<int>());
        using var outputs = session.Run(new[] {
            NamedOnnxValue.CreateFromTensor(waveformInputName, waveform),
            NamedOnnxValue.CreateFromTensor(thresholdInputName, threshold),
        }, session.OutputNames, runOptions);
        var f0 = outputs.First(output => output.Name == f0OutputName).AsTensor<float>().ToArray();
        var uv = outputs.First(output => output.Name == uvOutputName).AsTensor<bool>().ToArray();
        if (f0.Length != uv.Length) {
            throw new InvalidDataException(
                $"Unexpected RMVPE output sizes: f0={f0.Length}, uv={uv.Length}");
        }
        var midi = new float[f0.Length];
        for (int i = 0; i < midi.Length; ++i) {
            var voiced = !uv[i] && f0[i] > 0;
            midi[i] = voiced
                ? (float)(69.0 + 12.0 * Math.Log2(f0[i] / 440.0))
                : float.NaN;
        }
        return midi;
    }

    /// <summary>
    /// Keep model activations and audio copies bounded, even for a whole song.
    /// Windows share context on both sides, but only their central frames are
    /// retained. Interpolate unvoiced gaps after stitching so chunk boundaries
    /// do not introduce artificial pitch plateaus.
    /// </summary>
    internal static float[] InferInChunks(float[] samples, int channels, int sourceSampleRate,
            int startSample, int endSample, Func<float[], float[]> inferChunk,
            CancellationToken cancellationToken, Action<int, int>? progress = null,
            Action<bool[]>? voicedFrames = null) {
        cancellationToken.ThrowIfCancellationRequested();
        var frameRate = SampleRate / HopLength;
        var totalFrames = (int)Math.Ceiling(
            (endSample - startSample) * (double)frameRate / sourceSampleRate);
        var midi = new float[totalFrames];
        progress?.Invoke(0, totalFrames);
        for (var startFrame = 0; startFrame < totalFrames; startFrame += ChunkFrames) {
            cancellationToken.ThrowIfCancellationRequested();
            var endFrame = Math.Min(startFrame + ChunkFrames, totalFrames);
            var windowStartFrame = Math.Max(0, startFrame - ContextFrames);
            var windowEndFrame = Math.Min(totalFrames, endFrame + ContextFrames);
            var windowStart = startSample + (int)((long)windowStartFrame * sourceSampleRate / frameRate);
            var windowEnd = (int)Math.Min(endSample,
                startSample + (long)windowEndFrame * sourceSampleRate / frameRate);
            var mono = ToMono(samples, windowStart, windowEnd, channels);
            // ToMono may return the source array for short mono clips. The
            // model input is clamped in place, so never pass that array through.
            if (ReferenceEquals(mono, samples)) {
                mono = (float[])mono.Clone();
            }
            var resampled = ResampleTo16k(mono, sourceSampleRate);
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = inferChunk(resampled);
            cancellationToken.ThrowIfCancellationRequested();
            var offset = startFrame - windowStartFrame;
            var count = endFrame - startFrame;
            if (chunk.Length < offset + count) {
                throw new InvalidDataException(
                    $"RMVPE returned {chunk.Length} frames; expected at least {offset + count}.");
            }
            Array.Copy(chunk, offset, midi, startFrame, count);
            progress?.Invoke(endFrame, totalFrames);
        }
        cancellationToken.ThrowIfCancellationRequested();
        voicedFrames?.Invoke(midi.Select(float.IsFinite).ToArray());
        InterpolateMidiPitch(midi);
        return midi;
    }

    static void InterpolateMidiPitch(float[] midi) {
        // Brief missed detections can be bridged, but silence and unvoiced tails have
        // no observed F0. Do not invent a sweep over an entire rest or fill its edges.
        const int maxGapFrames = 12;
        int previous = -1;
        for (int index = 0; index < midi.Length; index++) {
            if (!float.IsFinite(midi[index])) continue;
            int gap = index - previous - 1;
            if (previous >= 0 && gap > 0 && gap <= maxGapFrames) {
                float left = midi[previous];
                float right = midi[index];
                for (int i = 1; i <= gap; i++) {
                    midi[previous + i] = left + (right - left) * i / (gap + 1f);
                }
            }
            previous = index;
        }
    }

    static string ResolveWaveformInputName(InferenceSession session) {
        return session.InputNames.FirstOrDefault(name =>
                string.Equals(name, "waveform", StringComparison.OrdinalIgnoreCase))
            ?? session.InputNames.First();
    }

    static string ResolveThresholdInputName(InferenceSession session) {
        return session.InputNames.FirstOrDefault(name =>
                string.Equals(name, "threshold", StringComparison.OrdinalIgnoreCase))
            ?? session.InputNames.ElementAtOrDefault(1)
            ?? throw new InvalidDataException("RMVPE model must expose a threshold input.");
    }

    static string ResolveF0OutputName(InferenceSession session) {
        return session.OutputNames.FirstOrDefault(name =>
                string.Equals(name, "f0", StringComparison.OrdinalIgnoreCase))
            ?? session.OutputNames.First();
    }

    static string ResolveUvOutputName(InferenceSession session) {
        return session.OutputNames.FirstOrDefault(name =>
                string.Equals(name, "uv", StringComparison.OrdinalIgnoreCase))
            ?? session.OutputNames.ElementAtOrDefault(1)
            ?? throw new InvalidDataException("RMVPE model must expose a uv output.");
    }

    static float[] ToMono(float[] samples, int startSample, int endSample, int channels) {
        if (channels == 1 && startSample == 0 && endSample == samples.Length) {
            return samples;
        }
        var mono = new float[endSample - startSample];
        for (int i = 0; i < mono.Length; ++i) {
            float sum = 0;
            var offset = (startSample + i) * channels;
            for (int ch = 0; ch < channels; ++ch) {
                sum += samples[offset + ch];
            }
            mono[i] = sum / channels;
        }
        return mono;
    }

    static float[] ResampleTo16k(float[] samples, int sourceSampleRate) {
        if (sourceSampleRate == SampleRate) {
            return samples;
        }
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sourceSampleRate, 1);
        using var stream = new RawSourceWaveStream(
            new MemoryStream(System.Runtime.InteropServices.MemoryMarshal
                .AsBytes(samples.AsSpan()).ToArray()),
            format);
        ISampleProvider provider = new WdlResamplingSampleProvider(stream.ToSampleProvider(), SampleRate);
        var result = new List<float>();
        var buffer = new float[SampleRate];
        int n;
        while ((n = provider.Read(buffer, 0, buffer.Length)) > 0) {
            for (int i = 0; i < n; ++i) {
                result.Add(buffer[i]);
            }
        }
        return result.ToArray();
    }

    void Dispose(bool disposing) {
        if (!disposed) {
            if (disposing) {
                session.Dispose();
                runOptions?.Dispose();
                interruption.Dispose();
            }
            disposed = true;
        }
    }

    public void Interrupt() {
        if (!disposed && runOptions != null) {
            interruption.Cancel();
            runOptions.Terminate = true;
        }
    }

    public void Dispose() {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
