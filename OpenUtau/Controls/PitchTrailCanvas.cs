using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Controls {
    // A separate playback layer: moving the cursor need not repaint the notes or the whole pitch line.
    sealed class PitchTrailCanvas : Control {
        const double DurationMs = 260;
        const double MaxWidthPx = 240;
        const int Step = UCurve.interval;
        readonly LinearGradientBrush fade = new() {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = new GradientStops {
                new GradientStop(Avalonia.Media.Colors.Transparent, 0),
                new GradientStop(Color.FromArgb(54, 255, 255, 255), 0.4),
                new GradientStop(Color.FromArgb(175, 255, 255, 255), 0.78),
                new GradientStop(Avalonia.Media.Colors.White, 1),
            },
        };
        UVoicePart? part;
        int head, origin;
        double headMs;
        float[] scratch = [];
        Pen? halo, stroke;

        public PitchTrailCanvas() {
            ClipToBounds = true;
            IsHitTestVisible = false;
        }

        internal void Clear() {
            if (part == null) return;
            part = null;
            InvalidateVisual();
        }

        // Called by the roll's existing playback frame, after the transport and camera have advanced.
        internal void Advance(NotesViewModel notes, bool playing) {
            if (!playing || !notes.IsEditorVisible || notes.PlayPosWaitingRendering || notes.Part == null ||
                    !notes.ShowFinalPitch || notes.TickWidth <= ViewConstants.PianoRollTickWidthShowDetails * 0.5 ||
                    !Preferences.Default.ShowPlaybackPitchTrail || FluentMotion.ReducedMotion) {
                Clear();
                return;
            }
            int tick = notes.PlayPosTick;
            double ms = notes.Project.timeAxis.TickPosToMsPos(tick + notes.Part.position);
            // Never light up notes that were skipped on start, a seek, a loop or a transport stall.
            if (part != notes.Part || tick < head || ms - headMs > DurationMs) origin = tick;
            part = notes.Part;
            head = tick;
            headMs = ms;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context) {
            if (part == null || DataContext is not NotesViewModel notes || notes.Part != part || head <= origin ||
                    notes.TickWidth <= 0 || !notes.ShowFinalPitch) return;
            double x = notes.TickToneToPoint(head, 0).X;
            if (x < -8 || x > Bounds.Width + MaxWidthPx) return;
            double start = notes.Project.timeAxis.MsPosToNonExactTickPos(headMs - DurationMs) - part.position;
            double width = Math.Min(MaxWidthPx, (head - start) * notes.TickWidth);
            if (width <= 0 || x - width > Bounds.Width) return;
            double left = Math.Max(origin, head - width / notes.TickWidth);
            var geometry = new StreamGeometry();
            Point? tip = null;
            bool drawn = false;
            lock (part) {
                var phrases = part.renderPhrases;
                int lo = 0, hi = phrases.Count;
                while (lo < hi) {
                    int mid = lo + (hi - lo) / 2;
                    if (phrases[mid].end - part.position <= left) lo = mid + 1;
                    else hi = mid;
                }
                if (lo == phrases.Count || phrases[lo].position - part.position >= head) return;
                var preview = notes.ClassicLivePitchEnabled ? new ClassicPitchPreview(notes.Project, part) : default;
                using var path = geometry.Open();
                for (int p = lo; p < phrases.Count; p++) {
                    var phrase = phrases[p];
                    int onset = phrase.position - part.position;
                    if (onset >= head) break;
                    int first = onset - phrase.leading;
                    double from = Math.Max(left, onset);
                    int to = Math.Min(head, first + (phrase.pitches.Length - 1) * Step);
                    if (to <= from) continue;
                    int i0 = (int)Math.Floor((from - first) / Step);
                    int i1 = (to - first + Step - 1) / Step;
                    var samples = preview.Read(phrase, i0, i1 + 1, ref scratch);
                    // Clip the two edge segments at the exact cursor/tail ticks, not the nearest sample.
                    Point At(double tick, int segment) {
                        double t = (tick - first - segment * Step) / Step;
                        double cents = samples[segment] + t * (samples[segment + 1] - samples[segment]);
                        return notes.TickToneToPoint(tick, cents / 100 - 0.5);
                    }
                    path.BeginFigure(At(from, i0), false);
                    for (int i = i0 + 1; i < i1; i++) {
                        if (samples[i] == samples[i - 1] && samples[i] == samples[i + 1]) continue;
                        path.LineTo(notes.TickToneToPoint(first + i * Step, samples[i] / 100 - 0.5));
                    }
                    var end = At(to, i1 - 1);
                    path.LineTo(end);
                    path.EndFigure(false);
                    if (to == head) tip = end;
                    drawn = true;
                }
            }
            if (!drawn) return;
            var accent = ThemeManager.IsDarkMode ? ThemeManager.AccentBrush1 : ThemeManager.AccentBrush2;
            var core = ThemeManager.IsDarkMode ? Brushes.White : accent;
            if (halo?.Brush != accent || stroke?.Brush != core) {
                halo = new Pen(accent, 8) { LineJoin = PenLineJoin.Round };
                stroke = new Pen(core, 2.6) { LineJoin = PenLineJoin.Round };
            }
            using (context.PushOpacityMask(fade, new Rect(x - width, 0, width, Bounds.Height))) {
                using (context.PushOpacity(0.32)) context.DrawGeometry(null, halo, geometry);
                context.DrawGeometry(null, stroke, geometry);
            }
            if (tip is { } point) {
                using (context.PushOpacity(0.24)) context.DrawEllipse(accent, null, point, 7, 7);
                context.DrawEllipse(accent, null, point, 4, 4);
                context.DrawEllipse(Brushes.White, null, point, 2.3, 2.3);
            }
        }
    }
}
