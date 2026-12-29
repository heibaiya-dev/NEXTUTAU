using System;
using System.Linq;
using Avalonia;
using Avalonia.Input;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views {
    // Preview a single vertex without running the brush's guard-point insertion or simplification.
    sealed class CurveAnchorState : NoteEditState {
        readonly ExpressionCanvas canvas;
        readonly UVoicePart part;
        readonly UCurve? source;
        readonly UCurve preview;
        readonly int index, startTick, startValue, minTick, maxTick;
        readonly Core.Pipeline.DocRevision revision = DocManager.Inst.Revision;
        IPointer? captured;
        public override MouseButton MouseButton { get; }

        public static CurveAnchorState? Create(ExpressionCanvas canvas, PianoRollViewModel vm, IValueTip tip,
                UExpressionDescriptor descriptor, Point point, bool remove) {
            var notes = vm.NotesViewModel;
            var part = notes.Part;
            if (part == null || canvas.Bounds.Height <= 0 || notes.TickWidth <= 0 || descriptor.max <= descriptor.min) return null;
            var curve = part.curves.FirstOrDefault(c => c.abbr == descriptor.abbr);
            double tick = point.X / notes.TickWidth + notes.TickOffset;
            const double radius = 7;
            int hit = -1;
            if (curve != null) {
                int first = curve.xs.BinarySearch((int)Math.Floor(tick - radius / notes.TickWidth));
                double best = radius * radius;
                for (int i = first < 0 ? ~first : first; i < curve.xs.Count; ++i) {
                    double dx = (curve.xs[i] - tick) * notes.TickWidth;
                    if (dx > radius) break;
                    if (!part.ContainsTick(curve.xs[i])) continue;
                    double dy = canvas.Bounds.Height * (descriptor.max - curve.ys[i]) / (descriptor.max - descriptor.min) - point.Y;
                    double distance = dx * dx + dy * dy;
                    if (distance <= best) {
                        best = distance;
                        hit = i;
                    }
                }
            }
            if (hit < 0 && (remove || tick < 0 || tick > part.Duration)) return null;
            var preview = new UCurve(descriptor) {
                xs = curve == null ? [] : [.. curve.xs],
                ys = curve == null ? [] : [.. curve.ys],
                breaks = curve?.breaks == null ? [] : [.. curve.breaks],
            };
            if (hit < 0) {
                int x = Math.Clamp((int)Math.Round(tick / UCurve.interval) * UCurve.interval, 0, part.Duration);
                int y = (int)Math.Round(descriptor.max - (descriptor.max - descriptor.min) * point.Y / canvas.Bounds.Height);
                hit = preview.xs.BinarySearch(x);
                if (hit < 0) {
                    hit = ~hit;
                    preview.xs.Insert(hit, x);
                    preview.ys.Insert(hit, y);
                    preview.breaks.Remove(x);
                } else {
                    preview.ys[hit] = y;
                }
            }
            return new CurveAnchorState(canvas, vm, tip, part, curve, preview, hit, remove);
        }

        CurveAnchorState(ExpressionCanvas canvas, PianoRollViewModel vm, IValueTip tip, UVoicePart part,
                UCurve? source, UCurve preview, int index, bool remove) : base(canvas, vm, tip) {
            this.canvas = canvas;
            this.part = part;
            this.source = source;
            this.preview = preview;
            this.index = index;
            MouseButton = remove ? MouseButton.Right : MouseButton.Left;
            startTick = preview.xs[index];
            startValue = preview.ys[index];
            if (remove) {
                preview.xs.RemoveAt(index);
                preview.ys.RemoveAt(index);
                if (preview.xs.Count == 0) preview.breaks.Clear();
                return;
            }
            minTick = index == 0 ? 0 : Math.Max(0, preview.xs[index - 1] + 1);
            maxTick = index + 1 == preview.xs.Count ? part.Duration : Math.Min(part.Duration, preview.xs[index + 1] - 1);
            // Do not pull an endpoint across an erased gap.
            int gap = preview.breaks.BinarySearch(startTick);
            if (gap < 0) {
                gap = ~gap;
                if (gap > 0) minTick = Math.Max(minTick, preview.breaks[gap - 1] + 1);
                if (gap < preview.breaks.Count) maxTick = Math.Min(maxTick, preview.breaks[gap] - 1);
            }
        }

        public override void Begin(IPointer pointer, Point point) {
            startPoint = point;
            captured = pointer;
            pointer.Capture(canvas);
            if (MouseButton == MouseButton.Left) valueTip.ShowValueTip();
            canvas.PreviewAnchor(preview, MouseButton == MouseButton.Left ? index : -1);
        }

        bool IsCurrent => vm.NotesViewModel.Part == part && vm.NotesViewModel.PrimaryKey == preview.abbr &&
            canvas.ShowAnchors && DocManager.Inst.Revision == revision;

        public override void Update(IPointer pointer, Point point) {
            if (!IsCurrent || MouseButton == MouseButton.Right || canvas.Bounds.Height <= 0) return;
            var d = preview.descriptor;
            var delta = point - startPoint;
            int dx = (int)Math.Round(delta.X / vm.NotesViewModel.TickWidth / UCurve.interval) * UCurve.interval;
            int dy = (int)Math.Round(delta.Y * (d.max - d.min) / canvas.Bounds.Height);
            if (minTick <= maxTick) preview.xs[index] = Math.Clamp(startTick + dx, minTick, maxTick);
            preview.ys[index] = (int)Math.Clamp(startValue - dy, d.min, d.max);
            valueTip.UpdateValueTip(preview.ys[index].ToString());
            canvas.PreviewAnchor(preview, index);
        }

        public void Cancel() {
            canvas.PreviewAnchor(null);
            valueTip.HideValueTip();
            if (captured?.Captured == canvas) captured.Capture(null);
            captured = null;
        }

        public override void End(IPointer pointer, Point point) {
            Cancel();
            if (!IsCurrent || (source != null && source.xs.SequenceEqual(preview.xs) && source.ys.SequenceEqual(preview.ys))) return;
            var doc = DocManager.Inst;
            doc.StartUndoGroup(MouseButton == MouseButton.Right ? "command.exp.reset" : "command.exp.edit");
            try {
                doc.ExecuteCmd(new MergedSetCurveCommand(doc.Project, part, preview.abbr,
                    source?.xs.ToArray() ?? [], source?.ys.ToArray() ?? [], source?.breaks?.ToArray() ?? [],
                    preview.xs.ToArray(), preview.ys.ToArray(), preview.breaks.ToArray()));
            } finally {
                doc.EndUndoGroup();
            }
        }
    }
}
