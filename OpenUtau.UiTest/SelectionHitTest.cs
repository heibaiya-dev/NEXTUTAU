using System.Linq;
using Avalonia;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class SelectionHitTest {
        [Fact]
        public void PitchAndVibratoLocksUseCommittedSelection() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = DocManager.Inst.Project;
            var part = new UVoicePart { Duration = 1920 };
            var notes = Enumerable.Range(0, 3).Select(i => project.CreateNote(60, i * 480, 480)).ToArray();
            part.notes.UnionWith(notes);
            foreach (var note in notes) {
                note.PositionMs = project.timeAxis.TickPosToMsPos(note.position);
            }
            var first = notes[0];
            first.pitch.data.Clear();
            first.pitch.AddPoint(new PitchPoint(0, 0));
            first.pitch.AddPoint(new PitchPoint(100, 0));
            var prefs = Preferences.Default;
            var saved = (prefs.LockUnselectedNotesPitch, prefs.LockUnselectedNotesVibrato, prefs.ShowPitch, prefs.ShowVibrato);
            try {
                prefs.LockUnselectedNotesPitch = prefs.LockUnselectedNotesVibrato = true;
                prefs.ShowPitch = prefs.ShowVibrato = true;
                using var vm = new NotesViewModel { Part = part, Bounds = new Rect(0, 0, 800, 480), TickWidth = 0.5, TrackHeight = 20 };
                var pitch = vm.TickToneToPoint(0, first.AdjustedTone - 0.5);
                var toggle = vm.TickToneToPoint(first.vibrato.GetToggle(first)) - new Point(10, 0);
                void Check(bool canEditPitch, bool canEditVibrato) {
                    Assert.Equal(canEditPitch, vm.HitTest.HitTestPitchPoint(pitch).OnPoint);
                    Assert.Equal(canEditVibrato, vm.HitTest.HitTestVibrato(toggle).hitToggle);
                }
                Check(true, true);
                vm.Selection.Select(notes[1]);
                Check(false, false);
                vm.Selection.Add(notes[2]);
                Check(false, false);
                vm.Selection.SetTemporarySelection(new[] { first });
                Check(false, false);
                vm.Selection.CommitTemporarySelection();
                Check(true, true);
                vm.Selection.Remove(first);
                Check(false, false);
                prefs.LockUnselectedNotesPitch = false;
                Check(true, false);
                prefs.LockUnselectedNotesVibrato = false;
                Check(true, true);
            } finally {
                (prefs.LockUnselectedNotesPitch, prefs.LockUnselectedNotesVibrato, prefs.ShowPitch, prefs.ShowVibrato) = saved;
            }
        });

        [Fact]
        public void MembershipFollowsEditsAndKeyboardSelection() => HeadlessUi.Run(() => {
            var notes = Enumerable.Range(0, 6).Select(i => new UNote { position = i * 100 }).ToArray();
            for (int i = 1; i < notes.Length; ++i) {
                notes[i - 1].Next = notes[i];
                notes[i].Prev = notes[i - 1];
            }
            var selection = new NoteSelectionViewModel();
            void Check(params int[] expected) {
                Assert.Equal(expected, Enumerable.Range(0, notes.Length).Where(i => selection.ContainsForHitTest(notes[i])));
            }
            selection.Select(notes[1..3]);
            Check(1, 2);
            selection.Select(notes[2..4]);
            Check(2, 3);
            selection.Resize(1);
            Check(2, 3, 4);
            selection.Resize(-1);
            Check(2, 3);
            selection.SelectToStart();
            Check(0, 1, 2, 3);
            selection.SelectToEnd();
            Check(0, 1, 2, 3, 4, 5);
            selection.Remove(notes[1..4]);
            Check(0, 4, 5);
            // A moving note can cross its neighbours without a selection event.
            notes[0].position = 800;
            Check(0, 4, 5);
            Assert.False(selection.ContainsForHitTest(new UNote { position = 800 }));
            selection.SelectNone();
            Check();
        });
    }
}
