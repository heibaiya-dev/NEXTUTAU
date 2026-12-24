using System.Collections.Generic;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;
using Ustx = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.UiTest {
    public class PasteParamTest {
        sealed class Edits : ICmdSubscriber {
            public readonly List<UCommand> Commands = new();
            public void OnNext(UCommand cmd, bool isUndo) {
                if (!isUndo && cmd is not UNotification) Commands.Add(cmd);
            }
        }

        [Fact]
        public void PasteCyclesSourcesAndUpdatesThePanelAsOnePartEdit() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = (doc.Project, doc.NotesClipboard);
            var edits = new Edits();
            var project = Ustx.Create();
            var track = project.tracks[0];
            var part = new UVoicePart { Duration = 1920 };
            var other = new UVoicePart { Duration = 1920, position = 1920 };
            var untouched = project.CreateNote(65, 0, 240);
            other.notes.Add(untouched);
            project.parts.Add(part);
            project.parts.Add(other);
            var notes = Enumerable.Range(0, 4).Select(i => project.CreateNote(60, i * 300, 240)).ToArray();
            part.notes.UnionWith(notes);
            foreach (var note in notes) {
                note.phonemeIndexes = [0, 2];
                note.SetExpression(project, track, Ustx.VOL, [77, null, 88]);
                note.SetExpression(project, track, Ustx.BRE, [13]);
            }
            var first = project.CreateNote(63, 0, 240);
            first.pitch.data[0].X = -88;
            first.vibrato.length = 45;
            first.phonemeIndexes = [0, 1];
            first.SetExpression(project, track, Ustx.VOL, [100, 125]);
            var second = project.CreateNote(67, 300, 240);
            second.pitch.data[0].X = -67;
            second.vibrato.length = 75;
            second.phonemeIndexes = [0]; // No explicit volume, so clear it on the second target.
            var originalPitch = notes[0].pitch;
            var originalVibrato = notes[0].vibrato;
            try {
                doc.ExecuteCmd(new LoadProjectNotification(project));
                doc.NotesClipboard = [first, second];
                using var vm = new NotesViewModel { Part = part };
                using var panel = new NotePropertiesViewModel { Notes = vm };
                panel.LoadPart(part);
                vm.SelectNote(notes[0]);
                vm.SelectNote(notes[2], false);
                vm.SelectNote(notes[3], false);
                doc.AddSubscriber(edits);
                var paste = new PasteParamViewModel();
                paste.Params[0].IsSelected = false;
                paste.Apply(part, vm.Selection.ToList());
                Assert.Empty(edits.Commands);
                Assert.False(doc.HasOpenUndoGroup);
                paste.Params[0].IsSelected = true;
                paste.Params[1].IsSelected = true;
                paste.Params.Single(p => p.Abbr == Ustx.VOL).IsSelected = true;
                var deleted = project.CreateNote(60, 0, 240);
                var selected = vm.Selection.ToList();
                selected.Insert(1, deleted);
                paste.Apply(part, [deleted]);
                Assert.Empty(edits.Commands);
                untouched.duration = 1; // Full validation would normalize this other part to 10.
                paste.Apply(part, selected);
                var command = Assert.IsType<PasteNoteParametersCommand>(Assert.Single(edits.Commands));
                Assert.Equal(vm.Selection.ToArray(), command.Notes);
                Assert.Same(part, command.ValidateOptions.Part);
                Assert.True(command.ValidateOptions.SkipPhonemizer);
                Assert.False(command.ValidateOptions.SkipPhoneme);
                Assert.Equal(1, untouched.duration);
                Assert.Equal(-88, panel.PortamentoStart);
                Assert.Equal(45, panel.VibratoLength);
                Assert.Equal(new float[] { 45, 0, 75, 45 }, notes.Select(n => n.vibrato.length));
                Assert.Equal(-67, notes[2].pitch.data[0].X);
                Assert.NotSame(first.pitch, notes[0].pitch);
                Assert.NotSame(notes[0].pitch.data[0], notes[3].pitch.data[0]);
                Assert.NotSame(notes[0].vibrato, notes[3].vibrato);
                Assert.Equal(125, notes[0].GetExpressionNoteHas(project, track, Ustx.VOL)[2]);
                Assert.All(notes[2].GetExpressionNoteHas(project, track, Ustx.VOL), v => Assert.Null(v));
                Assert.Equal(13, notes[0].GetExpressionNoteHas(project, track, Ustx.BRE)[0]);
                doc.Undo();
                Assert.Same(originalPitch, notes[0].pitch);
                Assert.Same(originalVibrato, notes[0].vibrato);
                Assert.Equal(originalVibrato.length, panel.VibratoLength);
                Assert.Equal(88, notes[2].GetExpressionNoteHas(project, track, Ustx.VOL)[2]);
                doc.NotesClipboard.Clear();
                doc.Redo();
                Assert.Equal(-88, panel.PortamentoStart);
                Assert.Equal(45, panel.VibratoLength);
                Assert.Equal(125, notes[3].GetExpressionNoteHas(project, track, Ustx.VOL)[2]);
            } finally {
                doc.RemoveSubscriber(edits);
                doc.NotesClipboard = previous.NotesClipboard;
                doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            }
        });

        [Theory]
        [InlineData(true, false, null, true, true)]
        [InlineData(false, true, null, true, true)]
        [InlineData(false, false, Ustx.VEL, false, false)]
        [InlineData(false, false, Ustx.ENG, true, false)]
        public void OnlySelectedParametersAreChanged(bool pitch, bool vibrato, string? key,
                bool skipPhonemizer, bool skipPhoneme) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Ustx.Create();
            var part = new UVoicePart();
            var target = project.CreateNote(60, 0, 480);
            var source = project.CreateNote(60, 0, 480);
            source.phonemeIndexes = [0];
            if (key != null) source.SetExpression(project, project.tracks[0], key, [1]);
            var original = (target.pitch, target.vibrato, target.phonemeExpressions);
            var paste = new PasteNoteParametersCommand(project, part, [target], [source],
                pitch, vibrato, key == null ? [] : [key]);
            Assert.Equal(skipPhonemizer, paste.ValidateOptions.SkipPhonemizer);
            Assert.Equal(skipPhoneme, paste.ValidateOptions.SkipPhoneme);
            paste.Execute();
            Assert.Equal(pitch, target.pitch != original.pitch);
            Assert.Equal(vibrato, target.vibrato != original.vibrato);
            if (key != null) Assert.Equal(1, Assert.Single(target.phonemeExpressions).value);
            paste.Unexecute();
            Assert.Same(original.phonemeExpressions, target.phonemeExpressions);
            Assert.Empty(target.phonemeExpressions);
        });
    }
}
