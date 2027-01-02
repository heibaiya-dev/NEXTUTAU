// SPDX-License-Identifier: Apache-2.0
// Adapted from NextUTAU Mobile ScreenMark for desktop windows and DPI. See Assets/ScreenMark.LICENSE.txt.
using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OpenUtau.App.Updates;

namespace OpenUtau.App.Controls {
    /// <summary>应用窗口的平铺水印，不截屏、不改变窗口内容或布局。</summary>
    public sealed class ScreenMark : Control {
        Window? host;
        WriteableBitmap? tile;
        ImageBrush? brush;
        double side;

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            if (Design.IsDesignMode || TopLevel.GetTopLevel(this) is not Window window ||
                    HotfixDevice.MarkId.Value is not { } identifier) return;
            host = window;
            tile = CreateTile(identifier);
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
            if (window.TransparencyLevelHint.Contains(WindowTransparencyLevel.Transparent)) {
                RenderOptions.SetBitmapBlendingMode(this, BitmapBlendingMode.SourceAtop);
            } else {
                RenderOptions.SetBitmapBlendingMode(this, BitmapBlendingMode.SourceOver);
                brush = new ImageBrush(tile) { TileMode = TileMode.Tile, Stretch = Stretch.Fill };
            }
            host.ScalingChanged += OnScalingChanged;
            OnScalingChanged(null, EventArgs.Empty);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            if (host != null) host.ScalingChanged -= OnScalingChanged;
            host = null;
            brush = null;
            tile?.Dispose();
            tile = null;
            base.OnDetachedFromVisualTree(e);
        }

        static WriteableBitmap CreateTile(string identifier) {
            const int size = ScreenMarkCodec.TileSize;
            var data = ScreenMarkCodec.Encode(identifier);
            var result = new WriteableBitmap(new(size, size), new(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var buffer = result.Lock();
            for (int y = 0; y < size; y++) {
                Marshal.Copy(data, y * size * 4, buffer.Address + y * buffer.RowBytes, size * 4);
            }
            return result;
        }

        // 模板中的水印位于 UiScale 之外；跨屏时按实际 DPI 保持编码像素与物理像素一一对应。
        void OnScalingChanged(object? sender, EventArgs e) {
            if (tile == null || host == null) return;
            side = ScreenMarkCodec.TileSize / host.RenderScaling;
            if (brush != null) brush.DestinationRect = new(0, 0, side, side, RelativeUnit.Absolute);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context) {
            if (brush != null) {
                context.FillRectangle(brush, new Rect(Bounds.Size));
                return;
            }
            // 悬浮窗直接与目标像素做 SourceAtop 混合，保留透明区域的点击穿透。
            // ImageBrush 会在透明的中间位图上做混合，导致水印也被完全清除。
            if (tile == null || side <= 0) return;
            for (double y = 0; y < Bounds.Height; y += side) {
                for (double x = 0; x < Bounds.Width; x += side) {
                    context.DrawImage(tile, new Rect(x, y, side, side));
                }
            }
        }
    }
}
