using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.ViewModels {
    public partial class CurveCopyEvent { }
    public partial class CurveSelectionEvent {
        public readonly CurveSelection selection;
        public object? Editor { get; }
        public CurveSelectionEvent(CurveSelection selection, object? editor = null) {
            this.selection = selection;
            Editor = editor;
        }
    }
    public enum CurveTools {
        CurveSelectTool,
        CurvePenTool,
        CurveLineTool,
        CurveEraserTool,
        CurveVerticalStretchTool,
        CurveHorizontalStretchTool,
        CurveVerticalShiftTool,
        CurveHorizontalShiftTool,
        CurveAnchorTool
    }

    public partial class CurveViewModel : ViewModelBase, ICmdSubscriber, IDisposable {
        readonly IDisposable selectionSubscription;
        internal NotesViewModel? Notes { get; set; }
        [Reactive] public partial int CurveToolIndex { get; set; } = 1;

        public CurveTools CurveTool => (CurveTools)CurveToolIndex;
        public bool IsSelected(string abbr) => selection.HasValue(abbr);
        private CurveSelection selection = new CurveSelection();

        public CurveViewModel() {
            DocManager.Inst.AddSubscriber(this);
            selectionSubscription = MessageBus.Current.Listen<NotesSelectionEvent>()
                .Subscribe(e => {
                    if ((Notes == null || ReferenceEquals(e.source, Notes.Selection)) && e.selectedNotes.Length > 0) {
                        ClearSelect();
                    }
                });
        }

        public void Dispose() {
            DocManager.Inst.RemoveSubscriber(this);
            selectionSubscription.Dispose();
            Notes = null;
        }

        public void Select(UExpressionDescriptor descriptor, int startTick, int endTick, UCurve? curve) {
            selection.Clear();
            int empty = (int)descriptor.CustomDefaultValue;
            var project = DocManager.Inst.Project;
            // Prefer the voice part that owns this curve when present.
            UVoicePart? part = null;
            if (curve != null) {
                part = project.parts.OfType<UVoicePart>()
                    .FirstOrDefault(p => p.curves.Contains(curve));
            }
            part ??= project.parts.OfType<UVoicePart>().FirstOrDefault();
            if (part != null && part.trackNo >= 0 && part.trackNo < project.tracks.Count) {
                empty = ExpressionDefaultResolver.GetEffectiveDefaultInt(
                    project, project.tracks[part.trackNo], descriptor.abbr);
            }
            (int x, int y) startPoint = (startTick, curve?.Sample(startTick, empty) ?? empty);
            (int x, int y) endPoint = (endTick, curve?.Sample(endTick, empty) ?? empty);
            var xs = new List<int>();
            var ys = new List<int>();
            int minTick = Math.Min(startTick, endTick);
            int maxTick = Math.Max(startTick, endTick);

            if (curve != null) {
                for (int i = 0; i < curve.xs.Count; i++) {
                    var x = curve.xs[i];
                    if (maxTick <= x) {
                        break;
                    }
                    if (minTick < x) {
                        xs.Add(x);
                        ys.Add(curve.ys[i]);
                    }
                }
            }
            selection.Add(descriptor.abbr, startPoint, endPoint, xs, ys);
            MessageBus.Current.SendMessage(new CurveSelectionEvent(selection, Notes?.Editor));
        }

        public void ClearSelect() {
            if (selection.HasValue()) {
                selection.Clear();
                MessageBus.Current.SendMessage(new CurveSelectionEvent(selection, Notes?.Editor));
            }
        }

        public void Copy(UVoicePart part) {
            if (part != null && selection.HasValue()) {
                DocManager.Inst.CurvesClipboard = selection.Clone();
                MessageBus.Current.SendMessage(new CurveCopyEvent());
            }
        }

        public void Cut(UVoicePart part) {
            if (part != null && selection.HasValue()) {
                DocManager.Inst.CurvesClipboard = selection.Clone();
                MessageBus.Current.SendMessage(new CurveCopyEvent());

                DocManager.Inst.StartUndoGroup("command.exp.reset");
                DocManager.Inst.ExecuteCmd(new PasteCurveCommand(DocManager.Inst.Project, part, selection.Abbr!,
                    selection.StartPoint.x, selection.StartPoint.y,
                    selection.EndPoint.x, selection.EndPoint.y));
                DocManager.Inst.EndUndoGroup();
            }
        }

        public void Paste(UVoicePart part, UExpressionDescriptor descriptor) {
            var paste = DocManager.Inst.CurvesClipboard;
            if (part == null || paste == null || !paste.HasValue(descriptor.abbr)) return;
            ClearSelect();

            var playPosi = Math.Max(0, DocManager.Inst.playPosTick - part.position);
            var curve = part.curves.FirstOrDefault(c => c.abbr == descriptor.abbr);
            paste.GetSelectedRange(descriptor.abbr, out var xs, out var ys);
            int diffTick = playPosi - paste.StartPoint.x;
            xs = xs.Select(x => x + diffTick).ToList();

            DocManager.Inst.StartUndoGroup("command.exp.paste");
            DocManager.Inst.ExecuteCmd(new PasteCurveCommand(DocManager.Inst.Project, part, paste.Abbr!, xs, ys));
            DocManager.Inst.EndUndoGroup();
        }

        public bool TryGetSelection(string abbr, out CurveSelection selection) {
            if (this.selection.HasValue(abbr)) {
                selection = this.selection.Clone();
                return true;
            }

            selection = new CurveSelection();
            return false;
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is UNotification notif) {
                if (cmd is LoadProjectNotification
                    || cmd is LoadPartNotification load && ReferenceEquals(load.Editor, Notes?.Editor)
                    || cmd is SelectExpressionNotification select && ReferenceEquals(select.Editor, Notes?.Editor)) {
                    ClearSelect();
                }
            }
        }
    }
}
