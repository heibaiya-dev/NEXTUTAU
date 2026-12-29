using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// Drawing pitch with the pen tool in the piano roll, which shows the whole track around the open part.
    /// </summary>
    public class PianoRollPitchDrawTest {
        // Opens the piano roll on the first of two parts on one track, as double-clicking it in the main window does.
        static void WithPianoRoll(Action<Window, NotesViewModel, Control, UVoicePart> test,
                [CallerMemberName] string name = "") => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
            HeadlessUi.Errors.Clear();
            var preferences = Core.Util.Preferences.Default;
            var preRender = preferences.PreRender;
            var tool = preferences.EditTool;
            int previousBase = tool.BaseTool;
            bool previousOverwrite = tool.OverwritePitch;
            // The test track has no singer to render with.
            preferences.PreRender = false;
            var project = document.Project;
            var model = new PianoRollViewModel { PlaybackViewModel = new PlaybackViewModel() };
            var pianoRoll = new PianoRoll(model);
            var window = new Window { Width = 1280, Height = 800, Content = pianoRoll };
            try {
                window.Show();
                pianoRoll.InitializePianoRollWindowAsync();
                var part = new UVoicePart { trackNo = 0, position = 0, Duration = 1920 };
                part.notes.Add(project.CreateNote(60, 0, 960));
                var other = new UVoicePart { trackNo = 0, position = 3840, Duration = 1920 };
                other.notes.Add(project.CreateNote(64, 0, 960));
                document.StartUndoGroup();
                document.ExecuteCmd(new AddPartCommand(project, part));
                document.ExecuteCmd(new AddPartCommand(project, other));
                document.EndUndoGroup();
                document.ExecuteCmd(new LoadPartNotification(part, project, 0));
                pianoRoll.AttachExpressions();
                var notesVm = model.NotesViewModel;
                notesVm.TrackOffset = notesVm.TrackCount - 1 - 70;
                notesVm.TickWidth = 0.2;
                // The gap between the parts is in view.
                notesVm.TickOffset = notesVm.ClampTickOffset(2400);
                tool.BaseTool = 3; // EditTools.DrawPitchTool
                tool.OverwritePitch = false;
                HeadlessUi.Flush();
                var canvas = pianoRoll.GetVisualDescendants().OfType<Control>().Single(c => c.GetType().Name == "NotesCanvas");
                // Only what the test does counts, not opening the piano roll outside the main window.
                HeadlessUi.Errors.Clear();
                test(window, notesVm, canvas, part);
                var errors = HeadlessUi.Errors.Snapshot();
                Assert.True(errors.Count == 0, "Errors reported:\n" + string.Join("\n", errors));
            } finally {
                HeadlessUi.Flush();
                HeadlessUi.SaveScreenshot(window, $"{nameof(PianoRollPitchDrawTest)}-{name}");
                window.Close();
                pianoRoll.Dispose();
                // Leave no unsaved edits behind for later tests, which share DocManager.
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                tool.BaseTool = previousBase;
                tool.OverwritePitch = previousOverwrite;
                preferences.PreRender = preRender;
            }
        });

        // Inspect the preview while the left button is still held, before the phrases are rebuilt.
        static void Stroke(Window window, Control canvas, Point from, Point to, Action<Polyline> duringDrag, Point? via = null) {
            var a = canvas.TranslatePoint(from, window)!.Value;
            var b = canvas.TranslatePoint(to, window)!.Value;
            var line = canvas.FindAncestorOfType<PianoRoll>()!.FindControl<Polyline>("PitchPreviewLine")!;
            window.MouseDown(a, MouseButton.Left);
            try {
                if (via is Point turn) {
                    a = canvas.TranslatePoint(turn, window)!.Value;
                    window.MouseMove(a, RawInputModifiers.LeftMouseButton);
                }
                for (int i = 1; i <= 12; i++) {
                    window.MouseMove(a + (b - a) * (i / 12.0), RawInputModifiers.LeftMouseButton);
                }
                HeadlessUi.Flush();
                duringDrag(line);
            } finally {
                window.MouseUp(b, MouseButton.Left);
                HeadlessUi.Flush();
            }
            Assert.False(line.IsVisible);
            Assert.Empty(line.Points);
            Assert.NotNull(line.StrokeDashArray);
        }

        [Fact]
        public void CurveAnchorsEditOnlyThePrimaryLaneAndUndoOncePerGesture() => WithPianoRoll((window, notes, canvas, part) => {
            var roll = canvas.FindAncestorOfType<PianoRoll>()!;
            notes.TickOffset = notes.ClampTickOffset(0);
            notes.ShowExpressions = true;
            notes.PrimaryKey = Core.Format.Ustx.BREC;
            HeadlessUi.Flush();
            var tool = roll.FindControl<ListBoxItem>("CurveAnchorTool")!;
            Assert.True(tool.IsEffectivelyVisible);
            var button = tool.TranslatePoint(new Rect(tool.Bounds.Size).Center, window)!.Value;
            window.MouseDown(button, MouseButton.Left);
            window.MouseUp(button, MouseButton.Left);
            HeadlessUi.Flush();
            var lane = roll.GetVisualDescendants().OfType<ExpressionCanvas>().Single(c => c.ShowAnchors);
            Point At(int tick, int value) => lane.TranslatePoint(new Point(notes.TickToneToPoint(tick, 0).X,
                lane.Bounds.Height * (100 - value) / 200), window)!.Value;
            void Click(int tick, int value, MouseButton mouse = MouseButton.Left) {
                window.MouseDown(At(tick, value), mouse);
                window.MouseUp(At(tick, value), mouse);
                HeadlessUi.Flush();
            }
            Click(2200, 40);
            Assert.Empty(part.curves);
            Click(200, 50);
            Click(800, -50);
            Click(500, 0);
            var curve = Assert.Single(part.curves);
            Assert.Equal(Core.Format.Ustx.BREC, curve.abbr);
            Assert.Equal(new[] { 200, 500, 800 }, curve.xs);
            Assert.Equal(new[] { 50, 0, -50 }, curve.ys);
            var revision = DocManager.Inst.Revision;
            window.MouseDown(At(500, 0), MouseButton.Left);
            window.MouseMove(At(700, 30), RawInputModifiers.LeftMouseButton);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.MouseUp(At(700, 30), MouseButton.Left);
            Assert.Equal(revision, DocManager.Inst.Revision);
            Assert.Equal(500, curve.xs[1]);
            window.MouseDown(At(500, 0), MouseButton.Left);
            window.MouseMove(At(550, 20), RawInputModifiers.LeftMouseButton);
            window.MouseMove(At(600, 50), RawInputModifiers.LeftMouseButton);
            HeadlessUi.Flush();
            Assert.Equal(500, curve.xs[1]);
            Assert.False(DocManager.Inst.HasOpenUndoGroup);
            window.MouseUp(At(600, 50), MouseButton.Left);
            Assert.Equal(new[] { 200, 600, 800 }, curve.xs);
            Assert.Equal(0, curve.Sample(700));
            Click(400, -40, MouseButton.Right);
            Click(600, 50, MouseButton.Right);
            Assert.Equal(new[] { 200, 800 }, curve.xs);
            DocManager.Inst.Undo();
            Assert.Equal(600, curve.xs[1]);
            DocManager.Inst.Undo();
            Assert.Equal(500, curve.xs[1]);
            Assert.Equal(0, curve.ys[1]);
            DocManager.Inst.Redo();
            Assert.Equal(600, curve.xs[1]);
        });

        [Fact]
        public void AltDragStoresTargetsWithoutPenStrokesAndDeletesWithUndo() => WithPianoRoll((window, notesVm, canvas, part) => {
            notesVm.TickOffset = notesVm.ClampTickOffset(0);
            HeadlessUi.Flush();
            Point At(int tick, double cents) => canvas.TranslatePoint(
                notesVm.TickToneToPoint(tick, 59.5 + cents / 100), window)!.Value;
            window.MouseDown(At(180, 0), MouseButton.Left, RawInputModifiers.Alt);
            window.MouseMove(At(350, 50), RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
            HeadlessUi.Flush();
            Assert.Empty(part.maskedCurves);
            window.MouseUp(At(350, 50), MouseButton.Left, RawInputModifiers.Alt);
            HeadlessUi.Flush();
            var draft = new Core.Editing.SingingSession(notesVm.Project, part, part.notes.ToArray());
            var point = Assert.Single(draft.Anchors);
            Assert.InRange(point.Tick, 345, 355);
            Assert.InRange(point.Cents, 44, 56);
            Assert.Empty(part.curves);
            window.MouseDown(At(point.Tick, point.Cents), MouseButton.Right, RawInputModifiers.Alt);
            window.MouseUp(At(point.Tick, point.Cents), MouseButton.Right, RawInputModifiers.Alt);
            HeadlessUi.Flush();
            Assert.Empty(part.maskedCurves);
            DocManager.Inst.Undo();
            Assert.Single(part.maskedCurves);
            DocManager.Inst.Undo();
            Assert.Empty(part.maskedCurves);
        });

        [Fact]
        public void StrokeOverThePartWritesTheDeviationAndUndoes() => WithPianoRoll((window, notesVm, canvas, part) => {
            notesVm.TickOffset = notesVm.ClampTickOffset(0);
            HeadlessUi.Flush();
            // From a tone above the note's (60) to a higher one: 150 cents to 250 cents over the note.
            var start = notesVm.TickToneToPoint(100, 61);
            var end = notesVm.TickToneToPoint(700, 62);
            Stroke(window, canvas, start, end, line => {
                Assert.True(line.IsEffectivelyVisible);
                Assert.NotNull(line.Stroke);
                Assert.Equal(start, line.Points.First());
                Assert.Equal(end, line.Points.Last());
                HeadlessUi.SaveScreenshot(window, "PitchStrokeDuringDrag");
            });
            var curve = Assert.Single(part.curves);
            Assert.Equal(Core.Format.Ustx.PITD, curve.abbr);
            Assert.Equal(150, curve.Sample(100));
            Assert.Equal(250, curve.Sample(700));
            // Pinned back to the note's pitch just outside the stroke.
            Assert.Equal(0, curve.Sample(95));
            Assert.Equal(0, curve.Sample(705));
            DocManager.Inst.Undo();
            HeadlessUi.Flush();
            Assert.Empty(Assert.Single(part.curves).xs);
        });

        sealed class PitchEditCounter : ICmdSubscriber {
            public int Count { get; private set; }
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is SetCurveCommand { Key: Core.Format.Ustx.PITD }) Count++;
            }
        }

        [Fact]
        public void SmoothingInTheGapDoesNotSimplifyTheOpenPart() => WithPianoRoll((window, notesVm, canvas, part) => {
            Core.Util.Preferences.Default.EditTool.BaseTool = 8;
            var curve = new UCurve(notesVm.Project.expressions[Core.Format.Ustx.PITD]) {
                xs = [0, 5, 10], ys = [10, 20, 30]
            };
            part.curves.Add(curve);
            var at = canvas.TranslatePoint(notesVm.TickToneToPoint(2600, 61), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            HeadlessUi.Flush();
            Assert.Equal(new[] { 0, 5, 10 }, curve.xs);
        });

        [Fact]
        public void SmoothingUpdatesOncePerPointerSampleAndUndoesAsOneStroke() => WithPianoRoll((window, notesVm, canvas, part) => {
            notesVm.TickOffset = notesVm.ClampTickOffset(0);
            Core.Util.Preferences.Default.EditTool.BaseTool = 8; // PitchSmoothenTool
            var curve = new UCurve(notesVm.Project.expressions[Core.Format.Ustx.PITD]);
            curve.Set(500, 700, 500, 700);
            curve.breaks.Add(800);
            part.curves.Add(curve);
            var before = curve.Clone();
            HeadlessUi.Flush();
            Point At(int tick) => canvas.TranslatePoint(notesVm.TickToneToPoint(tick, 61), window)!.Value;
            var doc = DocManager.Inst;
            var edits = new PitchEditCounter();
            doc.AddSubscriber(edits);
            try {
                window.MouseDown(At(500), MouseButton.Left);
                Assert.Equal(100, curve.Sample(500));
                Assert.Equal(1, edits.Count);
                window.MouseMove(At(525), RawInputModifiers.LeftMouseButton);
                Assert.Equal(57, curve.Sample(485));
                Assert.Equal(2, edits.Count);
                window.MouseMove(At(500), RawInputModifiers.LeftMouseButton);
                Assert.InRange(curve.Sample(500), 1, 99);
                Assert.Equal(3, edits.Count);
            } finally {
                window.MouseUp(At(500), MouseButton.Left);
                doc.RemoveSubscriber(edits);
                HeadlessUi.Flush();
            }
            var after = curve.Clone();
            Assert.Equal(before.breaks, after.breaks);
            doc.Undo();
            Assert.Equal(before.xs, curve.xs);
            Assert.Equal(before.ys, curve.ys);
            Assert.Equal(before.breaks, curve.breaks);
            doc.Redo();
            Assert.Equal(after.xs, curve.xs);
            Assert.Equal(after.ys, curve.ys);
            Assert.Equal(after.breaks, curve.breaks);
        });

        [Fact]
        public void UndoAndRedoCannotChangeAnActiveOverrideStroke() => WithPianoRoll((_, _, _, part) => {
            var doc = DocManager.Inst;
            void Draw(int tick) => doc.ExecuteCmd(new SetMaskedCurveCommand(
                part, Core.Format.Ustx.PITO, tick, 6000, tick + 50, 6200, withinPart: true));
            int[] Runs() => Assert.Single(part.maskedCurves).runs.Select(r => r.x).ToArray();

            doc.StartUndoGroup(deferValidate: true);
            Draw(0);
            doc.EndUndoGroup();
            doc.StartUndoGroup(deferValidate: true);
            doc.Undo(); // No pending sample yet.
            Assert.Empty(part.maskedCurves);
            doc.Redo();
            Assert.Equal(new[] { 0 }, Runs());
            Draw(200);
            doc.Undo(); // The previous run must stay until the stroke ends.
            Assert.Equal(new[] { 0, 200 }, Runs());
            doc.EndUndoGroup();
            doc.Undo();
            Assert.Equal(new[] { 0 }, Runs());

            doc.StartUndoGroup(deferValidate: true);
            Draw(100);
            doc.Redo();
            Assert.Equal(new[] { 0, 100 }, Runs());
            doc.RollBackUndoGroup();
            doc.EndUndoGroup();
            Assert.Equal(new[] { 0 }, Runs());
            doc.Redo();
            Assert.Equal(new[] { 0, 200 }, Runs());
        });

        [Fact]
        public void LongOverrideStrokePreservesOtherRunsAndRedoes() => WithPianoRoll((window, notesVm, canvas, part) => {
            notesVm.TickOffset = notesVm.ClampTickOffset(0);
            var track = notesVm.Project.tracks[part.trackNo];
            track.RendererSettings.renderer = Core.Render.Renderers.CLASSIC;
            var graph = Core.ExpressionGraph.ExpressionGraphEdits.CreateDefault("g", "G", track.RendererSettings.renderer);
            notesVm.Project.expressionGraphs = [graph];
            track.ExpressionGraph = graph.id;
            part.Duration = 260000;
            var original = new UMaskedCurve(Core.Format.Ustx.PITO);
            original.runs.Add(new UMaskedRun { x = 0, ys = Enumerable.Repeat(6000f, 50000).ToArray() });
            original.runs.Add(new UMaskedRun { x = 255000, ys = [6133f] });
            part.maskedCurves.Add(original);
            HeadlessUi.Flush();
            var start = notesVm.TickToneToPoint(100, 61);
            var end = notesVm.TickToneToPoint(700, 62);
            Stroke(window, canvas, start, end, line => {
                Assert.True(line.IsEffectivelyVisible);
                Assert.Equal(end, line.Points.Last());
                Assert.Equal(6250f, original.runs[0].ys[140]);
            });
            var curve = Assert.Single(part.maskedCurves);
            Assert.Equal(2, curve.runs.Count);
            Assert.Equal(6150f, curve.runs[0].ys[20]);
            Assert.Equal(6250f, curve.runs[0].ys[140]);
            Assert.Equal(6000f, curve.runs[0].ys[141]);
            Assert.Equal(6133f, curve.runs[1].ys[0]);
            var drawn = curve.runs[0].ys.ToArray();
            DocManager.Inst.Undo();
            Assert.Equal(Enumerable.Repeat(6000f, 50000), Assert.Single(part.maskedCurves).runs[0].ys);
            DocManager.Inst.Redo();
            Assert.Equal(drawn, Assert.Single(part.maskedCurves).runs[0].ys);
        });

        [Theory]
        [InlineData(Core.Format.Ustx.PITD)]
        [InlineData(Core.Format.Ustx.PITO)]
        [InlineData(Core.DiffSinger.DiffSingerUtils.VPIT)]
        public void DoublingBackReplacesOnlyTheRetracedPitch(string target) => WithPianoRoll((window, notesVm, canvas, part) => {
            notesVm.TickOffset = notesVm.ClampTickOffset(0);
            if (target == Core.Format.Ustx.PITO) {
                var track = notesVm.Project.tracks[part.trackNo];
                track.RendererSettings.renderer = Core.Render.Renderers.CLASSIC;
                var graph = Core.ExpressionGraph.ExpressionGraphEdits.CreateDefault("g", "G", track.RendererSettings.renderer);
                notesVm.Project.expressionGraphs = [graph];
                track.ExpressionGraph = graph.id;
            } else if (target == Core.DiffSinger.DiffSingerUtils.VPIT) {
                Core.Util.Preferences.Default.EditTool.BaseTool = 10;
            } else {
                Core.Util.Preferences.Default.EditTool.OverwritePitch = true;
            }
            HeadlessUi.Flush();
            var start = notesVm.TickToneToPoint(100, 61);
            var turn = notesVm.TickToneToPoint(700, 61);
            var end = notesVm.TickToneToPoint(400, 63);
            Stroke(window, canvas, start, end, line => {
                Assert.True(line.IsEffectivelyVisible);
                Assert.Equal(start, line.Points.First());
                Assert.Equal(turn, line.Points.Last());
                Assert.Contains(notesVm.TickToneToPoint(250, 61), line.Points);
                Assert.Equal(end, Assert.Single(line.Points, p => p.X == end.X));
            }, via: turn);
            if (target == Core.Format.Ustx.PITO) {
                var curve = Assert.Single(part.maskedCurves);
                Assert.True(curve.TrySample(400, out var pitch));
                Assert.Equal(6350, pitch);
            } else {
                var curve = Assert.Single(part.curves);
                Assert.Equal(target, curve.abbr);
                Assert.Equal(350, curve.Sample(400));
                Assert.Equal(150, curve.Sample(700));
            }
        });

        [Fact]
        public void DeviationStrokeMatchesIndividualLinesAndRestoresBreaks() => WithPianoRoll((_, vm, _, part) => {
            var doc = DocManager.Inst;
            const string key = Core.Format.Ustx.PITD;
            var descriptor = vm.Project.expressions[key];
            descriptor.min = -90;
            descriptor.max = 120;
            vm.Project.tracks[part.trackNo].ExpressionDefaultOverrides = new() { [key] = -33.75f };
            var curve = new UCurve(descriptor) {
                xs = [15, 20, 25, 80, 1700], ys = [10, 20, 30, 15, 60], breaks = [35, 900],
            };
            var original = curve.Clone();
            part.curves.Add(curve);
            var reference = new UVoicePart { Duration = part.Duration, curves = [curve.Clone()] };
            var individual = new UCommandGroup("command.pitch.draw", true);
            void Check(UCurve expected) {
                Assert.Equal(expected.xs, curve.xs);
                Assert.Equal(expected.ys, curve.ys);
                Assert.Equal(expected.breaks, curve.breaks);
            }
            void Line(int x, int y, int lastX, int lastY) {
                var command = new SetCurveCommand(vm.Project, reference, key, x, y, lastX, lastY, withinPart: true);
                individual.Commands.Add(command);
                command.Execute();
                doc.DrawPitchDeviation(part, x, y, lastX, lastY);
                Check(reference.curves[0]);
            }

            doc.StartUndoGroup(deferValidate: true);
            doc.DrawPitchDeviation(part, -10, 100, -20, 100);
            doc.EndUndoGroup();
            Check(original); // No simplification outside the part.

            doc.StartUndoGroup(deferValidate: true);
            Line(0, -900, 0, -900);
            Assert.Equal(-34, curve.Sample(-5));
            Line(77, 140, 0, -900);
            Line(31, 10, 77, 140);
            Line(-10, 70, 31, 10);
            Line(1927, 45, 1880, 25);
            Line(1890, -50, 1927, 45);
            Assert.Equal(new[] { 900 }, curve.breaks);
            doc.EndUndoGroup();
            individual.Merge();
            Check(reference.curves[0]);
            doc.Undo();
            Check(original);
            doc.Redo();
            Check(reference.curves[0]);
        });

        [Theory]
        [InlineData(Key.Z, PhysicalKey.Z)]
        [InlineData(Key.Y, PhysicalKey.Y)]
        public void HistoryShortcutsDoNotReplaceAnActiveSmoothingStroke(Key key, PhysicalKey physicalKey)
                => WithPianoRoll((window, vm, canvas, part) => {
            var doc = DocManager.Inst;
            void Edit(int value) {
                doc.StartUndoGroup();
                doc.ExecuteCmd(new SetCurveCommand(vm.Project, part, Core.Format.Ustx.PITD, 500, value, 500, value));
                doc.EndUndoGroup();
            }
            Edit(700);
            if (key == Key.Y) {
                Edit(350);
                doc.Undo();
            }
            var curve = Assert.Single(part.curves);
            Assert.Equal(700, curve.Sample(500));
            vm.TickOffset = vm.ClampTickOffset(0);
            Core.Util.Preferences.Default.EditTool.BaseTool = 8;
            canvas.FindAncestorOfType<PianoRoll>()!.Focus();
            HeadlessUi.Flush();
            var at = canvas.TranslatePoint(vm.TickToneToPoint(500, 61), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            try {
                Assert.Equal(100, curve.Sample(500));
                window.KeyPress(key, RawInputModifiers.Control, physicalKey, null);
                Assert.Equal(100, curve.Sample(500));
            } finally {
                window.MouseUp(at, MouseButton.Left);
            }
            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
            Assert.Equal(700, curve.Sample(500));
            window.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, null);
            Assert.Equal(100, curve.Sample(500));
        });

        [Fact]
        public void CancelledDeviationStrokeKeepsUndoAndRedoHistory() => WithPianoRoll((_, vm, _, part) => {
            var doc = DocManager.Inst;
            var curve = new UCurve(vm.Project.expressions[Core.Format.Ustx.PITD]);
            part.curves.Add(curve);
            void Draw(int value) {
                doc.DrawPitchDeviation(part, 100, value, 100, value);
                doc.DrawPitchDeviation(part, 200, value, 100, value);
            }
            doc.StartUndoGroup(deferValidate: true);
            Draw(10);
            doc.EndUndoGroup();
            doc.StartUndoGroup(deferValidate: true);
            Draw(20);
            doc.Undo();
            Assert.Equal(20, curve.Sample(100));
            doc.RollBackUndoGroup();
            Assert.Equal(10, curve.Sample(100));
            Draw(30);
            doc.EndUndoGroup();
            doc.Undo();
            Assert.Equal(10, curve.Sample(100));
            doc.StartUndoGroup(deferValidate: true);
            Draw(40);
            doc.Redo();
            Assert.Equal(40, curve.Sample(100));
            doc.RollBackUndoGroup();
            doc.EndUndoGroup();
            Assert.Equal(10, curve.Sample(100));
            doc.Redo();
            Assert.Equal(30, curve.Sample(100));
        });

        [Fact]
        public void StrokeBetweenThePartsIsIgnoredAndTheNextStrokeStillWorks() => WithPianoRoll((window, notesVm, canvas, part) => {
            // The piano roll shows the track around the open part, where a curve has no effect.
            // Merging such a stroke used to throw, which left the undo group open for good.
            Stroke(window, canvas, notesVm.TickToneToPoint(2400, 61), notesVm.TickToneToPoint(3000, 62),
                line => Assert.Empty(line.Points));
            Assert.Empty(part.curves);
            // A stroke crossing the end of the part is cut to it.
            Stroke(window, canvas, notesVm.TickToneToPoint(1800, 61), notesVm.TickToneToPoint(2300, 62), line => {
                Assert.True(line.IsEffectivelyVisible);
                Assert.Equal(notesVm.TickToneToPoint(part.Duration, 0).X, line.Points.Last().X);
            });
            var curve = Assert.Single(part.curves);
            Assert.Equal(150, curve.Sample(1800));
            Assert.Equal(0, curve.Sample(1795));
            Assert.Equal(0, curve.Sample(1925));
        });
    }
}
