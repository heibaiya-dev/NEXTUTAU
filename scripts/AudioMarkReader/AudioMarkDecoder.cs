#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using NWaves.Transforms;
using static NextUTAU.Watermarks.AudioMarkFormat;

namespace AudioMarkReader;

/// <summary>独立于原音和设备名单的盲读取。输入为 24 kHz 单声道，保留半码片定时精度。</summary>
internal sealed class AudioMarkDecoder : IDisposable
{
    internal const int SampleRate = ChipRate * 2;
    internal const int Window = SampleRate * 3;
    private const int Length = Period * 2;
    private const int Mask = Length - 1;
    private const int Block = 1024;
    private readonly Fft fft = new(Length), local = new(Block);
    private readonly float[] pilotR = new float[Length], pilotI = new float[Length];
    private readonly float[] real = new float[Length], imag = new float[Length], folded = new float[Length];
    private readonly float[] whitened = new float[Window], taper = new float[Block];
    private readonly float[] frame = new float[Block], quadrature = new float[Block];
    private readonly SoftDecoder decoder = new();
    private Match? windowMatch;
    private bool windowEvidence;
    private Match? candidate;
    private float[]? expected;
    private Stream? pending;

    internal AudioMarkDecoder()
    {
        for (int i = 0; i < Period; i++)
        {
            if (Layout[i].Bit < 0) pilotR[2 * i] = Layout[i].Sign;
        }
        fft.Direct(pilotR, pilotI);
        for (int i = 0; i < Block; i++) taper[i] = MathF.Sin(MathF.PI * i / Block);
    }

    internal Match? Result => Conflict ? null : candidate;
    internal bool Conflict { get; private set; }

    public void Dispose() => pending?.Dispose();

    internal void Scan(ReadOnlySpan<float> audio)
    {
        if (audio.Length < SampleRate / 5 || Conflict) return;
        // 搜索路径和回溯预算只取决于本窗口，不能被先前窗口的候选缩减。
        windowMatch = null;
        windowEvidence = false;
        Search(audio, Filter.Normal);
        if (!Conflict && windowMatch == null) Search(audio, Filter.Limited);
        if (!Conflict && windowMatch == null && windowEvidence)
        {
            Search(audio, Filter.Clipped);
            if (!Conflict && windowMatch == null) Search(audio, Filter.Treble);
        }
        if (Conflict || windowMatch is not Match match) return;
        if (candidate is Match previous)
        {
            if (previous != match) Conflict = true;
            return;
        }
        candidate = match;
        expected = Encode(match.Code, match.ScreenPrefix);
        if (pending == null) return;
        using (pending)
        {
            pending.Position = 0;
            Span<float> part = stackalloc float[CodedBits];
            while (!Conflict && pending.Position < pending.Length)
            {
                pending.ReadExactly(MemoryMarshal.AsBytes(part));
                Check(part, expected);
            }
        }
        pending = null;
    }

