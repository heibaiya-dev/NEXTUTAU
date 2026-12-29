using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using DynamicData.Binding;
using OpenUtau.App;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    class TickBackground : TemplatedControl {
        private static readonly IDashStyle DashStyle = new ImmutableDashStyle(new double[] { 2, 4 }, 0);

        public static readonly DirectProperty<TickBackground, int> ResolutionProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, int>(
                nameof(Resolution),
                o => o.Resolution,
                (o, v) => o.Resolution = v);
        public static readonly DirectProperty<TickBackground, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<TickBackground, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<TickBackground, int> TickOriginProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, int>(
                nameof(TickOrigin),
                o => o.TickOrigin,
                (o, v) => o.TickOrigin = v);
        public static readonly DirectProperty<TickBackground, int> SnapDivProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, int>(
                nameof(SnapDiv),
                o => o.SnapDiv,
                (o, v) => o.SnapDiv = v);
        public static readonly DirectProperty<TickBackground, ObservableCollection<int>?> SnapTicksProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, ObservableCollection<int>?>(
                nameof(SnapTicks),
                o => o.SnapTicks,
                (o, v) => o.SnapTicks = v);
        public static readonly DirectProperty<TickBackground, bool> ShowBarProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, bool>(
                nameof(ShowBar),
                o => o.ShowBar,
                (o, v) => o.ShowBar = v);
        public int Resolution {
            get => _resolution;
            private set => SetAndRaise(ResolutionProperty, ref _resolution, value);
        }
        // Tick width in pixel.
        public double TickWidth {
            get => _tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref _tickWidth, value);
        }
        public double TickOffset {
            get => _tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref _tickOffset, value);
        }
        public int TickOrigin {
            get => _tickOrigin;
            private set => SetAndRaise(TickOriginProperty, ref _tickOrigin, value);
        }
        public int SnapDiv {
            get => _snapDiv;
            set => SetAndRaise(SnapDivProperty, ref _snapDiv, value);
        }
        public ObservableCollection<int>? SnapTicks {
            get => _snapTicks;
            set => SetAndRaise(SnapTicksProperty, ref _snapTicks, value);
        }
        public bool ShowBar {
            get => _showBar;
            set => SetAndRaise(ShowBarProperty, ref _showBar, value);
        }
        private int _resolution = 480;
        private double _tickWidth;
        private double _tickOffset;
        private int _tickOrigin;
        private int _snapDiv;
        private ObservableCollection<int>? _snapTicks;
        private bool _showBar = true;
        private readonly List<int> _snapScratch = new();

        private Pen penBar = null!;
        private Pen penBeatUnit = null!;
        private Pen penDanshed = null!;

        private readonly CompositeDisposable subscriptions = new();

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            RebuildPens();
            subscriptions.Add(MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => {
                    RebuildPens();
                    CoalescedInvalidate.Request(this);
                }));
            subscriptions.Add(MessageBus.Current.Listen<TickGridLinesStyleChangedEvent>()
                .Subscribe(_ => {
                    RebuildPens();
                    CoalescedInvalidate.Request(this);
                }));
            subscriptions.Add(MessageBus.Current.Listen<TimeAxisChangedEvent>()
                .Subscribe(_ => CoalescedInvalidate.Request(this)));
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            subscriptions.Clear();
            base.OnDetachedFromVisualTree(e);
        }

        void RebuildPens() {
            penBar = new Pen(Foreground, 1);
            var tickLow = Background ?? Brushes.Transparent;
            penBeatUnit = new Pen(tickLow, 1);
            bool solidSubLines = Preferences.Default.SolidTickGridLines;
            IBrush dashedTickBrush = tickLow;
            if (solidSubLines) {
                dashedTickBrush = HalveEffectiveOpacity(tickLow);
            }
            penDanshed = new Pen(dashedTickBrush, 1);
            if (!solidSubLines) {
                penDanshed.DashStyle = DashStyle;
            }
        }

        /// <summary>
        /// Solid grid reads heavier than dashed; halve effective alpha vs the same brush.
        /// </summary>
        static IBrush HalveEffectiveOpacity(IBrush brush) {
            if (brush is not SolidColorBrush scb) {
                return brush;
            }
            var c = scb.Color;
            double effective = (c.A / 255.0) * scb.Opacity * 0.5;
            byte newA = (byte)Math.Clamp((int)Math.Round(effective * 255.0), 0, 255);
            return new SolidColorBrush(Color.FromArgb(newA, c.R, c.G, c.B));
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ForegroundProperty ||
                change.Property == BackgroundProperty) {
                RebuildPens();
            }
            if (change.Property == ResolutionProperty ||
                change.Property == TickOriginProperty ||
                change.Property == TickWidthProperty ||
                change.Property == TickOffsetProperty ||
                change.Property == SnapDivProperty ||
                change.Property == ShowBarProperty) {
                CoalescedInvalidate.Request(this);
            }
        }

        public override void Render(DrawingContext context) {
            double tickWidth = TickWidth;
            if (!(tickWidth > 0) || SnapDiv <= 0) return;
            bool showBar = ShowBar;
            double subLineY = showBar ? 24 : 0;
            double bottom = Bounds.Height + 0.5;
            double width = Bounds.Width;
            var project = Core.DocManager.Inst.Project;
            var axis = project.timeAxis;
            int snapUnit = project.resolution * 4 / SnapDiv;
            if (snapUnit <= 0) return;
            while (snapUnit * tickWidth < ViewConstants.MinTicklineWidth && snapUnit <= int.MaxValue / 2) {
                snapUnit *= 2; // Avoid drawing too dense.
            }
            double leftTick = TickOffset + TickOrigin;
            double rightTick = leftTick + width / tickWidth;
            double pixelOffset = leftTick * tickWidth;
            var ticks = SnapTicks == null ? null : _snapScratch;
            ticks?.Clear();

            // From the bar at the left of the view: the piano roll can show the track before the open part.
            axis.TickPosToBarBeat(Math.Max(0, (int)Math.Floor(leftTick)), out int bar, out _, out _);
            int barTick = axis.BarBeatToTickPos(bar, 0);
            const double labelMargin = 256; // Keep labels starting offscreen but extending into view.
            while (barTick <= rightTick) {
                ticks?.Add(barTick);
                double x = Math.Round(barTick * tickWidth - pixelOffset) + 0.5;
                if (showBar && x >= -labelMargin) {
                    var textLayout = TextLayoutCache.Get((bar + 1).ToString(), ThemeManager.BarNumberBrush, 10);
                    using (var state = context.PushTransform(Matrix.CreateTranslation(x + 3, 10))) {
                        textLayout.Draw(context, new Point());
                    }
                }
                if (x >= -1) {
                    context.DrawLine(penBar, new Point(x, -0.5), new Point(x, bottom));
                }
                // Only a whole number of subdivisions fits. Read beat length from the
                // same axis segment, without allocating a time signature per bar.
                int nextBarTick = axis.BarBeatToTickPos(bar + 1, 0);
                if (nextBarTick <= barTick) return;
                int ticksPerBar = nextBarTick - barTick;
                if (ticksPerBar > snapUnit && ticksPerBar % snapUnit == 0 && nextBarTick > leftTick) {
                    int ticksPerBeat = axis.BarBeatToTickPos(bar, 1) - barTick;
                    for (int tick = barTick + snapUnit; tick < nextBarTick; tick += snapUnit) {
                        // Snapping needs the complete boundary bars, drawing does not.
                        ticks?.Add(tick);
                        x = Math.Round(tick * tickWidth - pixelOffset) + 0.5;
                        if (x < -1 || x > width + 1) continue;
                        var pen = (tick - barTick) % ticksPerBeat != 0 ? penDanshed : penBeatUnit;
                        context.DrawLine(pen, new Point(x, subLineY), new Point(x, bottom));
                    }
                }
                barTick = nextBarTick;
                bar++;
            }
            if (ticks != null) {
                ticks.Add(barTick);
                ReplaceSnapTicks(ticks);
            }

            if (showBar) {
                double labelStart = leftTick - labelMargin / tickWidth;
                double labelEnd = rightTick + 1 / tickWidth;
                int firstTempo = FirstMarker(project.tempos, labelStart, static t => t.position);
                for (int i = firstTempo; i < project.tempos.Count; i++) {
                    var tempo = project.tempos[i];
                    if (tempo.position > labelEnd) break;
                    double x = Math.Round(tempo.position * tickWidth - pixelOffset) + 0.5;
                    context.DrawLine(penDanshed, new Point(x, 0), new Point(x, 24));
                    var textLayout = TextLayoutCache.Get(tempo.bpm.ToString("#0.00"), ThemeManager.BarNumberBrush, 10);
                    using (var state = context.PushTransform(Matrix.CreateTranslation(x + 3, 0))) {
                        textLayout.Draw(context, new Point());
                    }
                }

                axis.TickPosToBarBeat(Math.Max(0, (int)Math.Floor(labelStart)), out int firstBar, out _, out _);
                int firstSignature = FirstMarker(project.timeSignatures, firstBar, static s => s.barPosition);
                for (int i = firstSignature; i < project.timeSignatures.Count; i++) {
                    var timeSig = project.timeSignatures[i];
                    if (timeSig.barPosition >= bar) break;
                    int tick = axis.BarBeatToTickPos(timeSig.barPosition, 0);
                    if (tick < labelStart) continue;
                    var barTextLayout = TextLayoutCache.Get((timeSig.barPosition + 1).ToString(), ThemeManager.BarNumberBrush, 10);
                    double x = Math.Round(tick * tickWidth - pixelOffset) + 0.5 + barTextLayout.Width + 4;
                    var textLayout = TextLayoutCache.Get($"{timeSig.beatPerBar}/{timeSig.beatUnit}", ThemeManager.BarNumberBrush, 10);
                    using (var state = context.PushTransform(Matrix.CreateTranslation(x + 3, 10))) {
                        textLayout.Draw(context, new Point());
                    }
                }
            }
        }

        // Project validation orders tempo and signature markers by position.
        internal static int FirstMarker<T>(List<T> markers, double start, Func<T, int> position) {
            int lo = 0, hi = markers.Count;
            while (lo < hi) {
                int mid = lo + ((hi - lo) >> 1);
                if (position(markers[mid]) < start) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        /// <summary>
        /// Avoid ObservableCollection Clear/Add spam on every paint when the grid
        /// did not change — subscribers (snap) otherwise churn on scroll.
        /// </summary>
        void ReplaceSnapTicks(List<int> source) {
            var target = SnapTicks;
            if (target == null) {
                return;
            }
            if (target.Count == source.Count) {
                bool same = true;
                for (int i = 0; i < source.Count; i++) {
                    if (target[i] != source[i]) {
                        same = false;
                        break;
                    }
                }
                if (same) {
                    return;
                }
            }
            if (target is ObservableCollectionExtended<int> extended) {
                extended.Load(source);
                return;
            }
            target.Clear();
            for (int i = 0; i < source.Count; i++) {
                target.Add(source[i]);
            }
        }
    }
}
