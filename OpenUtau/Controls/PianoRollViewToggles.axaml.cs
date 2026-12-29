using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace OpenUtau.App.Controls {
    public partial class PianoRollViewToggles : UserControl {
        bool syncingScroll;

        public PianoRollViewToggles() {
            InitializeComponent();
            MainTogglesScroll.ScrollChanged += (_, _) => {
                SyncScrollBarFromViewer();
                PositionLiveSettings();
            };
            LiveAnchor.SizeChanged += (_, _) => PositionLiveSettings();
            MainToggles.LiveToggle.SizeChanged += (_, _) => PositionLiveSettings();
            MainTogglesScroll.SizeChanged += (_, _) => SyncScrollBarFromViewer();
            MainTogglesVScroll.Scroll += OnScrollBarScroll;
            Loaded += OnLoaded;
        }

        void PositionLiveSettings() {
            var toggle = MainToggles.LiveToggle;
            if (toggle.TranslatePoint(new Point(toggle.Bounds.Width, 0), LiveAnchor) is not { } point) return;
            Canvas.SetLeft(SideLiveSettings, point.X);
            Canvas.SetTop(SideLiveSettings, point.Y);
            SideLiveSettings.IsVisible = point.Y >= 0 && point.Y + toggle.Bounds.Height <= LiveAnchor.Bounds.Height;
        }

        void OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e) {
            PositionLiveSettings();
            if (MainTogglesScroll == null || MainTogglesVScroll == null) {
                return;
            }
            // Content size can settle after first layout (DiffSinger toggles, etc.).
            Dispatcher.UIThread.Post(SyncScrollBarFromViewer, DispatcherPriority.Loaded);
            Dispatcher.UIThread.Post(SyncScrollBarFromViewer, DispatcherPriority.Background);
        }

        void OnScrollBarScroll(object? sender, ScrollEventArgs e) {
            if (syncingScroll || MainTogglesScroll == null || MainTogglesVScroll == null) {
                return;
            }
            syncingScroll = true;
            try {
                MainTogglesScroll.Offset = new Vector(MainTogglesScroll.Offset.X, MainTogglesVScroll.Value);
            } finally {
                syncingScroll = false;
            }
        }

        void SyncScrollBarFromViewer() {
            if (syncingScroll || MainTogglesScroll == null || MainTogglesVScroll == null) {
                return;
            }
            syncingScroll = true;
            try {
                double viewport = MainTogglesScroll.Viewport.Height;
                double extent = MainTogglesScroll.Extent.Height;
                double max = Math.Max(0, extent - viewport);
                MainTogglesVScroll.Maximum = max;
                MainTogglesVScroll.ViewportSize = Math.Max(1, viewport);
                MainTogglesVScroll.LargeChange = Math.Max(1, viewport);
                MainTogglesVScroll.SmallChange = 32;
                double value = Math.Clamp(MainTogglesScroll.Offset.Y, 0, max);
                if (Math.Abs(MainTogglesVScroll.Value - value) > 0.01) {
                    MainTogglesVScroll.Value = value;
                }
                MainTogglesVScroll.IsVisible = max > 0.5;
            } finally {
                syncingScroll = false;
            }
        }
    }
}
