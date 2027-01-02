using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Updates;
using Xunit;

namespace OpenUtau.UiTest {
    public class ScreenMarkTest {
        [Fact]
        public void ReducedContrastPreservesThePixelLayer() {
            const string id = "00112233445566778899AABBCCDDEEFF";
            var pixels = ScreenMarkCodec.Encode(id);
            var payload = Convert.FromHexString(id);
            var hash = ScreenMarkCodec.TargetHash(payload);
            var message = payload.Concat(hash.Take(ScreenMarkCodec.CheckBytes)).ToArray();
            const int stride = ScreenMarkCodec.TileSize * 4;
            int Chroma(int i) => pixels[i] - pixels[i + 1];
            for (int i = 0; i < ScreenMarkCodec.Layout.Length; i++) {
                var cell = ScreenMarkCodec.Layout[i];
                bool set = cell.Bit == ScreenMarkCodec.Pilot || (message[cell.Bit / 8] & (1 << (cell.Bit % 8))) != 0;
                int p = i / ScreenMarkCodec.Side * 2 * stride + i % ScreenMarkCodec.Side * 8;
                int diagonal = Chroma(p) + Chroma(p + stride + 4) - Chroma(p + 4) - Chroma(p + stride);
                Assert.Equal(set ? cell.Polarity : -cell.Polarity, Math.Sign(diagonal));
            }
        }

        [Theory]
        [InlineData(24, false)]
        [InlineData(248, false)]
        [InlineData(24, true)]
        [InlineData(248, true)]
        public void FlatWindowHasNoVisibleBlocks(byte gray, bool floating) => HeadlessUi.Run(() => {
            const int side = ScreenMarkCodec.TileSize;
            var window = new Window {
                Width = side * 2, Height = side * 2,
                Background = new SolidColorBrush(Color.FromRgb(gray, gray, gray)),
                TransparencyLevelHint = floating ? [WindowTransparencyLevel.Transparent] : [WindowTransparencyLevel.None],
            };
            try {
                window.Show();
                HeadlessUi.Flush();
                var mark = Assert.Single(window.GetVisualDescendants().OfType<ScreenMark>());
                Assert.False(mark.IsHitTestVisible);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                using var buffer = frame.Lock();
                // Compare 2x2 averages across a whole tile, away from the window decorations.
                const int start = side / 2;
                int min = int.MaxValue, max = 0, peak = 0;
                int Channel(int offset) {
                    int value = Marshal.ReadByte(buffer.Address, offset);
                    peak = Math.Max(peak, Math.Abs(value - gray));
                    return value;
                }
                int Luma(int p) => 29 * Channel(p) + 150 * Channel(p + 1) + 77 * Channel(p + 2);
                for (int y = start; y < start + side; y += 2) {
                    for (int x = start; x < start + side; x += 2) {
                        int p = y * buffer.RowBytes + x * 4;
                        int sum = Luma(p) + Luma(p + 4) + Luma(p + buffer.RowBytes) + Luma(p + buffer.RowBytes + 4);
                        min = Math.Min(min, sum);
                        max = Math.Max(max, sum);
                    }
                }
                Assert.True(max > min, "The luminance layer is missing");
                Assert.True((max - min) / (4.0 * 256) <= 0.5, "Block contrast exceeds half a level");
                Assert.InRange(peak, 1, 2);
            } finally {
                window.Close();
            }
        });
    }
}
