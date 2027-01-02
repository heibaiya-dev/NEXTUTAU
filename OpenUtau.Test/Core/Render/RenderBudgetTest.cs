using System;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core.Render {
    public class RenderBudgetTest {
        [Fact]
        public void ExternalWorkersCanOutgrowCoresButBackOffUnderPressure() {
            var budget = new RenderBudget();
            budget.Adjust(true, 0, -1, 128L << 30);
            for (int i = 0; i < 4; ++i) budget.Adjust(false, budget.External, 0.54, 128L << 30);
            int peak = budget.External;
            Assert.True(peak > Environment.ProcessorCount);
            Assert.True(budget.BuiltIn <= Math.Max(1, Environment.ProcessorCount - 1));
            budget.Adjust(false, peak, 0.99, 128L << 30);
            Assert.True(budget.External < peak);
            budget.Adjust(false, peak, 0.25, -1);
            Assert.Equal(1, budget.External);
            Assert.Equal(1, budget.BuiltIn);
            budget.Adjust(false, 1, 0.25, 1024L << 20);
            Assert.True(budget.External > 1);
        }

        [Fact]
        public void MixedJobsShareLoadAndMemoryWithoutCountingExternalWorkAsBuiltIn() {
            var budget = new RenderBudget(cores: 8);
            budget.Adjust(true, 0, -1, 128L << 30);
            int compute = budget.BuiltIn;
            Assert.False(budget.CanStart(0, compute, external: false));
            Assert.False(budget.CanStart(compute, 0, external: true));
            for (int i = 0; i < 3; ++i) budget.Adjust(false, budget.External, 0.5, 128L << 30);
            Assert.True(budget.CanStart(0, compute, external: false));
            Assert.False(budget.CanStart(compute, 0, external: false));
            budget.Adjust(false, 0, 0.85, 128L << 20);
            Assert.True(budget.CanStart(0, 1, external: false));
            Assert.True(budget.CanStart(1, 0, external: true));
            Assert.False(budget.CanStart(1, 1, external: false));
            Assert.False(budget.CanStart(2, 0, external: true));
            budget.Adjust(false, 0, 0.85, -1);
            Assert.True(budget.CanStart(0, 0, external: true));
            Assert.False(budget.CanStart(1, 0, external: true));
            Assert.False(budget.CanStart(0, 1, external: false));
        }

        [Fact]
        public void UnknownMemoryStopsExpansion() {
            var budget = new RenderBudget(cores: 8);
            budget.Adjust(true, 0, -1, 128L << 30);
            budget.Adjust(false, 7, 0.35, 128L << 30);
            Assert.True(budget.External > 7);
            budget.Adjust(false, budget.External, 0.35, long.MaxValue);
            Assert.Equal(7, budget.External);
        }

        [Theory]
        [InlineData(10, 30000, false)]
        [InlineData(11, 30000, false)]
        [InlineData(10, 90000, false)]
        [InlineData(11, 90000, true)]
        [InlineData(10, 300000, true)]
        [InlineData(20, 300000, true)]
        [InlineData(11, 3600000, true)]
        public void LargeColdPhrasesShareOneSlotBeforeAllocatingSpectra(int version, int ms, bool shared) {
            var renderer = new OpenUtau.Classic.WorldlineRenderer(version);
            Assert.Equal(shared, renderer.NeedsLargePhraseSlot(ms));
        }

        [Fact]
        public void PreferHardwareVendorIdOverDescription() {
            Assert.True(Onnx.IsNvidiaDevice(0x10DE, null));
            Assert.True(Onnx.IsNvidiaDevice(0, "NVIDIA Corporation"));
            Assert.False(Onnx.IsNvidiaDevice(0x1002, "NVIDIA"));
            Assert.False(Onnx.IsNvidiaDevice(0x8086, "Intel"));
            Assert.False(Onnx.IsNvidiaDevice(0, null));
        }

        [Fact]
        public void SharedQueueDrainsCancelledAndFailedBatchesAndCanRestart() {
            using var source = new CancellationTokenSource();
            int running = 0;
            Assert.ThrowsAny<OperationCanceledException>(() => RenderWork.For(128, source.Token, i => {
                Interlocked.Increment(ref running);
                source.Cancel();
                Interlocked.Decrement(ref running);
            }, isExternal: static _ => true));
            Assert.Equal(0, Volatile.Read(ref running));
            Assert.Throws<InvalidOperationException>(() => RenderWork.For(12, CancellationToken.None,
                i => throw new InvalidOperationException("test"), isExternal: static _ => true));
            int[] counts = new int[127];
            RenderWork.For(counts.Length, CancellationToken.None, i => Interlocked.Increment(ref counts[i]),
                isExternal: static i => (i & 1) != 0);
            Assert.All(counts, n => Assert.Equal(1, n));
        }

        [Fact]
        public void ContinuousStepsRoundTripAndLegacyStrideStaysValid() {
            var prefs = new Preferences.SerializablePreferences {
                DiffSingerSteps = 2500, DiffSingerStepsVariance = 2000, DiffSingerStepsPitch = 1500,
            };
            var restored = JsonConvert.DeserializeObject<Preferences.SerializablePreferences>(JsonConvert.SerializeObject(prefs))!;
            Assert.Equal((2500, 2000, 1500), (restored.DiffSingerSteps, restored.DiffSingerStepsVariance, restored.DiffSingerStepsPitch));
            Assert.Equal(2500, DiffSingerUtils.ClampSteps(int.MaxValue));
            Assert.Equal(1, DiffSingerUtils.ClampSteps(0));
            Assert.Equal(1, DiffSingerUtils.LegacySpeedup(2500));
            Assert.Equal(50, DiffSingerUtils.LegacySpeedup(20));
            Assert.All(Enumerable.Range(0, 2501), n => Assert.Equal(0, 1000 % DiffSingerUtils.LegacySpeedup(n)));
        }
    }
}