    // 导频清晰的短片段可能不足以独立解码。首个候选之前只保存软判决，
    // 超过 128 份则转入关闭即删除的私有文件；之后边读边核对，不重复解码音频。
    private void Observe(ReadOnlySpan<float> part)
    {
        windowEvidence = true;
        if (expected != null)
        {
            Check(part, expected);
            return;
        }
        pending ??= new MemoryStream();
        if (pending is MemoryStream memory && memory.Length >= 128 * CodedBits * sizeof(float))
        {
            var options = new FileStreamOptions {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.DeleteOnClose | FileOptions.SequentialScan
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            pending = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
            memory.WriteTo(pending);
            memory.Dispose();
        }
        pending.Write(MemoryMarshal.AsBytes(part));
    }

    private void Check(ReadOnlySpan<float> part, ReadOnlySpan<float> reference)
    {
        double dot = 0, power = 0;
        for (int i = 0; i < 1024; i++)
        {
            var (bit, sign) = Layout[i];
            if (bit >= 0)
            {
                dot += part[bit] * sign * Math.Sign(reference[i]);
                power += part[bit] * part[bit];
            }
        }
        if (dot < 2.5 * Math.Sqrt(power)) Conflict = true;
    }

    private enum Filter { Normal, Limited, Clipped, Treble }

    private void Search(ReadOnlySpan<float> audio, Filter filter)
    {
        Whiten(audio, filter);
        ReadOnlySpan<float> signal = whitened.AsSpan(0, audio.Length);
        Span<float> soft = stackalloc float[CodedBits];
        float confidence = Align(signal, soft);
        if (confidence >= 5) TryDecode(soft, confidence > 7.5f && windowMatch == null ? 1024 : 128);

        // 分区独立复核，不能让整段里的强设备掩盖另一个能通过校验的设备。
        Span<float> combined = stackalloc float[CodedBits];
        for (int parts = 2; parts <= 3 && !Conflict && signal.Length >= SampleRate / 2 * parts; parts++)
        {
            combined.Clear();
            int count = 0;
            for (int i = 0; i < parts && !Conflict; i++)
            {
                int start = signal.Length * i / parts, end = signal.Length * (i + 1) / parts;
                float score = Align(signal[start..end], soft);
                if (score < 4.7f) continue;
                TryDecode(soft, 32);
                count++;
                for (int j = 0; j < CodedBits; j++) combined[j] += soft[j] * score;
            }
            if (count >= 2 && windowMatch == null) TryDecode(combined, 128);
        }
        if (Conflict || signal.Length < SampleRate / 2) return;

        // 拼接会打断导频相位。短段分别寻相，再按有效导频强度合并软判决，而不是拼接解码字符串。
        combined.Clear();
        int accepted = 0;
        const int hop = SampleRate / 4;
        for (int start = 0; start <= signal.Length - hop * 2; start += hop)
        {
            float score = Align(signal.Slice(start, hop * 2), soft);
            if (score < 4.65f) continue;
            accepted++;
            for (int i = 0; i < CodedBits; i++) combined[i] += soft[i] * score;
            if (score > 6) TryDecode(soft, 1);
            if (Conflict) return;
        }
        if (accepted >= 2) TryDecode(combined, 128);
    }

    private void TryDecode(ReadOnlySpan<float> soft, int attempts)
    {
        if (Conflict || decoder.Decode(soft, attempts) is not Match match) return;
        if (windowMatch is Match previous && previous != match) Conflict = true;
        windowMatch = match;
    }

    // 半重叠正弦窗，抑制强谐波。归一化各帧的残差，减小增益、限幅和压缩带来的幅度偏差。
    private void Whiten(ReadOnlySpan<float> input, Filter filter)
    {
        Array.Clear(whitened);
        for (int start = -Block / 2; start < input.Length; start += Block / 2)
        {
            int first = Math.Max(0, -start), last = Math.Min(Block, input.Length - start);
            Array.Clear(frame);
            Array.Clear(quadrature);
            float energy = 0;
            for (int i = first; i < last; i++)
            {
                float value = input[start + i];
                float x = (filter == Filter.Clipped ? MathF.Tanh(value * 2.3f) : value) * taper[i];
                frame[i] = x;
                energy += x * x;
            }
            if (!float.IsFinite(energy) || energy < 1e-7f) continue;
            local.Direct(frame, quadrature);
            for (int i = 0; i < Block; i++)
            {
                int bin = Math.Min(i, Block - i);
                float power = frame[i] * frame[i] + quadrature[i] * quadrature[i];
                // 窄带内容避免放大被编码器掏空的频带；深度削波时另试过零和高频瞬态。
                float regularized = power + energy * 0.003f;
                float gain = filter switch
                {
                    Filter.Limited => bin is >= 32 and <= 214 ? 1 / MathF.Sqrt(regularized) : 0,
                    Filter.Treble => bin is >= 22 and <= 256 ? bin * MathF.Sqrt(bin / (power + energy * 0.01f)) : 0,
                    _ => bin is >= 22 and <= 252 ? 1 / MathF.Sqrt(regularized * MathF.Sqrt(regularized)) : 0
                };
                frame[i] *= gain;
                quadrature[i] *= gain;
            }
            local.InverseNorm(frame, quadrature);
            float norm = 0;
            for (int i = 0; i < Block; i++) norm += frame[i] * frame[i];
            norm = 1 / MathF.Sqrt(norm + 1e-9f);
            for (int i = first; i < last; i++) whitened[start + i] += frame[i] * taper[i] * norm;
        }
    }

    private float Align(ReadOnlySpan<float> signal, Span<float> soft)
    {
        Array.Clear(folded);
        for (int i = 0; i < signal.Length; i++) folded[i & Mask] += signal[i];
        folded.CopyTo(real, 0);
        Array.Clear(imag);
        fft.Direct(real, imag);
        for (int i = 0; i < Length; i++)
        {
            float a = real[i], b = imag[i];
            real[i] = a * pilotR[i] + b * pilotI[i];
            imag[i] = b * pilotR[i] - a * pilotI[i];
        }
        fft.InverseNorm(real, imag);
        int peak = 0;
        double total = 0;
        for (int i = 0; i < Length; i++)
        {
            total += real[i] * real[i];
            if (MathF.Abs(real[i]) > MathF.Abs(real[peak])) peak = i;
        }
        if (!(total > 0)) return 0;
        float score = (float)(MathF.Abs(real[peak]) / Math.Sqrt(total / Length));
        if (score < 4.6f) return 0;

        // 插值到相关峰，声道反相或任意起点不会改变码字的极性和排列。
        float left = real[(peak - 1) & Mask], right = real[(peak + 1) & Mask];
        float denominator = 2 * real[peak] - left - right;
        float delta = denominator == 0 ? 0 : (right - left) / (2 * denominator);
        float polarity = MathF.CopySign(1, real[peak]);
        soft.Clear();
        for (int i = 0; i < Period; i++)
        {
            var (bit, sign) = Layout[i];
            if (bit < 0) continue;
            int j = peak + 2 * i;
            float a = folded[(j - 1) & Mask], b = folded[j & Mask], c = folded[(j + 1) & Mask];
            float sample = b + 0.5f * delta * (c - a + delta * (a + c - 2 * b));
            soft[bit] += sample * sign * polarity;
        }
        if (score >= 6.25f) Observe(soft);
        return score;
    }
}
