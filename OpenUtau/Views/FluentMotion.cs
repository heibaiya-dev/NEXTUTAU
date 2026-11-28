using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace OpenUtau.App.Views {
    /// <summary>
    /// NEXTUTAU 的原生 Fluent 动效。只动画合成属性（TranslateTransform / Opacity），
    /// 支持中途反向，从当前屏幕值继续，不排队等待旧动画结束。
    /// </summary>
    static class FluentMotion {
        public static readonly Easing Enter = new SplineEasing(0.1, 0.9, 0.2, 1.0);
        public static readonly Easing Exit = new SplineEasing(0.4, 0.0, 1.0, 1.0);

        public static bool ReducedMotion { get; set; }

        public static async Task SlideAsync(Control control, double fromX, double toX,
                double fromOpacity, double toOpacity, int milliseconds, Easing easing,
                CancellationToken cancellationToken) {
            if (ReducedMotion || milliseconds <= 0) {
                cancellationToken.ThrowIfCancellationRequested();
                SetTransform(control, toX);
                control.Opacity = toOpacity;
                return;
            }
            var transform = EnsureTransform(control);
            double startX = transform.X;
            double startOpacity = control.Opacity;
            // 首次进入时才使用指定的起点；反向动画永远从当前值开始。
            if (fromX != toX && Math.Abs(startX - toX) < 0.01 && Math.Abs(toOpacity - control.Opacity) > 0.01) {
                startX = fromX;
                startOpacity = fromOpacity;
                SetTransform(control, fromX);
                control.Opacity = fromOpacity;
            }
            var animation = new Animation {
                Duration = TimeSpan.FromMilliseconds(milliseconds),
                Easing = easing,
                FillMode = FillMode.None,
                Children = {
                    new KeyFrame {
                        Cue = new Cue(0),
                        Setters = {
                            new Setter(TranslateTransform.XProperty, startX),
                            new Setter(Visual.OpacityProperty, startOpacity),
                        },
                    },
                    new KeyFrame {
                        Cue = new Cue(1),
                        Setters = {
                            new Setter(TranslateTransform.XProperty, toX),
                            new Setter(Visual.OpacityProperty, toOpacity),
                        },
                    },
                },
            };
            await animation.RunAsync(control, cancellationToken);
            SetTransform(control, toX);
            control.Opacity = toOpacity;
        }

        public static TranslateTransform EnsureTransform(Control control) {
            if (control.RenderTransform is TranslateTransform existing) {
                return existing;
            }
            var transform = new TranslateTransform();
            control.RenderTransform = transform;
            return transform;
        }

        public static void SetTransform(Control control, double x) => EnsureTransform(control).X = x;
    }
}
