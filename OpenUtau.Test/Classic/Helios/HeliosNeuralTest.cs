using System;
using System.Linq;
using Xunit;

namespace OpenUtau.Classic.Helios;

public class HeliosNeuralTest {
    static (float[][] mel, double[] pitch, int[] owner, double[] voiced, HeliosControls[] controls) Fixture() {
        int n = 47;
        var src = HeliosAnalysisTest.Vowel();
        var mel = Enumerable.Range(0,n).Select(i => (float[])src.LogMel[16+i].Clone()).ToArray();
        var owners = Enumerable.Range(0,n).Select(i => i < 12 ? 0 : (i < 32 ? 1 : 2)).ToArray();
        var f0 = owners.Select(i => 220.0 + i * 24).ToArray();
        var c = f0.Select(f => new HeliosControls(6900 + 1200 * Math.Log2(f / 440),
            Natural: 100, Legato: 100, Prediction: 100)).ToArray();
        return (mel, f0, owners, Enumerable.Repeat(1.0,n).ToArray(), c);
    }

    [Fact]
    public void UsesActualEmbeddedModelBatchedAndOnlyTouchesJoinWindows() {
        var (mel, pitch, owner, voice, controls) = Fixture();
        var before = mel.Select(y => (float[])y.Clone()).ToArray();
        var hz = (double[])pitch.Clone();
        int count = HeliosNeural.Refine(mel, pitch, owner, voice, controls, new bool[mel.Length]);
        Assert.Equal(2, count);
        Assert.Contains(pitch.Zip(hz), pair => Math.Abs(pair.First - pair.Second) > 0.00001);
        for (int i = 0; i < mel.Length; i++) {
            if (i is >= 8 and < 16 or >= 28 and < 36) {
                Assert.Contains(mel[i].Zip(before[i]), p => Math.Abs(p.First - p.Second) > 1e-6);
                Assert.InRange(Math.Abs(1200 * Math.Log2(pitch[i] / hz[i])), 0, 25.0001);
                Assert.InRange(mel[i].Zip(before[i]).Max(p => Math.Abs(p.First - p.Second)), 0, 0.451);
            } else {
                Assert.Equal(hz[i], pitch[i]);
                Assert.Equal(before[i], mel[i]);
            }
        }
    }

    [Theory]
    [InlineData("muted")]
    [InlineData("unvoiced")]
    [InlineData("legato")]
    [InlineData("leap")]
    public void DoesNotBridgeRestsConsonantsOrDisabledJoins(string mode) {
        var (mel, pitch, owner, voice, controls) = Fixture();
        var original = mel.Select(y => (float[])y.Clone()).ToArray();
        for (int i = 12; i < 32; i++) {
            if (mode == "unvoiced") voice[i] = 0;
            if (mode == "leap") controls[i] = controls[i] with { Pitch = 8000 };
        }
        if (mode == "muted") controls = controls.Select(c => c with { Prediction = 0 }).ToArray();
        if (mode == "legato") controls = controls.Select(c => c with { Legato = 0 }).ToArray();
        Assert.Equal(0, HeliosNeural.Refine(mel, pitch, owner, voice, controls, new bool[mel.Length]));
        Assert.Equal(original, mel);
    }

    [Fact]
    public void LockedPitchIsBitExactEvenUnderStrongPrediction() {
        var (mel, pitch, owner, voice, controls) = Fixture();
        var hz = (double[])pitch.Clone();
        Assert.Equal(2, HeliosNeural.Refine(mel, pitch, owner, voice, controls,
            Enumerable.Repeat(true, pitch.Length).ToArray()));
        Assert.Equal(hz, pitch);
    }
}
