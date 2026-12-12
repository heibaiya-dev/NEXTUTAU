using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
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
                // Leave no unsaved edits behind for later tests, which share DocManager.
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                tool.BaseTool = previousBase;
                tool.OverwritePitch = previousOverwrite;
                preferences.PreRender = preRender;
            }
        });

        // Drags with the left button from one canvas point to another, as drawing a pitch line does.
        static void Stroke(Window window, NotesViewModel notesVm, Control canvas, Point from, Point to) {
            var a = canvas.TranslatePoint(from, window)!.Value;
            var b = canvas.TranslatePoint(to, window)!.Value;
            window.MouseDown(a, MouseButton.Left);
            for (int i = 1; i <= 12; i++) {
                window.MouseMove(a + (b - a) * (i / 12.0), RawInputModifiers.LeftMouseButton);
            }
            window.MouseUp(b, MouseButton.Left);
            HeadlessUi.Flush();
        }

        [Fact]
        public void StrokeOverThePartWritesTheDeviationAndUndoes() => WithPianoRoll((window, notesVm, canvas, part) => {
            notesVm.TickOffset = notesVm.ClampTickOffset(0);
            HeadlessUi.Flush();
            // From a tone above the note's (60) to a higher one: 150 cents to 250 cents over the note.
            Stroke(window, notesVm, canvas, notesVm.TickToneToPoint(100, 61), notesVm.TickToneToPoint(700, 62));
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

        [Fact]
        public void StrokeBetweenThePartsIsIgnoredAndTheNextStrokeStillWorks() => WithPianoRoll((window, notesVm, canvas, part) => {
            // The piano roll shows the track around the open part, where a curve has no effect.
            // Merging such a stroke used to throw, which left the undo group open for good.
            Stroke(window, notesVm, canvas, notesVm.TickToneToPoint(2400, 61), notesVm.TickToneToPoint(3000, 62));
            Assert.Empty(part.curves);
            // A stroke crossing the end of the part is cut to it.
            Stroke(window, notesVm, canvas, notesVm.TickToneToPoint(1800, 61), notesVm.TickToneToPoint(2300, 62));
            var curve = Assert.Single(part.curves);
            Assert.Equal(150, curve.Sample(1800));
            Assert.Equal(0, curve.Sample(1795));
            Assert.Equal(0, curve.Sample(1925));
        });
    }
}
