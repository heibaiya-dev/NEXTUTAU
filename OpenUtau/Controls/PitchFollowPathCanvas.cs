using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    /// <summary>
    /// Draws the planned pitch-follow camera-center trajectory over the piano roll.
    /// </summary>
    class PitchFollowPathCanvas : Control {
        public static readonly StyledProperty<bool> ShowPathProperty =
            AvaloniaProperty.Register<PitchFollowPathCanvas, bool>(nameof(ShowPath));
        public static readonly DirectProperty<PitchFollowPathCanvas, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<PitchFollowPathCanvas, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<PitchFollowPathCanvas, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<PitchFollowPathCanvas, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<PitchFollowPathCanvas, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<PitchFollowPathCanvas, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<PitchFollowPathCanvas, double> TrackOffsetProperty =
            AvaloniaProperty.RegisterDirect<PitchFollowPathCanvas, double>(
                nameof(TrackOffset),
                o => o.TrackOffset,
                (o, v) => o.TrackOffset = v);
        public static readonly DirectProperty<PitchFollowPathCanvas, double> ViewportTracksProperty =
            AvaloniaProperty.RegisterDirect<PitchFollowPathCanvas, double>(
                nameof(ViewportTracks),
                o => o.ViewportTracks,
                (o, v) => o.ViewportTracks = v);
        public static readonly DirectProperty<PitchFollowPathCanvas, NotesViewModel?> NotesViewModelProperty =
            AvaloniaProperty.RegisterDirect<PitchFollowPathCanvas, NotesViewModel?>(
                nameof(NotesViewModel),
                o => o.NotesViewModel,
                (o, v) => o.NotesViewModel = v);

        public bool ShowPath {
            get => GetValue(ShowPathProperty);
            set => SetValue(ShowPathProperty, value);
        }
        public double TickWidth {
            get => tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TickOffset {
            get => tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref tickOffset, value);
        }
        public double TrackHeight {
            get => trackHeight;
            private set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public double TrackOffset {
            get => trackOffset;
            private set => SetAndRaise(TrackOffsetProperty, ref trackOffset, value);
        }
        public double ViewportTracks {
            get => viewportTracks;
            private set => SetAndRaise(ViewportTracksProperty, ref viewportTracks, value);
        }
        public NotesViewModel? NotesViewModel {
            get => notesViewModel;
            set => SetAndRaise(NotesViewModelProperty, ref notesViewModel, value);
        }

        double tickWidth;
        double tickOffset;
        double trackHeight;
        double trackOffset;
        double viewportTracks;
        NotesViewModel? notesViewModel;
        IDisposable? previewSubscription;
        IDisposable? playPosSubscription;
        IDisposable? settingsSubscription;

        public PitchFollowPathCanvas() {
            ClipToBounds = true;
            IsHitTestVisible = false;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            previewSubscription = MessageBus.Current.Listen<PitchFollowPathPreviewChangedEvent>()
                .Subscribe(_ => {
                    if (ShowPath) CoalescedInvalidate.Request(this);
                });
            playPosSubscription = MessageBus.Current.Listen<SetPlayPosTickNotification>()
                .Subscribe(_ => {
                    if (ShowPath && notesViewModel?.PitchFollowPathIsBuilt == true) {
                        CoalescedInvalidate.Request(this);
                    }
                });
            settingsSubscription = MessageBus.Current.Listen<PlaybackPitchFollowSettingsChangedEvent>()
                .Subscribe(_ => {
                    if (ShowPath) {
                        CoalescedInvalidate.Request(this);
                    }
                });
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnDetachedFromVisualTree(e);
            previewSubscription?.Dispose();
            previewSubscription = null;
            playPosSubscription?.Dispose();
            playPosSubscription = null;
            settingsSubscription?.Dispose();
            settingsSubscription = null;
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ShowPathProperty || (ShowPath && (
                change.Property == NotesViewModelProperty ||
                change.Property == ViewportTracksProperty ||
                change.Property == TickOffsetProperty ||
                change.Property == TrackOffsetProperty ||
                change.Property == TickWidthProperty ||
                change.Property == TrackHeightProperty ||
                change.Property == BoundsProperty))) {
                CoalescedInvalidate.Request(this);
            }
        }

        // Samples are tick-ordered. Keep both endpoints of segments crossing the viewport.
        internal static (int start, int end) VisibleSamples(
                IReadOnlyList<PitchFollowPathSamplePoint> samples, double left, double right) {
            if (samples.Count < 2 || samples[^1].Tick < left || samples[0].Tick > right) {
                return (0, 0);
            }
            int LowerBound(double tick) {
                int lo = 0, hi = samples.Count;
                while (lo < hi) {
                    int mid = lo + ((hi - lo) >> 1);
                    if (samples[mid].Tick < tick) lo = mid + 1;
                    else hi = mid;
                }
                return lo;
            }
            return (Math.Max(0, LowerBound(left) - 1), Math.Min(samples.Count, LowerBound(right) + 1));
        }

        public override void Render(DrawingContext context) {
            if (!ShowPath || notesViewModel == null || !notesViewModel.PitchFollowPathIsBuilt) {
                return;
            }

            var samples = notesViewModel.PitchFollowPathSamples;
            if (samples.Count < 2 || TickWidth <= 0 || TrackHeight <= 0) {
                return;
            }

            double verticalAnchor = ViewportTracks * Preferences.Default.PlaybackPitchFollowVerticalPosition;
            double width = Bounds.Width;
            var (start, end) = VisibleSamples(samples, TickOffset - 8 / TickWidth, TickOffset + (width + 8) / TickWidth);
            if (end - start >= 2) {
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open()) {
                    ctx.BeginFigure(ToCanvasPoint(samples[start], verticalAnchor), false);
                    for (int i = start + 1; i < end; i++) {
                        ctx.LineTo(ToCanvasPoint(samples[i], verticalAnchor));
                    }
                }
                context.DrawGeometry(null, ThemeManager.AccentPen2Thickness2, geometry);
            }

            if (notesViewModel.Part != null) {
                int localTick = DocManager.Inst.playPosTick - notesViewModel.Part.position;
                double x = (localTick - TickOffset) * TickWidth;
                if (x >= -8 && x <= width + 8) {
                    bool playing = PlaybackManager.Inst.PlayingMaster || PlaybackManager.Inst.StartingToPlay;
                    double pathOffset = notesViewModel.GetPitchFollowCameraOffset(localTick, playing);
                    var playPoint = new Point(x, (pathOffset + verticalAnchor - TrackOffset) * TrackHeight);
                    var markerPen = ThemeManager.AccentPen2;
                    context.DrawEllipse(ThemeManager.AccentBrush2Semi, markerPen, playPoint, 5, 5);
                    context.DrawLine(markerPen, new Point(x, 0), new Point(x, Bounds.Height));
                }
            }
        }

        Point ToCanvasPoint(PitchFollowPathSamplePoint sample, double verticalAnchor) => new Point(
            (sample.Tick - TickOffset) * TickWidth,
            (sample.TrackOffset + verticalAnchor - TrackOffset) * TrackHeight);
    }
}
