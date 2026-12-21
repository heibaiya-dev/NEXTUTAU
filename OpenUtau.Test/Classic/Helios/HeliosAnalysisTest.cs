using System;
using System.Linq;
using System.Numerics;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.Render;
using Xunit;
using static OpenUtau.Classic.Helios.HeliosSource;

namespace OpenUtau.Classic.Helios;

public class HeliosAnalysisTest {
    internal static HeliosSource Vowel(double hz = 220, int duration = 300, int attack = 0, int release = 0) {
        int n = (int)(duration * Rate / 1000.0);
        var h = new float[n];
        var wave = new float[n];
        var rand = new Random(40);
        for (int i = 0; i < n; i++) {
            double ms = 1000.0 * i / Rate;
            if (ms < attack || ms > duration - release) {
                wave[i] = (float)(0.06 * (rand.NextDouble() - 0.5));
                continue;
            }
            double t = 2 * Math.PI * i * hz / Rate;
            wave[i] = h[i] = (float)(0.13 * Math.Sin(t) + 0.05 * Math.Sin(2 * t) + 0.025 * Math.Sin(9 * t));
        }
        var f0 = Enumerable.Range(0, duration / 5 + 1)
            .Select(i => i * 5 < attack || i * 5 > duration - release ? 0 :
                hz * Math.Pow(2, 12 * Math.Sin(0.48 * i) / 1200)).ToArray();
        return new HeliosSource(wave, h, f0, 5);
    }

    internal static HeliosUnit Unit(double ms, double pos = 0, double fixedMs = 0, string path = "a") =>
        new(path, pos, [new(0, 0), new(5, 100), new(8, 100),
            new((float)ms - 7, 100), new((float)ms, 0)], 0, fixedMs, 0, 1, 0, false, false);

    [Fact]
    public void UnmodifiedLogMelMatchesVocoderFrontend() {
        var src = Vowel(220, 100, 24, 10);
        var reference = new HifiMelSpectrogram(Rate, Fft, Fft, Hop, 40, 16000, Bins)
            .Compute(src.Waveform, 0);
        HifiMelSpectrogram.LogCompress(reference);
        Assert.Equal(reference.Length, src.LogMel.Length);
        for (int i = 0; i < reference.Length; i++) {
            for (int j = 0; j < Bins; j++) {
                Assert.InRange(Math.Abs(reference[i][j] - src.LogMel[i][j]), 0, 0.00001);
            }
        }
        Assert.True(src.NoiseShare[3] > 0.99);
        Assert.True(src.Voiced[15] > 0.95);
        Assert.InRange(src.NoiseShare[15], 0, 0.01);
    }

    [Fact]
    public void ReleaseIsVisitedExactlyOnceAndKeepsItsDuration() {
        var src = Vowel(220, 300, 35, 41);
        var map = new HeliosTiming(src, Unit(3000, fixedMs: 30));
        Assert.True(map.HasSustain);
        Assert.InRange(map.SustainStart, 35, 150);
        Assert.InRange(map.SustainEnd, 160, 259);
        Assert.Equal(0, map.SourceMs(0), 6);
        Assert.Equal(23, map.SourceMs(23), 6);
        Assert.Equal(259, map.SourceMs(2959), 6);
        Assert.Equal(300, map.SourceMs(3000), 6);
        var samples = Enumerable.Range(0, 3000).Select(i => map.SourceMs(i)).ToArray();
        Assert.Equal(41, samples.Count(t => t >= 259));
        Assert.True(samples.Zip(samples.Skip(1)).All(pair => pair.First <= pair.Second));
    }

    [Theory]
    [InlineData(1, 1.5)]
    [InlineData(70, 1.5)]
    [InlineData(110, 0.5)]
    [InlineData(30000, 1)]
    public void NegativeCutoffAndVelocityStayInsideOto(double duration, double speed) {
        var src = Vowel();
        var unit = Unit(duration, fixedMs: 50) with { Speed = speed, Offset = 30, Cutoff = -220 };
        var map = new HeliosTiming(src, unit);
        Assert.Equal(30, map.SourceMs(-5), 7);
        Assert.Equal(30 + Math.Min(10, duration) / speed, map.SourceMs(10), 7);
        double prev = 30;
        for (int i = 0; i <= 1000; i++) {
            double s = map.SourceMs(duration * i / 1000);
            Assert.InRange(s, prev - 1e-7, 250 + 1e-7);
            prev = s;
        }
        if (duration > 50 * speed) Assert.Equal(250, prev, 6);
    }

    [Fact]
    public void PureConsonantNeverLoopsOrLeaksIntoNextEntry() {
        var src = Vowel(220, 300, 165);
        var unit = Unit(700, fixedMs: 40) with { Cutoff = 160 };
        var map = new HeliosTiming(src, unit);
        Assert.False(map.HasSustain);
        Assert.Equal(140, map.ActiveMs, 6);
        Assert.Equal(140, map.SourceMs(800), 6);
        var onlyFixed = new HeliosTiming(src, unit with { Fixed = 220, Speed = 0.5 });
        Assert.False(onlyFixed.HasSustain);
        Assert.Equal(70, onlyFixed.ActiveMs, 6);
        Assert.Throws<CutOffBeforeOffsetError>(() => new HeliosTiming(src, unit with { Offset = 160 }));
    }

    [Fact]
    public void MicroPitchIsBoundedAndRejectsOctavesAndUnvoicedFrames() {
        double[] f0 = Enumerable.Repeat(220.0, 70).ToArray();
        f0[12] = 440;
        f0[20] = 0;
        f0[30] = double.NaN;
        f0[47] = 225;
        var residual = PitchResidual(f0, 5);
        foreach (int j in new[] { 0, 11, 12, 13, 20, 21, 29, 30, 31, 63 }) Assert.Equal(0, residual[j]);
        Assert.InRange(residual[47], 1, 18);
        Assert.All(residual, v => Assert.InRange(v, -18, 18));
    }

    [Fact]
    public void EnvelopeIncludesAttackDecayAndPreutterance() {
        Vector2[] env = [new(-30, 0), new(-10, 160), new(0, 80), new(100, 40), new(120, 0)];
        var u = Unit(120, 50) with { Envelope = env, Skip = 11 };
        Assert.Equal(20, u.Begin);
        Assert.Equal(161, u.Required);
        Assert.Equal(0.8, u.Gain(30), 6);
        Assert.Equal(1.6, u.Gain(40), 6);
        Assert.Equal(0.6, u.Gain(100), 6);
        Assert.Equal(0.2, u.Gain(160), 6);
        Assert.Equal(0, u.Gain(170));
    }
}
