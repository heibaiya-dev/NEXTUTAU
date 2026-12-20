using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls {
    // Both the welcome animation and the hands-on demo use the offline pitch generator.
    // The sample document is private to the guide and never reaches DocManager or playback.
    public sealed class WelcomeScore : Control {
        const int length = 2880;
        readonly UProject project = Core.Format.Ustx.Create();
        readonly UVoicePart part = new() { Duration = length, trackNo = 0 };
        readonly UNote[] notes;
        SmartPitch.Result pitch;
        double progress;
        int expression = 64;

        public WelcomeScore() {
            project.timeAxis.BuildSegments(project);
            project.tracks[0].RendererSettings.Renderer = Renderers.GetOrCreate(Renderers.WORLDLINE_R);
            project.parts.Add(part);
            notes = [project.CreateNote(60, 0, 480), project.CreateNote(62, 480, 360),
                project.CreateNote(64, 840, 720), project.CreateNote(62, 1560, 360), project.CreateNote(65, 1920, 960)];
            foreach (var note in notes) part.notes.Add(note);
            pitch = Generate();
        }

        SmartPitch.Result Generate() => SmartPitch.Prepare(project, part, notes,
            new SmartPitchSettings(Expression: expression, Seed: 42)).Generate();

        public void SetExpression(int value) {
            if (expression == value) return;
            expression = value;
            pitch = Generate();
            InvalidateVisual();
        }

        public double Progress {
            get => progress;
            set { progress = Math.Clamp(value, 0, 1); InvalidateVisual(); }
        }

        static readonly Color[] colors = [Color.Parse("#4486EF"), Color.Parse("#5176EF"),
            Color.Parse("#6963E8"), Color.Parse("#845DDC"), Color.Parse("#9762E6")];

        public override void Render(DrawingContext context) {
            double width = Bounds.Width, height = Bounds.Height;
            if (width < 40 || height < 30) return;
            bool dark = ActualThemeVariant == ThemeVariant.Dark;
            double left = width * .055, span = width - 2 * left;
            double X(double tick) => left + span * tick / length;
            double Y(double tone) => height * (.5 - (tone - 62.5) * .112);
            var grid = new Pen(new SolidColorBrush(dark ? Avalonia.Media.Colors.White : Color.Parse("#385ABB"), .078), 1);
            using (context.PushClip(new Rect(Bounds.Size))) {
                for (int i = 0; i <= 24; i++) {
                    double x = X(i * 120);
                    context.DrawLine(grid, new Point(x, height * .06), new Point(x, height * .94));
                }
                for (int i = 59; i < 67; i++) {
                    double y = Y(i - .5);
                    context.DrawLine(grid, new Point(0, y), new Point(width, y));
                }
                for (int i = 0; i < notes.Length; i++) {
                    var note = notes[i];
                    double amount = Math.Clamp((progress * 1.16 - (double)note.position / length) * 5, 0, 1);
                    double y = Y(note.tone) + (1 - amount) * 6;
                    double h = height * .115;
                    var rect = new Rect(X(note.position) + 2, y - h / 2, X(note.duration) - left - 4, h);
                    context.DrawRectangle(new SolidColorBrush(colors[i], .055 + amount * (dark ? .3 : .16)),
                        new Pen(new SolidColorBrush(colors[i], .1 + amount * .35), 1), rect, 6, 6);
                }
                if (progress <= 0) return;
                // Smooth the sample note centres at a transition and add the generated deviation in cents.
                var points = new List<Point>(256);
                int lastTick = (int)(progress * (length - 1));
                int index = 0;
                for (int tick = 0; ; tick = Math.Min(lastTick, tick + 12)) {
                    while (index + 1 < notes.Length && tick >= notes[index + 1].position) index++;
                    var note = notes[index];
                    double tone = note.tone;
                    if (index > 0 && tick - note.position < 80) {
                        tone += (notes[index - 1].tone - note.tone) * (1 - Math.Sin((tick - note.position) / 80.0 * Math.PI / 2)) / 2;
                    } else if (index + 1 < notes.Length && note.End - tick < 80) {
                        tone += (notes[index + 1].tone - note.tone) * (1 - Math.Sin((note.End - tick) / 80.0 * Math.PI / 2)) / 2;
                    }
                    points.Add(new Point(X(tick), Y(tone + pitch.SampleDeviation(tick) / 100.0)));
                    if (tick == lastTick) break;
                }
                var ink = new LinearGradientBrush {
                    StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative),
                    GradientStops = new GradientStops { new(colors[0], 0), new(colors[2], .48), new(colors[4], 1) },
                };
                if (points.Count > 1) context.DrawGeometry(null, new Pen(ink, 2.6) { LineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round }, new PolylineGeometry(points, false));
                var tip = points.Last();
                var marker = new SolidColorBrush(colors[index]);
                if (progress < 1) {
                    context.DrawLine(new Pen(marker, 1), new Point(tip.X, 0), new Point(tip.X, height));
                }
                context.DrawEllipse(new SolidColorBrush(colors[index], .16), null, tip, 11, 11);
                context.DrawEllipse(Brushes.White, new Pen(marker, 2.5), tip, 4, 4);
            }
        }
    }
}
