using System;
using System.IO;
using System.Linq;
using System.Threading;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;
using static OpenUtau.Classic.Helios.HeliosAnalysisTest;
using static OpenUtau.Classic.Helios.HeliosEngine;
using static OpenUtau.Classic.Helios.HeliosSource;

namespace OpenUtau.Classic.Helios;

public class HeliosEngineTest {
    static HeliosControls[] Flat(int length) => Enumerable.Repeat(new HeliosControls(6900), FrameCount(length)).ToArray();

    [Fact]
    public void ExposedForClassicBanksWithBothModelsAndEditableCurves() {
        Assert.Contains("HELIOS", Renderers.GetSupportedRenderers(USingerType.Classic));
        Assert.Contains("HELIOS", Renderers.getRendererOptions());
        Assert.DoesNotContain("HELIOS", Renderers.GetSupportedRenderers(USingerType.DiffSinger));
        var renderer = Assert.IsType<HeliosRenderer>(Renderers.CreateRenderer("HELIOS"));
        Assert.Equal("HELIOS", renderer.ToString());
        Assert.Equal("HELIOS", Renderers.GetExpressionGraphSlot("HELIOS"));
        var settings = new URenderSettings { renderer = Renderers.HELIOS };
        var models = PackageRequirements.For(settings);
        Assert.Contains(Hnsep.PackageId, models);
        Assert.Contains(HifiVocoder.PackageId, models);
        var curves = renderer.GetSuggestedExpressions(null!, settings);
        Assert.Equal(new[] { "nat", "leg", "art", "ntr" }, curves.Select(c => c.abbr));
        Assert.All(curves, c => {
            Assert.Equal(UExpressionType.Curve, c.type);
            Assert.True(renderer.SupportsExpression(c));
        });
        var project = new UProject();
        Ustx.AddDefaultExpressions(project);
        foreach (string id in new[] { "mod+", "pitd", "dyn", "tenc", "brec", "voic", "genc", "opec", "dir" }) {
            Assert.True(renderer.SupportsExpression(project.expressions[id]), id);
        }
    }

    [Fact]
    public void OneVocoderPassForOverlappingUnitsWithAbsolutePitchAndExactTrim() {
        int n = Rate + 37;
        var srcA = Vowel();
        var srcB = Vowel(330);
        var c = Flat(n);
        for (int j = 0; j < c.Length; j++) c[j] = c[j] with { Pitch = 6900 + 2 * j, Natural = 0 };
        int runs = 0;
        float[] Voice(float[][] mel, double[] f0) {
            runs++;
            Assert.Equal(c.Length + Context * 2, mel.Length);
            Assert.Equal(mel.Length, f0.Length);
            for (int j = 0; j < c.Length; j++) {
                Assert.Equal(440 * Math.Pow(2, 2 * j / 1200.0), f0[j + Context], 6);
                Assert.Equal(128, mel[j + Context].Length);
                Assert.All(mel[j + Context], x => Assert.True(float.IsFinite(x)));
            }
            var audio = new float[mel.Length * OutputHop];
            audio[Context * OutputHop + 1234] = 0.375f;
            return audio;
        }
        var samples = new HeliosEngine(n, c).Render([Unit(545), Unit(501, 500, path: "b")],
            path => path == "a" ? srcA : srcB, Voice);
        Assert.Equal(1, runs);
        Assert.Equal(n, samples.Length);
        Assert.Equal(0.375f, samples[1234], 6);
        Assert.Equal(1, samples.Count(v => v != 0));
    }

    [Fact]
    public void NoiseMaskRestoresOriginalUnvoicedSamplesAndDoesNotDoubleThem() {
        const int n = 4410;
        var src = Vowel(220, 100, 100);
        float[] Run(double art) {
            var controls = Flat(n).Select(c => c with { Articulation = art }).ToArray();
            return new HeliosEngine(n, controls).Render([Unit(100)], _ => src, (mel, _) =>
                Enumerable.Repeat(0.07f, mel.Length * OutputHop).ToArray());
        }
        var restored = Run(100);
        var neural = Run(0);
        for (int i = 512; i < n - 512; i++) {
            Assert.Equal(src.Waveform[i], restored[i], 5);
            Assert.Equal(0.07f, neural[i], 6);
        }
    }

    [Fact]
    public void ShortNoiseAndSilenceCannotLeakThroughPaddedVocoderOutput() {
        int n = Rate;
        var src = Vowel(220, 100, 100);
        var samples = new HeliosEngine(n, Flat(n)).Render([Unit(1000)], _ => src,
            (mel, _) => Enumerable.Repeat(0.01f, mel.Length * OutputHop).ToArray());
        Assert.True(samples.Take(4000).Max(Math.Abs) > 0.01f);
        Assert.True(samples.Skip(4410).All(x => x == 0));
    }

