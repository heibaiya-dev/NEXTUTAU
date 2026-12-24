using System.Collections.Generic;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    public class NoteTuningTest {
        sealed class TuningEdits : ICmdSubscriber {
            public readonly List<ChangeNoteTuningCommand> Commands = new();
            public void OnNext(UCommand cmd, bool isUndo) {
                if (!isUndo && cmd is ChangeNoteTuningCommand tuning) Commands.Add(tuning);
            }
        }

        [Fact]
        public void SliderBatchesEachChangeAndRestoresMixedTuningsInOneUndo() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var project = Core.Format.Ustx.Create();
            var part = new UVoicePart { Duration = 1920 };
            var notes = Enumerable.Range(0, 4).Select(i => project.CreateNote(60, i * 240, 240)).ToArray();
            part.notes.UnionWith(notes);
            project.parts.Add(part);
            notes[0].tuning = 12;
            notes[1].tuning = -8;
            var edits = new TuningEdits();
            var pressed = NotePropertiesViewModel.PanelControlPressed;
            try {
                doc.ExecuteCmd(new LoadProjectNotification(project));
                using var vm = new NotesViewModel { Part = part };
                using var panel = new NotePropertiesViewModel { Notes = vm };
                panel.LoadPart(part);
                doc.AddSubscriber(edits);
                vm.SelectNote(notes[3]);
                doc.StartUndoGroup("command.property.reset");
                NotePropertiesViewModel.PanelControlPressed = true;
                panel.Tuning = 42; // The control and note may temporarily disagree.
                panel.SetNoteParams("Tuning", null);
                NotePropertiesViewModel.PanelControlPressed = false;
                doc.EndUndoGroup();
                Assert.Equal(0, panel.Tuning);
                Assert.Empty(edits.Commands);

                vm.SelectNote(notes[0]);
                vm.SelectNote(notes[1], false);
                vm.SelectNote(notes[2], false);
                doc.StartUndoGroup("command.property.edit");
                NotePropertiesViewModel.PanelControlPressed = true;
                panel.SetNoteParams("Tuning", 12f);
                Assert.Single(edits.Commands);
                Assert.Equal(new[] { 12, 12, 12, 0 }, notes.Select(n => n.tuning));
                panel.SetNoteParams("Tuning", -15f);
                panel.SetNoteParams("Tuning", -15f); // Pointer release repeats the last value.
                NotePropertiesViewModel.PanelControlPressed = false;
                doc.EndUndoGroup();
                Assert.Equal(2, edits.Commands.Count);
                Assert.Equal(new[] { -15, -15, -15, 0 }, notes.Select(n => n.tuning));
                doc.Undo();
                Assert.Equal(new[] { 12, -8, 0, 0 }, notes.Select(n => n.tuning));
                doc.Redo();
                Assert.Equal(new[] { -15, -15, -15, 0 }, notes.Select(n => n.tuning));
            } finally {
                doc.RemoveSubscriber(edits);
                NotePropertiesViewModel.PanelControlPressed = pressed;
                doc.ExecuteCmd(new LoadProjectNotification(previous));
            }
        });
    }
}
