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
        private float[] sampleData = new float[0];
        private int sampleCount;
        private int[] bitmapData = new int[0];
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
                InvalidateVisual();
            }, Avalonia.Threading.DispatcherPriority.Render);
        }

        void RequestRedraw() {
            CoalescedInvalidate.Request(this);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ShowWaveformProperty || change.Property == TickWidthProperty) {
                UpdateSubscriptions();
            }
            if (change.Property == DataContextProperty ||
                change.Property == TickWidthProperty ||
                change.Property == TickOffsetProperty ||
                change.Property == ShowWaveformProperty ||
                change.Property == BoundsProperty) {
                // Scroll/zoom/size: coalesce to one paint per frame (was direct InvalidateVisual).
                CoalescedInvalidate.Request(this);
            }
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
            h.Add(mixFlag);
            h.Add(renderFlag);
            h.Add(snapEaseQuantized);
            return h.ToHashCode();
        }

        public override void Render(DrawingContext context) {
            if (renderSubscription == null || DataContext is not NotesViewModel { Part: not null } notes || double.IsNaN(notes.TickOffset)) {
                return;
            }
            var bitmap = GetBitmap();
            var viewModel = (NotesViewModel?)DataContext;
            bool needsAnotherFrame = lastNeedsAnotherFrame;
            IReadOnlyList<PhraseWaveformCache.RenderingRange>? renderRanges = null;
            if (bitmap != null) {
                if (viewModel != null && ShowWaveform &&
                    viewModel.TickWidth > ViewConstants.PianoRollTickWidthShowDetails) {
                    var project = viewModel.Project;
                    var part = viewModel.Part;
                    if (project != null && part != null) {
                        bool isRendering = PlaybackManager.Inst.StartingToPlay;
                        if (wasRendering && !isRendering) {
                            mixUnlockTime = DateTime.Now;
                        }
                        wasRendering = isRendering;

                        float snapEase = 1.0f;
                        if (part.RenderMixComplete) {
                            double snapAgeMs = (DateTime.Now - mixUnlockTime).TotalMilliseconds;
                            double snapProgress = Math.Clamp(snapAgeMs / PhraseWaveformCache.FadeDurationMs, 0.0, 1.0);
                            snapEase = 1.0f - (float)Math.Pow(1.0 - snapProgress, 3);
                            if (snapProgress < 1.0) {
                                needsAnotherFrame = true;
                            }
                        }
                        float snapQ = (float)Math.Round(snapEase * 32f) / 32f;
                        long paintKey = BuildPaintKey(
                            viewModel, part, bitmap.PixelSize.Width, bitmap.PixelSize.Height, snapQ);

                        if (!bitmapPixelsValid || needsAnotherFrame || paintKey != lastPaintKey) {
                            needsAnotherFrame = snapEase < 0.999f;
                            Array.Clear(bitmapData, 0, bitmapData.Length);
                            double leftMs = project.timeAxis.TickPosToMsPos(viewModel.TickOrigin + viewModel.TickOffset);
                            double rightMs = project.timeAxis.TickPosToMsPos(viewModel.TickOrigin + viewModel.TickOffset + viewModel.ViewportTicks);
                            int samplePos = (int)(leftMs * 44100 / 1000) * 2;
                            sampleCount = (int)((rightMs - leftMs) * 44100 / 1000) * 2;

                            if (sampleData.Length < sampleCount) {
                                sampleData = new float[sampleCount];
                            } else {
                                Array.Clear(sampleData, 0, sampleCount);
                            }

                            var planner = PlaybackManager.Inst.MixPlanner;
                            var projection = RenderView.Inst.Current(part);
                            try {
                                if (!part.RenderMixComplete || isRendering ||
                                    !planner.TryMixProjection(projection, samplePos, sampleData, sampleCount)) {
                                    FillFromPhraseCache(part.trackNo, leftMs, ref needsAnotherFrame);
                                }
                            } catch (Exception e) {
                                Log.Debug(e, "Waveform mix skipped (stale planner/cache during singer change)");
                                Array.Clear(sampleData, 0, Math.Min(sampleCount, sampleData.Length));
                            }

                            float amplitudeGain = GetAmplitudeGain(part, project);
                            renderRanges = PhraseWaveformCache.GetRenderingRanges(part.trackNo);
                            int rangeIndex = 0;
                            int color = GetWaveformPeakColor();
                            double tickOrigin = viewModel.TickOrigin + viewModel.TickOffset;
                            double colStartMs = leftMs;
                            int startSample = 0;
                            for (int i = 0; i < bitmap.PixelSize.Width; ++i) {
                                double endTick = tickOrigin + (i + 1.0) / viewModel.TickWidth;
                                double endMs = project.timeAxis.TickPosToMsPos(endTick);
                                // 已合并的渲染区间按时间排序，游标只前进一次。
                                while (rangeIndex < renderRanges.Count && renderRanges[rangeIndex].EndMs <= colStartMs)
                                    rangeIndex++;
                                bool pending = rangeIndex < renderRanges.Count && renderRanges[rangeIndex].StartMs < endMs;
                                colStartMs = endMs;
                                int endSample = Math.Clamp((int)((endMs - leftMs) * 44100 / 1000) * 2, 0, sampleCount);
                                if (!pending && endSample > startSample) {
                                    MinMaxRange(sampleData, startSample, endSample, out float rawMin, out float rawMax);
                                    rawMin = Math.Clamp(rawMin * amplitudeGain * snapEase, -1f, 1f);
                                    rawMax = Math.Clamp(rawMax * amplitudeGain * snapEase, -1f, 1f);
                                    float min = 0.5f + rawMin * 0.5f * VerticalFill;
                                    float max = 0.5f + rawMax * 0.5f * VerticalFill;
                                    float yMax = Math.Clamp(max * bitmap.PixelSize.Height, 0, bitmap.PixelSize.Height - 1);
                                    float yMin = Math.Clamp(min * bitmap.PixelSize.Height, 0, bitmap.PixelSize.Height - 1);
                                    if (Math.Abs(yMax - yMin) > 0.01) {
                                        DrawPeak(bitmapData, bitmap.PixelSize.Width, i, (int)Math.Round(yMin), (int)Math.Round(yMax), color);
                                    }
                                }
                                startSample = endSample;
                            }

                            using (var frameBuffer = bitmap.Lock()) {
                                Marshal.Copy(bitmapData, 0, frameBuffer.Address, bitmapData.Length);
                            }
                            lastPaintKey = paintKey;
                            bitmapPixelsValid = true;
                        }
                    }
                }

                lastNeedsAnotherFrame = needsAnotherFrame;
                if (needsAnotherFrame) {
                    RequestRedraw();
                }
            }
            base.Render(context);
            // Only blit when we have a valid peaks buffer for the current zoom level.
            if (bitmap != null && bitmapPixelsValid) {
                var rect = Bounds.WithX(0).WithY(0);
                context.DrawImage(bitmap, rect, rect);
            }
            var vm = DataContext as NotesViewModel;
            if (vm != null && ShowWaveform &&
                vm.TickWidth > ViewConstants.PianoRollTickWidthShowDetails &&
                vm.Project != null && vm.Part != null) {
                renderRanges ??= PhraseWaveformCache.GetRenderingRanges(vm.Part.trackNo);
                bool animating = DrawRenderPlaceholders(context, vm, renderRanges);
                if (animating) {
                    RequestRedraw();
                }
            }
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
            double phase = DateTime.UtcNow.TimeOfDay.TotalSeconds;
            Color peak = GetWaveformPeakColorStruct();
            bool any = false;
            foreach (var range in ranges) {
                double x0 = MsToX(project, viewModel, range.StartMs);
                double x1 = MsToX(project, viewModel, range.EndMs);
                if (x1 < 0 || x0 > width) {
                    continue;
                }
                x0 = Math.Clamp(x0, 0, width);
                x1 = Math.Clamp(x1, 0, width);
                if (x1 - x0 < 1) {
                    continue;
                }
                any = true;
                DrawTravelingWave(context, new Rect(x0, 0, x1 - x0, height), peak, phase);
            }
            return any;
        }

        static double MsToX(UProject project, NotesViewModel viewModel, double ms) {
            double tick = project.timeAxis.MsPosToTickPos(ms);
            return (tick - viewModel.TickOrigin - viewModel.TickOffset) * viewModel.TickWidth;
        }

        static void DrawTravelingWave(DrawingContext context, Rect band, Color peak, double phase) {
            double midY = band.Center.Y;
            // Vertical amp from lane height only — not from segment length.
            double amp = band.Height * 0.16;
            // Fixed spatial wavelength in pixels so long/short segments don't stretch.
            const double pixelsPerCycle = 64;
            const double edgeFlat = 0.14;
            var pen = new Pen(new SolidColorBrush(peak), 1.5);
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

        void FillFromPhraseCache(int trackNo, double leftMs, ref bool needsAnotherFrame) {
            if (sampleCount <= 0 || sampleData.Length < sampleCount) {
                return;
            }
            foreach (var cacheItem in PhraseWaveformCache.GetForTrack(trackNo)) {
                try {
                    float[]? phraseSamples = cacheItem.WaveformSamples;
                    if (phraseSamples == null || phraseSamples.Length == 0) {
                        continue;
                    }
                    double phraseStartMs = cacheItem.PosMs;
                    int phraseStartSampleIdx = (int)((phraseStartMs - leftMs) * 44100 / 1000);
                    int startJ = Math.Max(0, -phraseStartSampleIdx);
                    int endJ = Math.Min(phraseSamples.Length, (sampleCount / 2) - phraseStartSampleIdx);
                    if (endJ <= startJ) {
                        continue;
                    }
                    float visualScale = PhraseWaveformCache.GetVisualScale(in cacheItem, ref needsAnotherFrame);
                    if (visualScale <= 0.001f) continue;
                    for (int j = startJ; j < endJ; j++) {
                        int targetIdx = (phraseStartSampleIdx + j) * 2;
                        if (targetIdx < 0 || targetIdx + 1 >= sampleCount) {
                            continue;
                        }
                        float scaledSample = phraseSamples[j] * visualScale;
                        sampleData[targetIdx] += scaledSample;
                        sampleData[targetIdx + 1] += scaledSample;
                    }
                } catch (Exception e) {
                    // Stale cache / concurrent replace must not take down the UI thread.
                    Log.Debug(e, "Waveform FillFromPhraseCache skipped a phrase");
                }
            }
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
        internal static void MinMaxRange(float[] data, int start, int end, out float min, out float max) {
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
            int step = count > 4096 ? Math.Max(1, count / 2048) : 1;
            if (step > 1) {
                for (int s = start; s < end; s += step) {
                    float v = data[s];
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