    [Fact]
    public void LegatoCrossesVoicedBoundaryOnlyAndDoesNotRewriteSource() {
        float[][] a = [[-2], [-2], [-2], [-4], [-4], [-4]];
        int[] owners = [0, 0, 0, 1, 1, 1];
        var controls = Enumerable.Repeat(new HeliosControls(6000, Legato: 100), 6).ToArray();
        var blended = HeliosSpectrum.Coarticulate(a, owners, [1, 1, 1, 1, 1, 1], controls);
        Assert.True(blended[2][0] < -2 && blended[3][0] > -4);
        Assert.True(blended[2][0] >= blended[3][0]);
        Assert.Equal(-2f, a[2][0]);
        var protectedJoin = HeliosSpectrum.Coarticulate(a, owners, [1, 1, 1, 0, 1, 1], controls);
        Assert.Equal(a, protectedJoin);
        var off = controls.Select(c => c with { Legato = 0 }).ToArray();
        Assert.Equal(a, HeliosSpectrum.Coarticulate(a, owners, [1, 1, 1, 1, 1, 1], off));
    }

    [Fact]
    public void OutputAxisRetainsIndependentExpressionAtTheSameSourceFrame() {
        var src = Vowel();
        var spec = new HeliosSpectrum([new(6000, Tension: -70), new(6000, Tension: 70),
            new(6000, Voicing: 0), new(6000), new(6000, Gender: 35), new(6000, Opening: 100)]);
        for (int i = 0; i < 6; i++) spec.Add(i, 0, src, 150, 1, false);
        var (mel, _) = spec.Finish();
        Assert.True(mel[1].Skip(20).Sum() > mel[0].Skip(20).Sum());
        Assert.True(mel[2].Max() < -18);
        Assert.NotEqual(mel[3], mel[4]);
        Assert.NotEqual(mel[3], mel[5]);
    }

    [Fact]
    public void NaturalPitchHonorsModPlusAndDoesNotAddJitterToUnvoicedFrames() {
        var src = Vowel(220, 300, 45);
        var x = src.MicroCents.Max(Math.Abs);
        Assert.True(x > 1);
        int i = Array.FindIndex(src.MicroCents, v => Math.Abs(v) == x);
        double ms = (i + 0.5) * StepMs;
        var spec = new HeliosSpectrum([new(6900, 100), new(6900, 0), new(6900, 100), new(6900, 100)]);
        spec.Add(0, 0, src, ms, 1, false);
        spec.Add(1, 0, src, ms, 1, false);
        spec.Add(2, 0, src, ms, 1, true);
        spec.Add(3, 0, src, 12, 1, false);
        var (_, f0) = spec.Finish();
        Assert.Equal(x, Math.Abs(1200 * Math.Log2(f0[0] / 440)), 4);
        foreach (var hz in f0.Skip(1)) Assert.Equal(440, hz, 6);
    }

    [Fact]
    public void CancelledWorkNeverStartsAnalysisOrSynthesis() {
        int n = Rate;
        var engine = new HeliosEngine(n, Flat(n), new CancellationToken(true));
        Assert.Throws<OperationCanceledException>(() =>
            engine.Render([Unit(1000)], _ => throw new Exception(), (_, _) => throw new Exception()));
    }

    [Fact]
    public void CacheRoundTripsFloatAudioAndRejectsWrongLengthsAndDamagedFiles() {
        string path = Path.Combine(Path.GetTempPath(), $"helios-{Guid.NewGuid():N}.wav");
        try {
            float[] samples = [0, 0.25f, -0.5f, 1e-6f];
            HeliosCache.Write(path, samples, TestContext.Current.CancellationToken);
            Assert.Equal(samples, HeliosCache.Read(path, 4));
            Assert.Null(HeliosCache.Read(path, 7));
            File.WriteAllText(path, "bad");
            Assert.Null(HeliosCache.Read(path, 4));
        } finally {
            File.Delete(path);
        }
    }

    [Fact]
    public void ChunkedSeparatorCoversOddLengthWithoutRepeatingTransients() {
        var waveform = Enumerable.Range(0, 159391).Select(i => (float)Math.Sin(i * 0.17)).ToArray();
        int runs = 0;
        var split = HeliosSeparation.Split(waveform, block => {
            runs++;
            Assert.InRange(block.Length, 1, (128 + 64) * 512);
            return block;
        }, 128 * 512, TestContext.Current.CancellationToken);
        Assert.Equal(3, runs);
        Assert.Equal(waveform.Length, split.Length);
        Assert.True(waveform.Zip(split).Max(x => Math.Abs(x.First - x.Second)) < 1e-6);
    }

    [Theory]
    [InlineData(385)]
    [InlineData(1307)]
    public void LongPhraseWindowsPreserveAllFramePositions(int frames) {
        var mel = Enumerable.Range(0, frames).Select(i => new[] { (float)i / frames }).ToArray();
        var f0 = Enumerable.Repeat(200.0, frames).ToArray();
        int runs = 0;
        var audio = VocoderBlocks(mel, f0, (input, pitch) => {
            runs++;
            Assert.Equal(input.Length, pitch.Length);
            Assert.True(input.Length <= 384 + 24);
            return input.SelectMany(x => Enumerable.Repeat(x[0], OutputHop)).ToArray();
        }, 384, TestContext.Current.CancellationToken);
        Assert.True(runs > 1);
        Assert.Equal(frames * OutputHop, audio.Length);
        for (int i = 0; i < frames; i++) {
            Assert.Equal(mel[i][0], audio[i * OutputHop], 6);
            Assert.Equal(mel[i][0], audio[(i + 1) * OutputHop - 1], 6);
        }
    }
}
