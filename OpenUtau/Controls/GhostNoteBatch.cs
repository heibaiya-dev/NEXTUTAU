using System;
using System.Buffers;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;

namespace OpenUtau.App.Controls {
    /// <summary>一次提交跨轨音符。渲染线程只读本帧快照，按原始顺序叠加半透明色。</summary>
    sealed class GhostNoteBatch(Rect bounds) : ICustomDrawOperation {
        readonly record struct Strip(Rect Rect, IImmutableBrush Brush);
        Strip[]? strips;
        int count;

        public Rect Bounds => bounds;
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

        public void Add(Rect rect, IImmutableBrush brush) {
            if (!bounds.Intersects(rect)) return;
            strips ??= ArrayPool<Strip>.Shared.Rent(128);
            if (count == strips.Length) {
                var larger = ArrayPool<Strip>.Shared.Rent(count * 2);
                strips.CopyTo(larger, 0);
                ArrayPool<Strip>.Shared.Return(strips, clearArray: true);
                strips = larger;
            }
            strips[count++] = new Strip(rect, brush);
        }

        public void Render(ImmediateDrawingContext context) {
            foreach (var strip in strips.AsSpan(0, count)) {
                context.DrawRectangle(strip.Brush, null, strip.Rect, 2, 2);
            }
        }

        public void Dispose() {
            if (strips == null) return;
            ArrayPool<Strip>.Shared.Return(strips, clearArray: true);
            strips = null;
            count = 0;
        }
    }
}
