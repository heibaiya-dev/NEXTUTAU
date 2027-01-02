#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using NextUTAU.Watermarks;
using static NextUTAU.Watermarks.AudioMarkFormat;

namespace AudioMarkReader;

internal readonly record struct Match(string Code, string ScreenPrefix);

/// <summary>软判决 Viterbi。按路径代价回溯少量备选，任何候选都必须通过完整的 48 位校验。</summary>
internal sealed class SoftDecoder
{
    private const int States = 1 << Memory;
    private readonly int[] parity = Enumerable.Range(0, States * 2).Select(AudioMarkFormat.Parity).ToArray();
    private readonly byte[] previous = new byte[Steps * States];
    private readonly float[] penalty = new float[Steps * States];
    private readonly PriorityQueue<Branch, float> queue = new();
    private readonly record struct Branch(int Step, int Parent);

    internal Match? Decode(ReadOnlySpan<float> soft, int attempts)
    {
        Span<float> scores = stackalloc float[States];
        Span<float> next = stackalloc float[States];
        Span<float> metric = stackalloc float[1 << Rate];
        scores.Fill(float.NegativeInfinity);
        scores[0] = 0;
        for (int step = 0; step < Steps; step++)
        {
            for (int symbol = 0; symbol < metric.Length; symbol++)
            {
                float value = 0;
                for (int j = 0; j < Rate; j++)
                {
                    float weight = soft[step * Rate + j];
                    value += (symbol & (1 << j)) != 0 ? weight : -weight;
                }
                metric[symbol] = value;
            }
            for (int state = 0; state < States; state++)
            {
                int low = state >> 1, high = low + States / 2;
                float a = scores[low] + metric[parity[state]];
                float b = scores[high] + metric[parity[state + States]];
                int index = step * States + state;
                previous[index] = (byte)(a > b ? low : high);
                penalty[index] = MathF.Abs(a - b);
                next[state] = MathF.Max(a, b);
            }
            next.CopyTo(scores);
        }

        // 每次只在上一次分岔之前扩展；这样每条路径只有一个父节点。
        Span<byte> message = stackalloc byte[MessageBytes];
        Span<byte> check = stackalloc byte[CheckBytes];
        Span<float> deviations = stackalloc float[Steps];
        queue.Clear();
        Span<Branch> paths = stackalloc Branch[attempts];
        paths[0] = new Branch(Steps, 0);
        float cost = 0;
        Span<int> alternate = stackalloc int[Steps];
        alternate.Fill(-1);
        for (int trial = 0; trial < attempts; trial++)
        {
            message.Clear();
            int state = 0;
            // 链中最早的分岔在表头，而回溯从终态开始。先标出所有分岔，防止漏掉父路径。
            for (int cursor = trial; cursor > 0; cursor = paths[cursor].Parent)
                alternate[paths[cursor].Step] = trial;
            for (int step = Steps - 1; step >= 0; step--)
            {
                if (step < MessageBytes * 8) message[step / 8] |= (byte)((state & 1) << (step % 8));
                int index = step * States + state;
                deviations[step] = penalty[index];
                state = previous[index];
                if (alternate[step] == trial) state ^= States / 2;
            }
            Checksum(message[..^CheckBytes], check);
            if (check.SequenceEqual(message[^CheckBytes..]))
            {
                string hex = Convert.ToHexString(message[..CodeBytes]);
                string code = string.Join('-', Enumerable.Range(0, 4).Select(i => hex.Substring(i * 8, 8)));
                return new Match(code, Convert.ToHexStringLower(message.Slice(CodeBytes, LinkBytes)));
            }
            if (trial + 1 == attempts) break;
            for (int step = Memory; step < paths[trial].Step; step++)
            {
                float distance = cost + deviations[step];
                if (float.IsFinite(distance)) queue.Enqueue(new Branch(step, trial), distance);
            }
            if (!queue.TryDequeue(out paths[trial + 1], out cost)) break;
        }
        return null;
    }
}
