using System;
using System.Collections.Generic;
using Xunit;

namespace OpenUtau.Core.SignalChain {
    public class ExportAdapterTest {
        class ConstantSource : ISignalSource {
            readonly int length;

            public ConstantSource(int length) {
                this.length = length;
            }

            public bool IsReady(int position, int count) => true;

            public int Mix(int position, float[] buffer, int index, int count) {
                int n = System.Math.Clamp(length - position, 0, count);
                for (int i = 0; i < n; ++i) {
                    buffer[index + i] += 1f;
                }
                return position + n;
            }
        }

        static List<float> ReadAll(ExportAdapter adapter) {
            var result = new List<float>();
            var buffer = new float[1024];
            int n;
            while ((n = adapter.Read(buffer, 0, buffer.Length)) > 0) {
                result.AddRange(new ArraySegment<float>(buffer, 0, n));
            }
            return result;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReusedDeviceBufferClearsEveryFloatWithoutTouchingNeighbors(bool playback) {
            NAudio.Wave.ISampleProvider adapter = playback
                ? new MasterAdapter(new ConstantSource(8192))
                : new ExportAdapter(new ConstantSource(8192));
            var device = new NAudio.Wave.SampleProviders.SampleToWaveProvider(adapter);
            const int offset = 16, size = 4096;
            var bytes = new byte[size + 2 * offset];
            Array.Fill(bytes, (byte)0x55);
            for (int block = 0; block < 3; block++) {
                Assert.Equal(size, device.Read(bytes, offset, size));
                Assert.All(bytes[..offset], value => Assert.Equal((byte)0x55, value));
                Assert.All(bytes[(offset + size)..], value => Assert.Equal((byte)0x55, value));
                // 第一块有淡入，之后的稳态必须等于当前块，不能混入上一次的输出。
                for (int i = block == 0 ? 440 : 0; i < size / sizeof(float); i++)
                    Assert.Equal(1f, BitConverter.ToSingle(bytes, offset + i * sizeof(float)));
            }
        }

        [Fact]
        public void FullExportIsUntouched() {
            var samples = ReadAll(new ExportAdapter(new ConstantSource(4000)));

            Assert.Equal(4000, samples.Count);
            Assert.All(samples, sample => Assert.Equal(1f, sample));
        }

        [Fact]
        public void RangeExportReturnsOnlyTheRange() {
            var samples = ReadAll(new ExportAdapter(new ConstantSource(200000), 100, 300));

            Assert.Equal(17640, samples.Count);
        }

        [Fact]
        public void RangeExportFadesBothEdgesAndKeepsTheMiddle() {
            var samples = ReadAll(new ExportAdapter(new ConstantSource(200000), 100, 300));

            Assert.Equal(0f, samples[0]);
            Assert.Equal(0f, samples[samples.Count - 1]);
            Assert.Equal(1f, samples[samples.Count / 2]);
            Assert.True(samples[200] > 0f && samples[200] < 1f);
        }

        [Fact]
        public void RangeBeyondTheSourceIsPaddedWithSilence() {
            var samples = ReadAll(new ExportAdapter(new ConstantSource(1000), 100, 300));

            Assert.Equal(17640, samples.Count);
            Assert.All(samples, sample => Assert.Equal(0f, sample));
        }

        [Fact]
        public void RangeStartsAtTheRequestedPosition() {
            var source = new PositionRecorder();

            ReadAll(new ExportAdapter(source, 100, 110));

            Assert.Equal(8820, source.FirstPosition);
        }

        class PositionRecorder : ISignalSource {
            public int FirstPosition = -1;

            public bool IsReady(int position, int count) => true;

            public int Mix(int position, float[] buffer, int index, int count) {
                if (FirstPosition < 0) {
                    FirstPosition = position;
                }
                return position + count;
            }
        }
    }
}
