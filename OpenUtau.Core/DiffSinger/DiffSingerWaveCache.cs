using System;
using System.IO;
using System.Runtime.InteropServices;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>缓存的是应用 DYN 之前的音频。把预测曲线与 WAV 一起保存，命中时无需创建 ONNX 会话。</summary>
    internal sealed class DiffSingerWaveCache {
        const int CurveVersion = 1;
        internal readonly double Depth;
        internal readonly int Steps;
        internal readonly int VarianceSteps;
        internal readonly bool FlatPitch;
        internal readonly bool ZeroF0;
        internal readonly string WavPath;
        readonly string curvesPath;

        internal DiffSingerWaveCache(RenderPhrase phrase, DiffSingerSinger singer) {
            var config = singer.dsConfig;
            var prefs = Preferences.Default;
            if (config.useVariableDepth && config.maxDepth < 0) {
                throw new InvalidDataException("Max depth is unset or is negative.");
            }
            Depth = config.useVariableDepth ? Math.Min(prefs.DiffSingerDepth, config.maxDepth) : 1.0;
            Steps = Math.Min(DiffSingerUtils.ClampSteps(prefs.DiffSingerSteps),
                config.useContinuousAcceleration ? DiffSingerUtils.MaxSteps : DiffSingerUtils.LegacyTimesteps);
            VarianceSteps = DiffSingerUtils.ClampSteps(prefs.DiffSingerStepsVariance);
            FlatPitch = prefs.DiffSingerAcousticFlatPitch;
            ZeroF0 = prefs.DiffSingerAcousticF0ZeroEnabled;
            using var key = new RenderHashStream();
            using var writer = new BinaryWriter(key);
            writer.Write(singer.Location ?? string.Empty);
            writer.Write(config.acoustic ?? string.Empty);
            writer.Write(config.vocoder ?? string.Empty);
            writer.Write(Depth);
            writer.Write(Steps);
            writer.Write(VarianceSteps);
            writer.Write(FlatPitch);
            if (FlatPitch && phrase.pitchesBeforeBend != null) RenderHashStream.WriteCurve(writer, phrase.pitchesBeforeBend);
            writer.Write(ZeroF0);
            writer.Write(prefs.DiffSingerUnvoicedConsonantAcousticF0Interpolate);
            writer.Write(prefs.DiffSingerPhonemeVarianceRemap);
            WavPath = Path.Join(PathManager.Inst.CachePath, $"ds-f32-{phrase.DryHash:x16}-{key.Digest():x16}.wav");
            curvesPath = Path.ChangeExtension(WavPath, ".dsvar");
        }

        internal float[]? Read(RenderPhrase phrase) {
            if (DiffSingerAcousticRetake.HasPendingForceRetake(phrase) || !File.Exists(WavPath)) return null;
            try {
                return Wave.ReadMonoWav(WavPath);
            } catch (Exception error) when (error is IOException or InvalidDataException or FormatException or
                    ArgumentException or NotSupportedException or InvalidOperationException) {
                Log.Warning(error, "Cannot read DiffSinger WAV cache; re-rendering");
                return null;
            }
        }

        internal void Write(float[] samples, VarianceResult? variance) {
            Wave.WriteMonoFloatWav(WavPath, samples);
            try {
                if (variance is not { } result || !Preferences.Default.DiffSingerTensorCache) {
                    File.Delete(curvesPath);
                    return;
                }
                using var stream = File.Create(curvesPath);
                using var writer = new BinaryWriter(stream);
                writer.Write(CurveVersion);
                writer.Write(result.frameMs);
                writer.Write(result.headFrames);
                writer.Write(result.tailFrames);
                writer.Write(result.totalFrames);
                void WriteChannel(float[]? channel) {
                    writer.Write(channel?.Length ?? 0);
                    if (channel != null) writer.Write(MemoryMarshal.AsBytes(channel.AsSpan()));
                }
                WriteChannel(result.energy);
                WriteChannel(result.breathiness);
                WriteChannel(result.voicing);
                WriteChannel(result.tension);
                WriteChannel(result.mouthOpening);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                Log.Debug(error, "Could not cache DiffSinger display curves");
            }
        }

        internal VarianceResult? ReadCurves() {
            if (!Preferences.Default.DiffSingerTensorCache || !File.Exists(curvesPath)) return null;
            try {
                using var stream = File.OpenRead(curvesPath);
                using var reader = new BinaryReader(stream);
                if (reader.ReadInt32() != CurveVersion) return null;
                float frameMs = reader.ReadSingle();
                int head = reader.ReadInt32(), tail = reader.ReadInt32(), frames = reader.ReadInt32();
                if (!float.IsFinite(frameMs) || frameMs <= 0 || head < 0 || tail < 0 || frames is <= 0 or > 1_000_000) return null;
                float[]? ReadChannel() {
                    int count = reader.ReadInt32();
                    if (count == 0) return null;
                    if (count != frames || (long)count * sizeof(float) > stream.Length - stream.Position) {
                        throw new InvalidDataException("Invalid DiffSinger curve length.");
                    }
                    var channel = new float[count];
                    stream.ReadExactly(MemoryMarshal.AsBytes(channel.AsSpan()));
                    return channel;
                }
                return new VarianceResult {
                    frameMs = frameMs, headFrames = head, tailFrames = tail, totalFrames = frames,
                    energy = ReadChannel(), breathiness = ReadChannel(), voicing = ReadChannel(),
                    tension = ReadChannel(), mouthOpening = ReadChannel(),
                };
            } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) {
                Log.Debug(error, "Could not read cached DiffSinger display curves");
                return null;
            }
        }
    }
}
