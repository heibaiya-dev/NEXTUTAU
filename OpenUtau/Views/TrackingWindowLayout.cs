using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace OpenUtau.App.Views {
    // Screen.WorkingArea and Window.Position use physical pixels, including negative monitor
    // origins. Keep the whole layout in that space and convert only the client sizes to DIPs.
    internal sealed record TrackingWindowLayout(PixelRect Agent, PixelRect[] Editors, double Scale) {
        public static TrackingWindowLayout Create(PixelRect work, double scale, int count) {
            int Px(double value) => (int)Math.Ceiling(value * scale);
            int gap = Px(8);
            int width = Math.Max(1, work.Width - gap * 2), height = Math.Max(1, work.Height - gap * 2);
            int left = work.X + gap, top = work.Y + gap;
            int minWidth = Px(300), minHeight = Px(200);
            PixelRect agent;
            if (width < Px(630) && height >= Px(570)) {
                int panelHeight = Math.Clamp((int)(height * .45), Px(360), height - minHeight - gap);
                agent = new PixelRect(left, top + height - panelHeight, width, panelHeight);
                height -= panelHeight + gap;
            } else {
                int panelWidth = Math.Clamp((int)(width * .27), Px(350), Px(462));
                panelWidth = Math.Min(panelWidth, Math.Max(Px(310), width - minWidth - gap));
                agent = new PixelRect(left + width - panelWidth, top, panelWidth, height);
                width = Math.Max(minWidth, width - panelWidth - gap);
            }
            var cells = new PixelRect[count];
            if (count == 0) return new(agent, cells, scale);

            // Prefer wide piano rolls. Fill the last row too. If the desktop cannot fit every
            // minimum-size editor, stagger rows vertically so the title bars stay accessible.
            int maxColumns = Math.Clamp((width + gap) / (minWidth + gap), 1, count);
            int maxRows = Math.Max(1, (height + gap) / (minHeight + gap));
            int bestRows = 1;
            double bestScore = double.MaxValue;
            for (int cols = 1; cols <= maxColumns; ++cols) {
                int rows = (count + cols - 1) / cols;
                if (rows > maxRows && count <= maxRows * maxColumns) continue;
                double w = (width + gap) / (double)cols - gap;
                double h = (height + gap) / (double)rows - gap;
                double score = Math.Abs(Math.Log(w / Math.Max(h, minHeight) / 1.85))
                    + (rows * cols - count) * .12 / count + Math.Max(0, minHeight - h) * 10 / minHeight;
                if (score < bestScore) { bestRows = rows; bestScore = score; }
            }
            int rowHeight = Math.Max(minHeight, (height + gap) / bestRows - gap);
            int index = 0;
            for (int row = 0; row < bestRows; ++row) {
                int columns = (count - index + bestRows - row - 1) / (bestRows - row);
                int y = bestRows == 1 ? 0 : (int)((long)row * Math.Max(0, height - rowHeight) / (bestRows - 1));
                for (int col = 0; col < columns; ++col) {
                    int x = col * (width + gap) / columns;
                    int right = (col + 1) * (width + gap) / columns - gap;
                    cells[index++] = new PixelRect(left + x, top + y, right - x, rowHeight);
                }
            }
            return new(agent, cells, scale);
        }
    }

    /// <summary>One clock moves the actual top-level windows, including their native frames.</summary>
    internal sealed class TrackingWindowMotion {
        readonly record struct Move(Window Window, PixelRect Start, PixelRect End);
        readonly List<Move> moves = new();
        readonly DispatcherTimer timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        readonly Stopwatch clock = new();
        double scale;
        Action? complete;
        internal bool Running => timer.IsEnabled;

        internal TrackingWindowMotion() => timer.Tick += (_, _) => Step();

        // A previously open roll can be behind the maximized main window. Raise it within the
        // normal z-order band without stealing the keyboard from the Agent composer.
        internal static void Reveal(Window window) {
            if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle) {
                const uint NoSize = 0x0001, NoMove = 0x0002, NoActivate = 0x0010, NoOwnerZOrder = 0x0200;
                SetWindowPos(handle.Handle, IntPtr.Zero, 0, 0, 0, 0, NoSize | NoMove | NoActivate | NoOwnerZOrder);
            }
        }

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        internal static PixelRect Frame(Window window) {
            var size = window.FrameSize ?? window.ClientSize;
            return new PixelRect(window.Position, PixelSize.FromSize(size, window.RenderScaling));
        }

        internal static void Place(Window window, PixelRect rect, double scale) {
            if (window.Position != rect.Position) window.Position = rect.Position;
            var inset = window.FrameSize is { } size ? size - window.ClientSize : default;
            double width = Math.Max(window.MinWidth, rect.Width / scale - Math.Max(0, inset.Width));
            double height = Math.Max(window.MinHeight, rect.Height / scale - Math.Max(0, inset.Height));
            if (window.Width != width) window.Width = width;
            if (window.Height != height) window.Height = height;
        }

        internal void Arrange(IEnumerable<(Window Window, PixelRect Target)> windows, double scaling, Action finished) {
            Stop();
            scale = scaling;
            complete = finished;
            foreach (var (window, target) in windows) {
                if (window.WindowState != WindowState.Normal || !window.IsVisible) continue;
                var from = Frame(window);
                if (from != target) moves.Add(new Move(window, from, target));
            }
            if (moves.Count == 0 || FluentMotion.ReducedMotion) {
                Step(1);
            } else {
                clock.Restart();
                timer.Start();
            }
        }

        internal static PixelRect Interpolate(PixelRect a, PixelRect b, double fraction) {
            double eased = 1 - Math.Pow(1 - Math.Clamp(fraction, 0, 1), 3);
            int Lerp(int x, int y) => (int)Math.Round(x + (y - x) * eased);
            return new PixelRect(Lerp(a.X, b.X), Lerp(a.Y, b.Y), Lerp(a.Width, b.Width), Lerp(a.Height, b.Height));
        }

        void Step() => Step(clock.Elapsed.TotalMilliseconds / 260);
        void Step(double fraction) {
            foreach (var move in moves) {
                if (move.Window.IsVisible && move.Window.WindowState == WindowState.Normal)
                    Place(move.Window, Interpolate(move.Start, move.End, fraction), scale);
            }
            if (fraction < 1) return;
            var done = complete;
            Stop();
            done?.Invoke();
        }

        internal void Stop() {
            timer.Stop();
            moves.Clear();
            complete = null;
        }
    }
}
