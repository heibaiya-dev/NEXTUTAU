using System;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>The context menu of notes in the piano roll.</summary>
    public class NoteContextMenuTest {
        // Opens a piano roll as double-clicking the part in the main window does.
        static void WithPianoRoll(Action<Window, PianoRollViewModel, Control, UVoicePart> test, int noteCount = 2) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
            var project = document.Project;
            var model = new PianoRollViewModel { PlaybackViewModel = new PlaybackViewModel() };
            using var pianoRoll = new PianoRoll(model);
            var window = new Window { Width = 1280, Height = 800, Content = pianoRoll };
            try {
                window.Show();
                pianoRoll.InitializePianoRollWindowAsync();
                var part = new UVoicePart { trackNo = 0, position = 0, Duration = Math.Max(1920, noteCount * 480) };
                for (int i = 0; i < noteCount; i++) {
                    var note = project.CreateNote(60, i * 480, 480);
                    note.lyric = i == 1 ? "+" : "a";
                    part.notes.Add(note);
                }
                document.StartUndoGroup();
                document.ExecuteCmd(new AddPartCommand(project, part));
                document.EndUndoGroup();
                document.ExecuteCmd(new LoadPartNotification(part, project, 0));
                model.NotesViewModel.TrackOffset = model.NotesViewModel.TrackCount - 1 - 66;
                HeadlessUi.Flush();
                var canvas = pianoRoll.GetVisualDescendants().OfType<Control>().Single(c => c.GetType().Name == "NotesCanvas");
                // Only what the test does counts, not opening the piano roll outside the main window.
                HeadlessUi.Errors.Clear();
                test(window, model, canvas, part);
                var errors = HeadlessUi.Errors.Snapshot();
                Assert.True(errors.Count == 0, "Errors reported:\n" + string.Join("\n", errors));
            } finally {
                window.Close();
                // Leave no unsaved edits behind for later tests, which share DocManager.
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
            }
        });

        // Right-clicks the middle of a note, which fills the note context menu.
        static void RightClick(Window window, PianoRollViewModel model, Control canvas, UNote note) {
            var notesVm = model.NotesViewModel;
            var inCanvas = notesVm.TickToneToPoint(note.position + note.duration / 2, note.tone) + new Point(0, notesVm.TrackHeight / 2);
            var at = canvas.TranslatePoint(inCanvas, window)!.Value;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            HeadlessUi.Flush();
        }

        static MenuItemViewModel? MergeItem(Window window, PianoRollViewModel model) =>
            model.NotesContextMenuItems.SingleOrDefault(item => item.Header is string header && header == window.FindResource("context.note.merge") as string);

        sealed class Published<T> : ICmdSubscriber, IDisposable where T : UCommand {
            public int Count { get; private set; }
            public Published() => DocManager.Inst.AddSubscriber(this);
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is T) Count++;
            }
            public void Dispose() => DocManager.Inst.RemoveSubscriber(this);
        }

        static void WithFocusedRoll(Action<Window, NotesViewModel, UVoicePart> test) => WithPianoRoll((window, model, _, part) => {
            var shortcuts = Preferences.Default.Shortcuts;
            try {
                Preferences.Default.Shortcuts = new Preferences.SerializablePreferences().Shortcuts;
                Assert.IsType<PianoRoll>(window.Content).Focus();
                test(window, model.NotesViewModel, part);
            } finally {
                Preferences.Default.Shortcuts = shortcuts;
            }
        }, noteCount: 3);

        static void Press(Window window, Key key, PhysicalKey physicalKey, RawInputModifiers modifiers = RawInputModifiers.None) {
            window.KeyPress(key, modifiers, physicalKey, null);
            window.KeyRelease(key, modifiers, physicalKey, null);
            HeadlessUi.Flush();
        }

        [Theory]
        [InlineData(Key.Delete, PhysicalKey.Delete)]
        [InlineData(Key.Back, PhysicalKey.Backspace)]
        public void DeleteKeysRemoveOnlySelectedNotesInOneUndoGroup(Key key, PhysicalKey physicalKey) => WithFocusedRoll((window, vm, part) => {
            var notes = part.notes.ToArray();
            vm.SelectNote(notes[0]);
            vm.SelectNote(notes[2], false);
            using var removals = new Published<RemoveNoteCommand>();
            Press(window, key, physicalKey);
            Assert.Equal(1, removals.Count);
            Assert.Same(notes[1], Assert.Single(part.notes));
            Assert.Empty(vm.Selection);
            Assert.False(DocManager.Inst.HasOpenUndoGroup);

            Press(window, Key.Z, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(notes, part.notes.ToArray());
            Assert.Equal(new[] { notes[0], notes[2] }, vm.Selection.ToArray());
        });

        [Fact]
        public void BackspaceRespectsModifiersAndExplicitBinding() => WithFocusedRoll((window, vm, part) => {
            var notes = part.notes.ToArray();
            vm.SelectNote(notes[0]);
            foreach (var modifier in new[] { RawInputModifiers.Control, RawInputModifiers.Shift, RawInputModifiers.Alt, RawInputModifiers.Meta }) {
                Press(window, Key.Back, PhysicalKey.Backspace, modifier);
                Assert.Same(notes[0], Assert.Single(vm.Selection));
            }
            Preferences.Default.Shortcuts.Single(s => s.ActionId == "ClearSelection").KeyName = nameof(Key.Back);
            Press(window, Key.Back, PhysicalKey.Backspace);
            Assert.Empty(vm.Selection);
            Assert.Equal(notes, part.notes.ToArray());
        });

        [Fact]
        public void RebindingDeleteNotesDisablesBackspaceAlias() => WithFocusedRoll((window, vm, part) => {
            var notes = part.notes.ToArray();
            vm.SelectNote(notes[0]);
            Preferences.Default.Shortcuts.Single(s => s.ActionId == "DeleteNotes").ModifiersName = nameof(KeyModifiers.Shift);
            Press(window, Key.Back, PhysicalKey.Backspace);
            Press(window, Key.Delete, PhysicalKey.Delete);
            Assert.Equal(notes, part.notes.ToArray());
            Press(window, Key.Delete, PhysicalKey.Delete, RawInputModifiers.Shift);
            Assert.Equal(notes[1..], part.notes.ToArray());
        });

        [Fact]
        public void BackspaceEditsLyricsInsteadOfDeletingNotes() => WithFocusedRoll((window, vm, part) => {
            var note = part.notes.First();
            vm.SelectNote(note);
            Press(window, Key.Enter, PhysicalKey.Enter);
            var lyrics = Assert.Single(window.GetVisualDescendants().OfType<LyricBox>());
            var input = lyrics.FindControl<TextBox>("PART_Box")!;
            input.Focus();
            Assert.True(input.IsFocused);
            Assert.Equal("a", input.Text);
            input.SelectAll();
            Press(window, Key.Back, PhysicalKey.Backspace);
            Assert.Equal(string.Empty, input.Text);
            Assert.Contains(note, part.notes);
            Assert.Same(note, Assert.Single(vm.Selection));
        });

        [Fact]
        public void SelectAllRightClickDoesNotWaitForDiffSingerInference() => WithPianoRoll((window, model, canvas, part) => {
            var track = DocManager.Inst.Project.tracks[part.trackNo];
            var original = track.Singer;
            var dir = Directory.CreateTempSubdirectory("OpenUtau.NoteMenu.");
            try {
                // No ONNX file: the menu may use the bank's hint, but executing must verify it.
                File.WriteAllText(Path.Combine(dir.FullName, "dsconfig.yaml"),
                    "phonemes: tokens.txt\nacoustic: missing.onnx\nuse_acoustic_retake: true\n");
                File.WriteAllText(Path.Combine(dir.FullName, "tokens.txt"), "SP\na\n");
                track.Singer = ClassicSingerLoader.CreateSinger(new Voicebank {
                    File = Path.Combine(dir.FullName, "character.txt"), BasePath = dir.FullName,
                    Id = "note-menu-test", Name = "Note menu test", SingerType = USingerType.DiffSinger,
                });
                using var busy = new ManualResetEventSlim();
                using var opened = new ManualResetEventSlim();
                bool openedWhileBusy = false;
                var render = new Thread(() => {
                    lock (Onnx.DmlLock) {
                        busy.Set();
                        // Bound the wait so a regression fails instead of hanging the whole suite.
                        openedWhileBusy = opened.Wait(TimeSpan.FromSeconds(5));
                    }
                });
                bool completed = false, dispatched = false;
                IDisposable? execution = null;
                render.Start();
                try {
                    Assert.True(busy.Wait(TimeSpan.FromSeconds(5)));
                    Assert.IsType<PianoRoll>(window.Content).Focus();
                    window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
                    window.KeyRelease(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
                    Assert.Equal(part.notes.Count, model.NotesViewModel.Selection.Count);
                    RightClick(window, model, canvas, part.notes.First());
                    Assert.Equal(part.notes.ToArray(), model.NotesViewModel.Selection.ToArray());
                    Assert.NotNull(MergeItem(window, model));
                    var retake = Assert.Single(model.NotesContextMenuItems, item => item.CommandParameter is AcousticRetakeNotes);
                    var command = Assert.IsAssignableFrom<ReactiveCommand<BatchEdit, ReactiveUI.Primitives.RxVoid>>(retake.Command);
                    execution = command.Execute((BatchEdit)retake.CommandParameter!).Subscribe(_ => completed = true);
                    Dispatcher.UIThread.Post(() => dispatched = true);
                    HeadlessUi.Flush();
                    Assert.True(dispatched);
                    Assert.False(completed);
                    Assert.False(DocManager.Inst.HasOpenUndoGroup);
                } finally {
                    opened.Set();
                    render.Join();
                }
                using (execution) {
                    Assert.True(openedWhileBusy);
                    Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return completed; }, 5000));
                }
                Assert.False(DiffSingerAcousticRetakeApi.Supports(track.Singer));
                Assert.False(DocManager.Inst.HasOpenUndoGroup);
            } finally {
                track.Singer = original;
                dir.Delete(true);
            }
        }, noteCount: 2048);

        [Fact]
        public void SelectAllBatchRefreshesAfterTheGroupAndDropsDeletedNotes() => WithPianoRoll((window, model, canvas, part) => {
            model.SelectAll();
            RightClick(window, model, canvas, part.notes.First());
            Assert.Contains(model.NotesContextMenuItems, item => item.Items?.Any(child => child.CommandParameter is Transpose) == true);
            Assert.DoesNotContain(model.NotesContextMenuItems, item => item.CommandParameter is AcousticRetakeNotes);
            var doc = DocManager.Inst;
            var notes = part.notes.ToArray();
            using var hidden = new NotesViewModel { Part = part };
            hidden.SetEditorVisible(false);
            hidden.Selection.Select(part);
            int refreshes = 0;
            using var subscription = MessageBus.Current.Listen<NotesRefreshEvent>().Subscribe(_ => refreshes++);
            doc.StartUndoGroup("command.batch.note", deferValidate: true);
            try {
                foreach (var note in notes) {
                    doc.ExecuteCmd(new MoveNoteCommand(part, note, 0, 12));
                }
                doc.ExecuteCmd(new RemoveNoteCommand(part, notes[^1]));
                Assert.Equal(0, refreshes);
            } finally {
                doc.EndUndoGroup();
            }
            // Count synchronous refreshes, not machine-dependent elapsed time. The bus
            // is shared by editors, but the count must not scale with the note count.
            Assert.InRange(refreshes, 1, 8);
            Assert.Equal(notes[..^1], model.NotesViewModel.Selection.ToArray());
            Assert.Equal(notes[..^1], hidden.Selection.ToArray());
            Assert.All(part.notes, note => Assert.Equal(72, note.tone));
            refreshes = 0;
            doc.Undo();
            Assert.InRange(refreshes, 1, 8);
            Assert.False(doc.IsReplayingBatch);
            Assert.Equal(notes, part.notes.ToArray());
            Assert.All(part.notes, note => Assert.Equal(60, note.tone));
            Assert.Same(notes[^1], Assert.Single(model.NotesViewModel.Selection));
            Assert.Same(notes[^1], Assert.Single(hidden.Selection));
            model.SelectAll();
            refreshes = 0;
            doc.Redo();
            Assert.InRange(refreshes, 1, 8);
            Assert.False(doc.IsReplayingBatch);
            Assert.Equal(notes[..^1], model.NotesViewModel.Selection.ToArray());
            Assert.Empty(hidden.Selection);
            Assert.All(part.notes, note => Assert.Equal(72, note.tone));
        }, noteCount: 1024);

        [Fact]
        public void BatchResetRefreshesSelectedExpressionsAtCommit() => WithPianoRoll((_, model, _, part) => {
            var doc = DocManager.Inst;
            // Reproduce a long session without depending on other tests leaving windows
            // behind. Hidden and unloaded editors must not rebroadcast a global refresh.
            using var inactive = new CompositeDisposable();
            for (int i = 0; i < 10; i++) {
                var editor = new NotesViewModel { Part = part };
                inactive.Add(editor);
                editor.SetEditorVisible(false);
            }
            using var unloaded = new NotesViewModel();
            using var panel = new NotePropertiesViewModel { Part = part, Notes = model.NotesViewModel };
            var volume = doc.Project.expressions[Core.Format.Ustx.VOL];
            var expression = new NotePropertyExpViewModel(volume, panel);
            panel.Expressions.Add(expression);
            foreach (var note in part.notes.Skip(1)) {
                note.phonemeExpressions.Add(new UExpression(volume) { index = 0, value = 75 });
            }
            model.SelectAll();
            Assert.True(expression.HasValue);
            int refreshes = 0;
            using var subscription = MessageBus.Current.Listen<NotesRefreshEvent>().Subscribe(_ => refreshes++);
            doc.StartUndoGroup("command.batch.reset", deferValidate: true);
            try {
                foreach (var note in part.notes) {
                    doc.ExecuteCmd(new ResetExpressionsCommand(part, note));
                }
                Assert.True(expression.HasValue);
                Assert.Equal(0, refreshes);
            } finally {
                doc.EndUndoGroup();
            }
            Assert.False(expression.HasValue);
            Assert.InRange(refreshes, 1, 8);
            refreshes = 0;
            doc.Undo();
            Assert.True(expression.HasValue);
            Assert.InRange(refreshes, 1, 8);
            refreshes = 0;
            doc.Redo();
            Assert.False(expression.HasValue);
            Assert.InRange(refreshes, 1, 8);
        }, noteCount: 1024);

        [Fact]
        public void StandaloneRollSurvivesReparentingAndUnsubscribesOnClose() => WithPianoRoll((window, model, _, part) => {
            var roll = Assert.IsType<PianoRoll>(window.Content);
            var notes = model.NotesViewModel;
            model.SelectAll();
            window.Hide();
            HeadlessUi.Flush();
            Assert.False(notes.IsEditorVisible);
            Assert.Equal(part.notes.ToArray(), notes.Selection.ToArray());
            window.Show();
            window.Content = null;
            window.UpdateLayout();
            var first = new Window { Width = 1280, Height = 800, Content = roll };
            var second = new Window { Width = 1280, Height = 800 };
            try {
                first.Show();
                first.Content = null;
                first.UpdateLayout();
                second.Content = roll;
                second.Show();
                first.Close();
                HeadlessUi.Flush();
                Assert.True(notes.IsEditorVisible);
                Assert.Same(part, notes.Part);
                Assert.Equal(part.notes.ToArray(), notes.Selection.ToArray());
                second.Close();
                HeadlessUi.Flush();
                // An unsubscribed editor must ignore later unscoped loads, even though
                // this test still holds a strong reference to the closed window's model.
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, DocManager.Inst.Project, 0));
                Assert.Null(notes.Part);
            } finally {
                if (first.IsVisible) first.Close();
                if (second.IsVisible) second.Close();
            }
        });

        [Fact]
        public void LargeMenuEditsUseOneCommandAndRoundTrip() => WithPianoRoll((window, model, canvas, part) => {
            var doc = DocManager.Inst;
            var notes = part.notes.ToArray();
            model.SelectAll();
            RightClick(window, model, canvas, notes[0]);
            var items = model.NotesContextMenuItems.Where(item => item.Items != null).SelectMany(item => item.Items!).ToArray();
            var octave = items.Single(item => item.CommandParameter is Transpose { Name: "pianoroll.menu.notes.octaveup" });
            var slur = items.Single(item => item.CommandParameter is InsertSlur);
            using var moves = new Published<MoveNoteCommand>();
            octave.Command!.Execute(octave.CommandParameter);
            HeadlessUi.Flush();
            Assert.Equal(1, moves.Count);
            Assert.All(notes, note => Assert.Equal(72, note.tone));
            doc.Undo();
            Assert.All(notes, note => Assert.Equal(60, note.tone));
            doc.Redo();
            Assert.All(notes, note => Assert.Equal(72, note.tone));
            Assert.Equal(notes, model.NotesViewModel.Selection.ToArray());

            // Each inserted slur pushes the untouched lyric sequence to the right.
            var original = notes.Select(n => n.lyric).ToArray();
            model.NotesViewModel.Selection.Select(notes.Where((_, i) => i % 2 == 0));
            using var lyrics = new Published<ChangeNoteLyricCommand>();
            slur.Command!.Execute(slur.CommandParameter);
            HeadlessUi.Flush();
            Assert.Equal(1, lyrics.Count);
            var expected = notes.Select((_, i) => i % 2 == 0 ? "+~" : original[i / 2]).ToArray();
            Assert.Equal(expected, notes.Select(note => note.lyric));
            doc.Undo();
            Assert.Equal(original, notes.Select(note => note.lyric));
            doc.Redo();
            Assert.Equal(expected, notes.Select(note => note.lyric));
            Assert.False(doc.HasOpenUndoGroup);
        }, noteCount: 2048);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SparseResetIncludesFirstNoteAndPreservesOtherRanges(bool resetAll) => WithPianoRoll((_, model, _, part) => {
            var doc = DocManager.Inst;
            var notes = part.notes.ToArray();
            var selected = notes.Where((_, i) => i % 2 == 0).ToList();
            var curve = new UCurve(doc.Project.expressions[Core.Format.Ustx.DYN]) {
                xs = Enumerable.Range(0, notes.Length + 1).Select(i => i * 480).ToList(),
                ys = Enumerable.Repeat(27, notes.Length + 1).ToList(),
                breaks = new() { 120, 600 },
            };
            part.curves.Add(curve);
            var original = curve.Clone();
            model.NotesViewModel.Selection.Select(selected);
            using var writes = new Published<MergedSetCurveCommand>();
            BatchEdit edit = resetAll ? new ResetAll() : new ResetAllExpressions();
            edit.Run(doc.Project, part, selected, doc);
            Assert.False(doc.HasOpenUndoGroup);
            Assert.Equal(1, writes.Count);
            Assert.DoesNotContain(part.curves, c => c.abbr == Core.Format.Ustx.PITD);
            Assert.Equal(new[] { 600 }, curve.breaks);
            foreach (var note in notes) {
                int tick = note.position + 240;
                Assert.Equal(note.position % 960 == 0 ? 0 : original.Sample(tick), curve.Sample(tick));
            }
            Assert.Equal(27, curve.Sample(notes[1].position));
            doc.Undo();
            Assert.Equal(original.xs, curve.xs);
            Assert.Equal(original.ys, curve.ys);
            Assert.Equal(original.breaks, curve.breaks);
            doc.Redo();
            Assert.Equal(0, curve.Sample(notes[^2].position + 240));
            Assert.Equal(27, curve.Sample(notes[^1].position + 240));
        }, noteCount: 1024);

        [Fact]
        public void PhonemizerSelectionUsesOneUndoGroup() => WithPianoRoll((_, model, _, part) => {
            var doc = DocManager.Inst;
            using var panel = new NotePropertiesViewModel { Part = part, Notes = model.NotesViewModel };
            foreach (var note in part.notes) note.PhonemizerOverride = "previous";
            model.SelectAll();
            panel.SelectPhonemizerCommand.Execute(null).Subscribe();
            Assert.False(doc.HasOpenUndoGroup);
            Assert.All(part.notes, note => Assert.Null(note.PhonemizerOverride));
            doc.Undo();
            Assert.All(part.notes, note => Assert.Equal("previous", note.PhonemizerOverride));
            doc.Redo();
            Assert.All(part.notes, note => Assert.Null(note.PhonemizerOverride));
        }, noteCount: 128);

        [Fact]
        public void MergesSelectedNotes() => WithPianoRoll((window, model, canvas, part) => {
            var (first, second) = (part.notes.First(), part.notes.Last());
            model.NotesViewModel.SelectNote(first);
            model.NotesViewModel.SelectNote(second, false);
            RightClick(window, model, canvas, second);

            var merge = MergeItem(window, model);
            Assert.NotNull(merge);
            Assert.Equal(new KeyGesture(Key.U, KeyModifiers.Control), merge.InputGesture);
            merge.Command!.Execute(merge.CommandParameter);
            HeadlessUi.Flush();
            Assert.Same(first, Assert.Single(part.notes));
            Assert.Equal(960, first.duration);
            Assert.Equal("a", first.lyric);
        });

        [Fact]
        public void BoxedNotesOfferAddToConversationInContextMenu() => WithPianoRoll((window, model, canvas, part) => {
            var roll = Assert.IsType<PianoRoll>(window.Content);
            var host = new MainWindow { Width = 1100, Height = 750 };
            try {
                // The assistant accepts note attachments only in an open project editor.
                ((MainWindowViewModel)host.DataContext!).Page = 1;
                host.Show(); HeadlessUi.Flush();
                roll.MainWindow = host;
                var (first, second) = (part.notes.First(), part.notes.Last());
                model.NotesViewModel.SelectNote(first);
                model.NotesViewModel.SelectNote(second, false);
                RightClick(window, model, canvas, second);
                var action = Assert.Single(model.NotesContextMenuItems, item => item.Header is string header && header == window.FindResource("context.note.addtoassistant") as string);
                action.Command!.Execute(null);
                var chat = host.FindControl<AssistantSidebar>("AssistantPanel")!.ViewModel.Chat;
                Assert.True(System.Threading.SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return chat.HasNoteAttachment; }, 5000));
                Assert.Contains("2 个音符", chat.NoteAttachmentLabel);
                Assert.Empty(chat.Messages);
            } finally {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                host.Close();
            }
        });

        [Fact]
        public void NoMergeForOneNote() => WithPianoRoll((window, model, canvas, part) => {
            RightClick(window, model, canvas, part.notes.First());
            Assert.NotEmpty(model.NotesContextMenuItems);
            Assert.Null(MergeItem(window, model));
        });
    }
}
