using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using OpenUtau.App;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using Serilog;

namespace OpenUtau.App.Controls {
    class WaveformImage : Control {
        const float DiffSingerAmplitudeGain = 1.2f;
        const float VerticalFill = 0.92f;
        public static readonly DirectProperty<WaveformImage, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<WaveformImage, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<WaveformImage, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<WaveformImage, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<WaveformImage, bool> ShowWaveformProperty =
            AvaloniaProperty.RegisterDirect<WaveformImage, bool>(
                nameof(ShowWaveform),
                o => o.ShowWaveform,
                (o, v) => o.ShowWaveform = v);

        public double TickWidth {
            get => tickWidth;
            set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TickOffset {
            get { return tickOffset; }
            set { SetAndRaise(TickOffsetProperty, ref tickOffset, value); }
        }
        public bool ShowWaveform {
            get { return showWaveform; }
            set { SetAndRaise(ShowWaveformProperty, ref showWaveform, value); }
        }

        private double tickWidth;
        private double tickOffset;
        private bool showWaveform;

        private WriteableBitmap? bitmap;
        private float[] sampleData = Array.Empty<float>();
        private int[] bitmapData = Array.Empty<int>();
        private IReadOnlyList<PhraseWaveformCache.RenderingRange>? renderingRanges;
        private int rangeTrackNo;
        private Pen? placeholderPen;
        private DateTime mixUnlockTime = DateTime.MinValue;
        private bool wasRendering = false;
        private bool bitmapPixelsValid;
        private long lastPaintKey;
        private bool lastNeedsAnotherFrame;
        private bool editorVisible;
        private IDisposable? renderSubscription;
        private IDisposable? themeSubscription;
        private int refreshPending;

        internal void SetEditorVisible(bool visible) {
            editorVisible = visible;
            UpdateSubscriptions();
        }

        void UpdateSubscriptions() {
            bool active = editorVisible && ShowWaveform && TickWidth > ViewConstants.PianoRollTickWidthShowDetails;
            if (active == (renderSubscription != null)) return;
            if (!active) {
                PhraseWaveformCache.Changed -= OnPhraseWaveformCacheChanged;
                renderSubscription?.Dispose();
                renderSubscription = null;
                themeSubscription?.Dispose();
                themeSubscription = null;
                bitmap?.Dispose();
                bitmap = null;
                bitmapPixelsValid = lastNeedsAnotherFrame = wasRendering = false;
                bitmapData = Array.Empty<int>();
                sampleData = Array.Empty<float>();
                renderingRanges = null;
                CoalescedInvalidate.Request(this); // Clear the previous image once when hidden.
                return;
            }
            PhraseWaveformCache.Changed += OnPhraseWaveformCacheChanged;
            renderSubscription = RenderView.Inst.Observe(snapshot => {
                if (DataContext is NotesViewModel vm && ReferenceEquals(vm.Part, snapshot.Part))
                    OnPhraseWaveformCacheChanged();
            });
            themeSubscription = MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => OnPhraseWaveformCacheChanged());
            CoalescedInvalidate.Request(this);
        }

