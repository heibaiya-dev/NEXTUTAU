using System.Collections.Generic;
using Avalonia;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using Xunit;

namespace OpenUtau.UiTest {
    public class TrackBoundsTest {
        [Fact]
        public void SizeAndZoomKeepScrollStepsAndCursorInSync() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            using var tracks = new TracksViewModel();
            Assert.Equal(0, tracks.ViewportTicks);
            Assert.Equal(0, tracks.ViewportTracks);
            Assert.True(tracks.SnapUnit > 0);

            var changed = new List<string?>();
            tracks.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            tracks.Bounds = new Rect(0, 0, 640, 336);
            Assert.Equal(640 / tracks.TickWidth, tracks.ViewportTicks);
            Assert.Equal(336 / tracks.TrackHeight, tracks.ViewportTracks);
            Assert.Equal(tracks.ViewportTicks / 8, tracks.SmallChangeX);
            Assert.Equal(tracks.ViewportTracks / 8, tracks.SmallChangeY);
            foreach (var name in new[] { nameof(tracks.ViewportTicks), nameof(tracks.ViewportTracks),
                    nameof(tracks.SmallChangeX), nameof(tracks.SmallChangeY),
                    nameof(tracks.HScrollBarMax), nameof(tracks.VScrollBarMax) }) {
                Assert.Single(changed, n => n == name);
            }

            changed.Clear();
            tracks.TickOffset = 480;
            double center = tracks.TickOffset + tracks.ViewportTicks / 2;
            tracks.OnXZoomed(new Point(0.5, 0), 0.5);
            Assert.Equal(center, tracks.TickOffset + tracks.ViewportTicks / 2, 8);
            Assert.Equal((DocManager.Inst.playPosTick - tracks.TickOffset) * tracks.TickWidth, tracks.PlayPosX, 8);
            Assert.Equal(640 / tracks.TickWidth / 8, tracks.SmallChangeX);
            Assert.Contains(nameof(tracks.SmallChangeX), changed);
            Assert.DoesNotContain(nameof(tracks.SmallChangeY), changed);

            changed.Clear();
            tracks.SetTrackHeight(126);
            Assert.Equal(336 / tracks.TrackHeight / 8, tracks.SmallChangeY);
            Assert.Contains(nameof(tracks.SmallChangeY), changed);
            Assert.DoesNotContain(nameof(tracks.SmallChangeX), changed);
        });

        [Fact]
        public void GrowingViewportClampsBothOffsetsToTheNewBounds() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            using var tracks = new TracksViewModel { Bounds = new Rect(0, 0, 240, 84) };
            tracks.TickOffset = tracks.HScrollBarMax;
            tracks.TrackOffset = tracks.VScrollBarMax;
            tracks.Bounds = new Rect(0, 0, 960, 500);
            Assert.Equal(tracks.HScrollBarMax, tracks.TickOffset, 8);
            Assert.Equal(tracks.VScrollBarMax, tracks.TrackOffset, 8);
            tracks.TickWidth = 0;
            tracks.TrackHeight = 0;
            Assert.Equal(0, tracks.SmallChangeX);
            Assert.Equal(0, tracks.SmallChangeY);
        });
    }
}
