using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Controls {
    /// <summary>音高笔的 Alt 手势使用与演唱面板相同的草稿和坐标。按下时抓快照，松开后才更新工程。</summary>
    partial class NotesCanvas {
        private readonly List<SingingTarget> singingTargets = [];
        private sealed record SingingDrag(SingingSession Session, UNote Note, IPointer Pointer, Vector Offset);
        private SingingDrag? singingDrag;
        internal bool IsSingingDrag => singingDrag != null;

        private static Point TargetPoint(NotesViewModel vm, SingingTarget target) =>
            vm.TickToneToPoint(target.Tick, target.Note.AdjustedTone + target.Cents / 100d - .5);

        internal void BeginSingingDrag(NotesViewModel vm, PointerPoint pressed) {
            if (Part == null || vm.Part != Part || IsSingingDrag || DocManager.Inst.HasOpenUndoGroup ||
                TickWidth <= 0 || TrackHeight <= 0) return;
            int tick = vm.PointToTick(pressed.Position);
            double span = 9 / TickWidth + 1;
            SingingTarget.Collect(Part, tick - span, tick + span, singingTargets);
            SingingTarget? hit = null;
            double distance = 81;
            foreach (var candidate in singingTargets) {
                Vector d = TargetPoint(vm, candidate) - pressed.Position;
                double squared = d.X * d.X + d.Y * d.Y;
                if (squared > distance) continue;
                hit = candidate;
                distance = squared;
            }
            bool remove = pressed.Properties.IsRightButtonPressed;
            if (remove && hit == null) return;
            UNote? owner = hit?.Note;
            if (owner == null) {
                foreach (var note in NoteRangeIndex.For(Part).Candidates(tick, tick + 1)) {
                    if (note.position > tick || tick >= note.End) continue;
                    if (owner != null) return;
                    owner = note;
                }
            }
            if (owner == null) return;
            SingingSession session;
            try {
                session = new SingingSession(vm.Project, Part, [owner]);
            } catch (ArgumentException) {
                // 重叠或失效音符不接受快捷手势，也不能回退成手绘或橡皮擦。
                return;
            }
            Vector offset = default;
            if (hit is { } target) {
                int relative = target.Tick - owner.position;
                for (int i = 0; i < session.Anchors.Count; i++)
                    if (session.Anchors[i].Tick == relative) { session.SelectAnchor(i); break; }
                if (session.SelectedAnchor < 0) return;
                if (remove) {
                    session.DeleteAnchor();
                    if (session.Apply().Ok) vm.ShowPitch = vm.ShowFinalPitch = true;
                    CoalescedInvalidate.Request(this);
                    return;
                }
                offset = TargetPoint(vm, target) - pressed.Position;
            } else {
                int cents = (int)Math.Round((vm.PointToToneDouble(pressed.Position) - owner.AdjustedTone) * 100);
                if (Math.Abs(cents) > 1200) return;
                session.AddAnchor(tick - owner.position, cents);
                if (session.SelectedAnchor < 0) return;
                var added = session.Anchors[session.SelectedAnchor];
                offset = vm.TickToneToPoint(owner.position + added.Tick, owner.AdjustedTone + added.Cents / 100d - .5)
                    - pressed.Position;
            }
            singingDrag = new(session, owner, pressed.Pointer, offset);
            pressed.Pointer.Capture(this);
            CoalescedInvalidate.Request(this);
        }

        internal void MoveSingingDrag(NotesViewModel vm, IPointer pointer, Point point) {
            if (singingDrag is not { } drag || pointer != drag.Pointer) return;
            var adjusted = point + drag.Offset;
            int tick = (int)Math.Round(adjusted.X / vm.TickWidth + vm.TickOffset) - drag.Note.position;
            int cents = (int)Math.Round((vm.PointToToneDouble(adjusted) - drag.Note.AdjustedTone) * 100);
            drag.Session.MoveAnchor(tick, cents);
            CoalescedInvalidate.Request(this);
        }

        internal void EndSingingDrag(NotesViewModel vm, IPointer pointer, Point point) {
            if (singingDrag is not { } drag || pointer != drag.Pointer) return;
            try {
                if (Part == vm.Part && Part?.notes.Contains(drag.Note) == true) {
                    MoveSingingDrag(vm, pointer, point);
                    if (drag.Session.HasChanges && drag.Session.Apply().Ok)
                        vm.ShowPitch = vm.ShowFinalPitch = true;
                }
            } finally {
                CancelSingingDrag();
            }
        }

        internal void CancelSingingDrag() {
            if (singingDrag is not { } drag) return;
            singingDrag = null;
            if (drag.Pointer.Captured == this) drag.Pointer.Capture(null);
            CoalescedInvalidate.Request(this);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
            if (singingDrag?.Pointer == e.Pointer) CancelSingingDrag();
            base.OnPointerCaptureLost(e);
        }

        private void RenderSingingTargets(NotesViewModel vm, DrawingContext context, double left, double right) {
            if (Part == null) return;
            SingingTarget.Collect(Part, left, right, singingTargets);
            var pen = ThemeManager.AccentPen1Thickness2;
            foreach (var target in singingTargets) {
                if (target.Note == singingDrag?.Note) continue;
                context.DrawEllipse(ThemeManager.NoteBrushPressed, pen, TargetPoint(vm, target), 3.5, 3.5);
            }
            if (singingDrag is not { } drag) return;
            var session = drag.Session;
            var note = drag.Note;
            var geometry = new StreamGeometry();
            using (var path = geometry.Open()) {
                bool first = true;
                foreach (var frame in session.Preview().Points) {
                    var point = vm.TickToneToPoint(note.position + frame.Tick, note.AdjustedTone + frame.Guided / 100d - .5);
                    if (first) path.BeginFigure(point, false);
                    else path.LineTo(point);
                    first = false;
                }
                if (!first) path.EndFigure(false);
            }
            context.DrawGeometry(null, ThemeManager.AccentPen2Thickness2, geometry);
            for (int i = 0; i < session.Anchors.Count; i++) {
                var anchor = session.Anchors[i];
                var point = vm.TickToneToPoint(note.position + anchor.Tick, note.AdjustedTone + anchor.Cents / 100d - .5);
                double radius = i == session.SelectedAnchor ? 5 : 3.5;
                context.DrawEllipse(ThemeManager.NoteBrushPressed, pen, point, radius, radius);
            }
        }
    }
}