        void OnPhraseWaveformCacheChanged() {
            // 缓存事件可能来自多个渲染线程，只投递一次并在 UI 线程失效。
            if (Interlocked.Exchange(ref refreshPending, 1) != 0) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => {
                Interlocked.Exchange(ref refreshPending, 0);
                if (renderSubscription == null) return;
                bitmapPixelsValid = false;
                renderingRanges = null;
                InvalidateVisual();
            }, Avalonia.Threading.DispatcherPriority.Render);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ShowWaveformProperty || change.Property == TickWidthProperty) {
                UpdateSubscriptions();
            }
            if (renderSubscription == null) return;
            if (change.Property == DataContextProperty) {
                bitmapPixelsValid = false;
                renderingRanges = null;
            }
            if (change.Property == DataContextProperty ||
                change.Property == TickWidthProperty ||
                change.Property == TickOffsetProperty ||
                change.Property == BoundsProperty) {
                CoalescedInvalidate.Request(this);
            }
        }

        IReadOnlyList<PhraseWaveformCache.RenderingRange> GetRenderRanges(int trackNo) {
            // Cache only this track's merged intervals, never phrase audio. Changed resets the snapshot.
            if (renderingRanges == null || rangeTrackNo != trackNo) {
                renderingRanges = PhraseWaveformCache.GetRenderingRanges(trackNo);
                rangeTrackNo = trackNo;
            }
            return renderingRanges;
        }

        long BuildPaintKey(NotesViewModel viewModel, UVoicePart part, int width, int height, float snapEaseQuantized) {
            // Pixel-accurate scroll/zoom key — any 1px viewport move must rebuild peaks.
            long scrollPx = (long)Math.Floor(viewModel.TickOffset * viewModel.TickWidth);
            long widthQ = (long)Math.Round(viewModel.TickWidth * 1000.0);
            int mixFlag = part.RenderMixComplete ? 1 : 0;
            int renderFlag = PlaybackManager.Inst.StartingToPlay ? 1 : 0;
            var h = new HashCode();
            h.Add(part.GetHashCode());
            h.Add(width);
            h.Add(height);
            h.Add(scrollPx);
            h.Add(widthQ);
            h.Add(viewModel.TickOrigin);
            h.Add(part.trackNo);
            h.Add(viewModel.Project?.timeAxis.Timestamp);
            h.Add(mixFlag);
            h.Add(renderFlag);
            h.Add(snapEaseQuantized);
            return h.ToHashCode();
        }

        public override void Render(DrawingContext context) {
            if (renderSubscription == null || DataContext is not NotesViewModel viewModel ||
                viewModel.Part is not { } part || viewModel.Project is not { } project ||
                viewModel.TickWidth <= ViewConstants.PianoRollTickWidthShowDetails || !double.IsFinite(viewModel.TickOffset)) {
                return;
            }
            var bitmap = GetBitmap();
            if (bitmap == null) return;
            int width = (int)Bounds.Width;
            int height = (int)Bounds.Height;
            bool isRendering = PlaybackManager.Inst.StartingToPlay;
            if (wasRendering && !isRendering) mixUnlockTime = DateTime.Now;
            wasRendering = isRendering;

            float snapEase = 1f;
            if (part.RenderMixComplete && mixUnlockTime != DateTime.MinValue) {
                double age = (DateTime.Now - mixUnlockTime).TotalMilliseconds;
                double progress = Math.Clamp(age / PhraseWaveformCache.FadeDurationMs, 0.0, 1.0);
                snapEase = 1f - (float)Math.Pow(1.0 - progress, 3);
                if (progress >= 1) mixUnlockTime = DateTime.MinValue;
            }
            float snapQ = (float)Math.Round(snapEase * 32f) / 32f;
            long paintKey = BuildPaintKey(viewModel, part, width, height, snapQ);
            if (!bitmapPixelsValid || lastNeedsAnotherFrame || snapEase < 1f || paintKey != lastPaintKey) {
                bool needsAnotherFrame = snapEase < 0.999f;
                var axis = project.timeAxis;
                double tickOrigin = viewModel.TickOrigin + viewModel.TickOffset;
                double leftMs = axis.TickPosToMsPos(tickOrigin);
                double rightMs = axis.TickPosToMsPos(tickOrigin + viewModel.ViewportTicks);
                int frames = (int)((rightMs - leftMs) * 44100 / 1000);
                int channels = ReadSamples(part, leftMs, frames, isRendering, ref needsAnotherFrame);
                Array.Clear(bitmapData);
                if (channels != 0) {
                    DrawPeaks(project, part, width, height, bitmap.PixelSize.Width, tickOrigin,
                        viewModel.TickWidth, leftMs, frames, channels, snapEase);
                }
                using (var frameBuffer = bitmap.Lock()) {
                    Marshal.Copy(bitmapData, 0, frameBuffer.Address, bitmapData.Length);
                }
                lastNeedsAnotherFrame = needsAnotherFrame;
                lastPaintKey = paintKey;
                bitmapPixelsValid = true;
            }
            base.Render(context);
            var rect = Bounds.WithX(0).WithY(0);
            context.DrawImage(bitmap, rect, rect);
            bool animating = DrawRenderPlaceholders(context, viewModel, GetRenderRanges(part.trackNo));
            if (animating || lastNeedsAnotherFrame) CoalescedInvalidate.Request(this);
        }

        // The planner mixes stereo; phrase previews are mono. Don't duplicate the
        // latter into left/right samples only to collapse them to identical peaks.
        int ReadSamples(UVoicePart part, double leftMs, int frames, bool isRendering, ref bool needsAnotherFrame) {
            if (frames <= 0) return 0;
            var projection = RenderView.Inst.Current(part);
            try {
                if (part.RenderMixComplete && !isRendering) {
                    int samplePos = (int)(leftMs * 44100 / 1000) * 2;
                    PrepareSamples(frames * 2);
                    if (PlaybackManager.Inst.MixPlanner.TryMixProjection(projection, samplePos, sampleData, frames * 2)) {
                        return 2;
                    }
                }
                return FillFromPhraseCache(part.trackNo, leftMs, frames, ref needsAnotherFrame) ? 1 : 0;
            } catch (Exception e) {
                Log.Debug(e, "Waveform mix skipped (stale planner/cache during singer change)");
                return 0;
            }
        }

        void PrepareSamples(int count) {
            if (sampleData.Length < count) {
                // Amortize small viewport-duration changes while scrolling through tempo ramps.
                sampleData = new float[Math.Max(count, sampleData.Length + sampleData.Length / 8)];
            } else {
                Array.Clear(sampleData, 0, count);
            }
        }

        void DrawPeaks(UProject project, UVoicePart part, int width, int height, int stride,
                double tickOrigin, double tickWidth, double leftMs, int frames, int channels, float snapEase) {
            float amplitudeGain = GetAmplitudeGain(part, project);
            var ranges = GetRenderRanges(part.trackNo);
            int rangeIndex = FirstRange(ranges, leftMs);
            int color = GetWaveformPeakColor();
            var axis = project.timeAxis;
            // Use the axis's original ms-per-tick coefficient (not a rounded reciprocal).
            bool linear = axis.TryGetConstantTempoMapping(out _, out double msPos, out int tickPos)
                && msPos == 0 && tickPos == 0;
            double msPerTick = linear ? axis.TickPosToMsPos(1) : 0;
            double colStartMs = leftMs;
            int startSample = 0;
            for (int i = 0; i < width; ++i) {
                double endTick = tickOrigin + (i + 1.0) / tickWidth;
                double endMs = linear ? endTick * msPerTick : axis.TickPosToMsPos(endTick);
                while (rangeIndex < ranges.Count && ranges[rangeIndex].EndMs <= colStartMs) rangeIndex++;
                bool pending = rangeIndex < ranges.Count && ranges[rangeIndex].StartMs < endMs;
                colStartMs = endMs;
                int endSample = Math.Clamp((int)((endMs - leftMs) * 44100 / 1000), 0, frames) * channels;
                if (!pending && endSample > startSample) {
                    MinMaxRange(sampleData, startSample, endSample, out float rawMin, out float rawMax, channels == 1);
                    rawMin = Math.Clamp(rawMin * amplitudeGain * snapEase, -1f, 1f);
                    rawMax = Math.Clamp(rawMax * amplitudeGain * snapEase, -1f, 1f);
                    float min = 0.5f + rawMin * 0.5f * VerticalFill;
                    float max = 0.5f + rawMax * 0.5f * VerticalFill;
                    float yMax = Math.Clamp(max * height, 0, height - 1);
                    float yMin = Math.Clamp(min * height, 0, height - 1);
                    if (Math.Abs(yMax - yMin) > 0.01) {
                        DrawPeak(bitmapData, stride, i, (int)Math.Round(yMin), (int)Math.Round(yMax), color);
                    }
                }
                startSample = endSample;
            }
        }

        // Rendering ranges are sorted and merged, so their end times are monotonic too.
        internal static int FirstRange(IReadOnlyList<PhraseWaveformCache.RenderingRange> ranges, double leftMs) {
            int lo = 0, hi = ranges.Count;
            while (lo < hi) {
                int mid = lo + ((hi - lo) >> 1);
                if (ranges[mid].EndMs <= leftMs) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        /// <summary>
        /// Draw traveling-wave placeholders over ms ranges currently rendering.
        /// Returns true when another frame is needed.
        /// </summary>
        bool DrawRenderPlaceholders(DrawingContext context, NotesViewModel viewModel,
                IReadOnlyList<PhraseWaveformCache.RenderingRange> ranges) {
            if (ranges.Count == 0) {
                return false;
            }
            var project = viewModel.Project!;
            double height = Bounds.Height;
            double width = Bounds.Width;
            if (height <= 1 || width <= 1) {
                return false;
            }
            // MsToX rounds to whole ticks, so retain one tick beyond the left edge.
            double leftMs = project.timeAxis.TickPosToMsPos(viewModel.TickOrigin + viewModel.TickOffset - 1);
            double phase = 0;
            Pen? pen = null;
            for (int i = FirstRange(ranges, leftMs); i < ranges.Count; i++) {
                var range = ranges[i];
                double x0 = MsToX(project, viewModel, range.StartMs);
                if (x0 > width) break;
                double x1 = MsToX(project, viewModel, range.EndMs);
                x0 = Math.Max(x0, 0);
                x1 = Math.Min(x1, width);
                if (x1 - x0 < 1) continue;
                if (pen == null) {
                    phase = DateTime.UtcNow.TimeOfDay.TotalSeconds;
                    Color peak = GetWaveformPeakColorStruct();
                    if (placeholderPen?.Brush is not SolidColorBrush brush || brush.Color != peak) {
                        placeholderPen = new Pen(new SolidColorBrush(peak), 1.5);
                    }
                    pen = placeholderPen;
                }
                DrawTravelingWave(context, new Rect(x0, 0, x1 - x0, height), pen, phase);
            }
            return pen != null;
        }

        static double MsToX(UProject project, NotesViewModel viewModel, double ms) {
            double tick = project.timeAxis.MsPosToTickPos(ms);
            return (tick - viewModel.TickOrigin - viewModel.TickOffset) * viewModel.TickWidth;
        }

        static void DrawTravelingWave(DrawingContext context, Rect band, Pen pen, double phase) {
            double midY = band.Center.Y;
            // Vertical amp from lane height only — not from segment length.
            double amp = band.Height * 0.16;
            // Fixed spatial wavelength in pixels so long/short segments don't stretch.
            const double pixelsPerCycle = 64;
            const double edgeFlat = 0.14;
            int steps = Math.Max(2, (int)Math.Ceiling(band.Width / 2.0));
            double omega = 2 * Math.PI / pixelsPerCycle;
            Point? prev = null;
            for (int i = 0; i <= steps; i++) {
                double t = (double)i / steps;
                double x = band.X + t * band.Width;
                double localX = x - band.X;
                double wave = Math.Sin(localX * omega - phase * 6)
                    * (0.55 + 0.45 * Math.Sin(phase * 2.2 + localX * omega * 0.25));
                double env = AmplitudeEnvelope(t, edgeFlat);
                double y = midY + wave * amp * env;
                var pt = new Point(x, y);
                if (prev.HasValue) {
                    context.DrawLine(pen, prev.Value, pt);
                }
                prev = pt;
            }
        }

        /// <summary>
        /// 0 at the left/right edges (flat center line), smoothstep up to 1 in the middle.
        /// </summary>
        static double AmplitudeEnvelope(double t, double edgeFlat) {
            if (edgeFlat <= 0) {
                return 1;
            }
            if (t <= 0 || t >= 1) {
                return 0;
            }
            if (t < edgeFlat) {
                double u = t / edgeFlat;
                return u * u * (3 - 2 * u);
            }
            if (t > 1 - edgeFlat) {
                double u = (1 - t) / edgeFlat;
                return u * u * (3 - 2 * u);
            }
            return 1;
        }

        bool FillFromPhraseCache(int trackNo, double leftMs, int frames, ref bool needsAnotherFrame) {
            bool hasSamples = false;
            foreach (var cacheItem in PhraseWaveformCache.GetForTrack(trackNo)) {
                try {
                    float[]? phraseSamples = cacheItem.WaveformSamples;
                    if (phraseSamples == null || phraseSamples.Length == 0) {
                        continue;
                    }
                    double phraseStartMs = cacheItem.PosMs;
                    int phraseStartSampleIdx = (int)((phraseStartMs - leftMs) * 44100 / 1000);
                    int startJ = Math.Max(0, -phraseStartSampleIdx);
                    int endJ = Math.Min(phraseSamples.Length, frames - phraseStartSampleIdx);
                    if (endJ <= startJ) continue;
                    float visualScale = PhraseWaveformCache.GetVisualScale(in cacheItem, ref needsAnotherFrame);
                    if (visualScale <= 0.001f) continue;
                    if (!hasSamples) {
                        PrepareSamples(frames);
                        hasSamples = true;
                    }
                    for (int j = startJ; j < endJ; j++) {
                        sampleData[phraseStartSampleIdx + j] += phraseSamples[j] * visualScale;
                    }
                } catch (Exception e) {
                    // Stale cache / concurrent replace must not take down the UI thread.
                    Log.Debug(e, "Waveform FillFromPhraseCache skipped a phrase");
                }
            }
            return hasSamples;
        }

        static float GetAmplitudeGain(UVoicePart part, UProject project) {
            if (part.trackNo < 0 || part.trackNo >= project.tracks.Count) {
                return 1f;
            }
            return project.tracks[part.trackNo].Singer?.SingerType == USingerType.DiffSinger
                ? DiffSingerAmplitudeGain
                : 1f;
        }

        private WriteableBitmap? GetBitmap() {
            int desiredWidth = (int)Bounds.Width;
            int desiredHeight = (int)Bounds.Height;
            if (desiredWidth == 0 || desiredHeight == 0) {
                return null;
            }
            if (bitmap == null || bitmap.Size.Width < desiredWidth || bitmap.Size.Height < desiredHeight) {
                bitmap?.Dispose();
                var size = new PixelSize(desiredWidth, desiredHeight);
                bitmap = new WriteableBitmap(
                    size, new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Rgba8888,
                    Avalonia.Platform.AlphaFormat.Unpremul);
                Log.Information($"Created bitmap {size}");
                bitmapData = new int[size.Width * size.Height];
                bitmapPixelsValid = false;
            }
            return bitmap;
        }

        private static Color GetWaveformPeakColorStruct() {
            if (Application.Current?.TryFindResource("PianoRollWaveformPeakColor", out var resource) == true
                && resource is Color color) {
                return color;
            }
            return Color.FromArgb(0x3B, 0xFF, 0xFF, 0xFF);
        }

        private static int GetWaveformPeakColor() {
            var color = GetWaveformPeakColorStruct();
            return unchecked((int)(((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B));
        }

        /// <summary>
        /// Min/max over a sample window. Uses SIMD when dense; when a pixel covers a
        /// huge window (zoomed out), strides so scroll/zoom stays responsive.
        /// </summary>
        internal static void MinMaxRange(float[] data, int start, int end, out float min, out float max, bool mono = false) {
            min = float.MaxValue;
            max = float.MinValue;
            if (end <= start || data == null || data.Length == 0) {
                min = 0;
                max = 0;
                return;
            }
            start = Math.Clamp(start, 0, data.Length);
            end = Math.Clamp(end, 0, data.Length);
            int count = end - start;
            if (count <= 0) {
                min = 0;
                max = 0;
                return;
            }

            // Zoomed far out: each pixel may cover tens of thousands of samples.
            // A bounded sample budget keeps the shape while cutting O(n) cost.
            // Preserve the original stereo stride even for odd steps over duplicated mono samples.
            int stereoCount = mono ? count * 2 : count;
            if (stereoCount > 4096) {
                int step = stereoCount / 2048;
                for (int s = 0; s < stereoCount; s += step) {
                    float v = data[start + (mono ? s / 2 : s)];
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
            } else {
                int i = start;
                int vecSize = System.Numerics.Vector<float>.Count;
                if (System.Numerics.Vector.IsHardwareAccelerated && count >= vecSize * 2) {
                    var vMin = new System.Numerics.Vector<float>(float.MaxValue);
                    var vMax = new System.Numerics.Vector<float>(float.MinValue);
                    for (; i <= end - vecSize; i += vecSize) {
                        var v = new System.Numerics.Vector<float>(data, i);
                        vMin = System.Numerics.Vector.Min(vMin, v);
                        vMax = System.Numerics.Vector.Max(vMax, v);
                    }
                    for (int lane = 0; lane < vecSize; lane++) {
                        if (vMin[lane] < min) min = vMin[lane];
                        if (vMax[lane] > max) max = vMax[lane];
                    }
                }
                for (; i < end; i++) {
                    float v = data[i];
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
            }
            if (min == float.MaxValue) min = 0;
            if (max == float.MinValue) max = 0;
        }

        private static void DrawPeak(int[] data, int width, int x, int y1, int y2, int color) {
            if (y1 > y2) {
                int temp = y2;
                y2 = y1;
                y1 = temp;
            }
            if (y2 - y1 > 0.01) {
                for (var y = y1; y <= y2; ++y) {
                    data[x + width * y] = color;
                }
            }
        }
    }
}
