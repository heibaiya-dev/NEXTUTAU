using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.Api;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// The piano roll over the whole track of the open part, with the other parts on the track shown
    /// and editable from it. At the default 480 ticks per beat in 4/4.
    /// </summary>
    public class PianoRollTrackTest {
        // Two parts on one track, a bar apart, each with notes as position, duration and tone.
        static readonly (int position, int[] notes)[] Parts = {
            (0, new[] { 0, 480, 60, 960, 480, 62 }),
            (3840, new[] { 0, 480, 64, 960, 480, 65 }),
        };

        // One phoneme on each note, so notes are drawn as with a working singer rather than as errors.
        class OnePhonemePhonemizer : Phonemizer {
            public override void SetSinger(USinger singer) { }
            public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevs) =>
                new Result { phonemes = new[] { new Phoneme { phoneme = notes[0].lyric } } };
        }

        // Has every phoneme, so phonemes and notes aren't errors.
        class Singer : USinger {
            public Singer() {
                found = true;
                loaded = true;
            }
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = UOto.OfDummy(phoneme);
                return true;
            }
            public override string Id => nameof(PianoRollTrackTest);
            public override string Name => nameof(PianoRollTrackTest);
            public override USingerType SingerType => USingerType.Classic;
            public override IList<string> SearchTerms { get; } = new List<string>();
            public override IList<USubbank> Subbanks { get; } = new List<USubbank>();
        }

        // Two parts end to end on one track.
        static readonly (int position, int[] notes)[] AdjacentParts = {
            (0, new[] { 0, 480, 60, 960, 960, 62 }),
            (1920, new[] { 0, 480, 64, 960, 480, 65 }),
        };

        static UVoicePart[] AddParts(UProject project, (int position, int[] notes)[] parts) {
            var document = DocManager.Inst;
            document.StartUndoGroup();
            var added = parts.Select(p => {
                var part = new UVoicePart { trackNo = 0, position = p.position, Duration = 1920 };
                for (int i = 0; i + 2 < p.notes.Length; i += 3) {
                    part.notes.Add(project.CreateNote(p.notes[i + 2], p.notes[i], p.notes[i + 1]));
                }
                document.ExecuteCmd(new AddPartCommand(project, part));
                return part;
            }).ToArray();
            document.EndUndoGroup();
            WaitForPhonemes(added);
            return added;
        }

        // Opens the piano roll on the first part, as double-clicking it in the main window does.
        static void WithPianoRoll(Action<Window, NotesViewModel, Control, UVoicePart[]> test,
                (int position, int[] notes)[]? partsData = null,
                [CallerMemberName] string name = "") => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
            HeadlessUi.Errors.Clear();
            // The test singer has no audio. Forced pre-render notifications bypass the preference.
            using var hold = PlaybackManager.Inst.HoldPreRender();
            var preRender = Core.Util.Preferences.Default.PreRender;
            Core.Util.Preferences.Default.PreRender = false;
            var project = document.Project;
            project.tracks[0].Singer = new Singer();
            project.tracks[0].Phonemizer = new OnePhonemePhonemizer();
            var model = new PianoRollViewModel();
            var pianoRoll = new PianoRoll(model);
            model.PlaybackViewModel = new PlaybackViewModel();
            var window = new Window { Width = 1280, Height = 800, Content = pianoRoll };
            try {
                window.Show();
                pianoRoll.InitializePianoRollWindowAsync();
                var parts = AddParts(project, partsData ?? Parts);
                document.ExecuteCmd(new LoadPartNotification(parts[0], project, 0));
                pianoRoll.AttachExpressions();
                var notesVm = model.NotesViewModel;
                // Show the notes' tones in the middle.
                notesVm.TrackOffset = notesVm.TrackCount - 1 - 70;
                HeadlessUi.Flush();
                var canvas = pianoRoll.GetVisualDescendants().OfType<Control>().Single(c => c.GetType().Name == "NotesCanvas");
                // Only what the test does counts, not opening the piano roll outside the main window.
                HeadlessUi.Errors.Clear();
                test(window, notesVm, canvas, parts);
                var errors = HeadlessUi.Errors.Snapshot();
                Assert.True(errors.Count == 0, "Errors reported:\n" + string.Join("\n", errors));
            } finally {
                HeadlessUi.Flush();
                HeadlessUi.SaveScreenshot(window, $"{nameof(PianoRollTrackTest)}-{name}");
                window.Close();
                pianoRoll.Dispose();
                // Leave no unsaved edits behind for later tests, which share DocManager.
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                Core.Util.Preferences.Default.PreRender = preRender;
            }
        });

        // Lets the phonemizer thread catch up with the parts' notes.
        static void WaitForPhonemes(params UVoicePart[] parts) {
            var stopwatch = Stopwatch.StartNew();
            while (!parts.All(part => part.PhonemesUpToDate && part.phonemes.Count == part.notes.Count)) {
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), "The phonemizer did not finish");
                Thread.Sleep(5);
                Dispatcher.UIThread.RunJobs();
            }
            HeadlessUi.Flush();
        }

        // The window point in the middle of a note of a part, open or not.
        static Point NoteCenter(Window window, NotesViewModel notesVm, Control canvas, UVoicePart part, UNote note) {
            int tick = part.position + note.position + note.duration / 2 - notesVm.Part!.position;
            var inCanvas = notesVm.TickToneToPoint(tick, note.tone) + new Point(0, notesVm.TrackHeight / 2);
            return canvas.TranslatePoint(inCanvas, window)!.Value;
        }

        static Color PixelAt(Window window, Point point) {
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            using var buffer = frame.Lock();
            int x = (int)(point.X * window.RenderScaling);
            int y = (int)(point.Y * window.RenderScaling);
            return Color.FromUInt32((uint)Marshal.ReadInt32(buffer.Address, y * buffer.RowBytes + x * 4));
        }

        static void Click(Window window, Point point) {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            HeadlessUi.Flush();
        }

        [Fact]
        public void TrackColorOnlyInvalidatesChangedResources() => WithPianoRoll((window, notes, canvas, parts) => {
            var project = DocManager.Inst.Project;
            var track = project.tracks[0];
            var preferences = Core.Util.Preferences.Default;
            var originalColor = track.TrackColor;
            var useTrackColor = preferences.UseTrackColor;
            var resources = Application.Current!.Resources;
            int changes = 0;
            window.ResourcesChanged += (_, _) => changes++;
            void Apply(string color) {
                var change = new ChangeTrackColorCommand(project, track, color);
                change.Execute();
                notes.OnNext(change, false);
            }
            try {
                preferences.UseTrackColor = true;
                Apply("Blue");
                changes = 0;
                Apply("Blue");
                Assert.Equal(0, changes);
                Apply("Orange");
                Assert.True(changes > 0);
                Assert.Same(notes.TrackAccentColor, resources["SelectedTrackAccentBrush"]);
                var semi = Assert.IsType<SolidColorBrush>(resources["SelectedTrackAccentBrushSemi"]);
                Assert.Equal(notes.TrackAccentColor.Color, semi.Color);
                Assert.Equal(0.5, semi.Opacity);

                // Restore an externally replaced resource even if the track name stays the same.
                resources["SelectedTrackAccentBrushSemi"] = new SolidColorBrush(semi.Color);
                Apply("Orange");
                Assert.Equal(0.5, Assert.IsType<SolidColorBrush>(resources["SelectedTrackAccentBrushSemi"]).Opacity);
                preferences.UseTrackColor = false;
                Apply("Orange");
                changes = 0;
                Apply("Orange");
                Assert.Equal(0, changes);
                preferences.UseTrackColor = true;
                Apply("Orange");
                Assert.Same(notes.TrackAccentColor, resources["SelectedTrackAccentBrush"]);
            } finally {
                preferences.UseTrackColor = useTrackColor;
                Apply(originalColor);
            }
        });

        [Fact]
        public void ScrollsOverTheTrackAndShowsTheOtherParts() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var (open, other) = (parts[0], parts[1]);
            Assert.Same(open, notesVm.Part);
            // The view goes past the open part, up to the end of the last part on the track.
            Assert.Equal(other.End - notesVm.ViewportTicks, notesVm.HScrollBarMax, 3);
            notesVm.TickOffset = notesVm.ClampTickOffset(other.position - 240);
            HeadlessUi.Flush();
            Assert.Equal(other.position - 240, notesVm.TickOffset, 3);

            // The notes of the other part show, fainter than notes of the open part.
            var otherNote = other.notes.First();
            int Brightness(Color color) => color.R + color.G + color.B;
            int Distance(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
            var center = NoteCenter(window, notesVm, canvas, other, otherNote);
            var empty = PixelAt(window, center + new Point(0, notesVm.TrackHeight * 3));
            // Above the middle of the note, where the open part's notes draw their pitch line.
            var faint = PixelAt(window, center - new Point(0, notesVm.TrackHeight / 4));
            Assert.True(Distance(faint, empty) > 40, $"The other part's note ({faint}) doesn't show over the background ({empty})");

            // Outside the open part is shaded: the same row is darker past the open part's end.
            double y = NoteCenter(window, notesVm, canvas, open, open.notes.First()).Y;
            notesVm.TickOffset = notesVm.ClampTickOffset(open.End - 960);
            HeadlessUi.Flush();
            var edge = canvas.TranslatePoint(notesVm.TickToneToPoint(open.Duration, 0), window)!.Value;
            // Averaged along the row, over the dotted grid lines.
            double Average(double from) => Enumerable.Range(0, 40)
                .Average(i => Brightness(PixelAt(window, new Point(from + i, y))));
            double before = Average(edge.X - 50);
            double after = Average(edge.X + 10);
            Assert.True(after < before - 5, $"Past the open part ({after}) isn't darker than in it ({before})");

            // The same note stands out less from its row while its part isn't open.
            notesVm.TickOffset = notesVm.ClampTickOffset(other.position - 240);
            HeadlessUi.Flush();
            var beside = center + new Point(otherNote.duration * notesVm.TickWidth, -notesVm.TrackHeight / 4);
            var faintBackground = PixelAt(window, beside);
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(other, DocManager.Inst.Project, other.position));
            notesVm.TickOffset = notesVm.ClampTickOffset(-240);
            notesVm.DeselectNotes();
            HeadlessUi.Flush();
            var solid = PixelAt(window, center - new Point(0, notesVm.TrackHeight / 4));
            var solidBackground = PixelAt(window, beside);
            Assert.True(Distance(faint, faintBackground) < 0.85 * Distance(solid, solidBackground),
                $"The note not open ({faint} on {faintBackground}) looks as solid as open ({solid} on {solidBackground})");
        });

        [Fact]
        public void ClickingAnotherPartsNoteOpensItWhereTheViewIs() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var (first, second) = (parts[0], parts[1]);
            // Both parts in view.
            notesVm.TickWidth = 0.2;
            notesVm.TickOffset = notesVm.ClampTickOffset(480);
            HeadlessUi.Flush();
            double viewStart = notesVm.Part!.position + notesVm.TickOffset;

            var note = second.notes.First();
            Click(window, NoteCenter(window, notesVm, canvas, second, note));
            Assert.Same(second, notesVm.Part);
            Assert.Equal(viewStart, notesVm.Part.position + notesVm.TickOffset, 3);
            Assert.Contains(note, notesVm.Selection);

            // Dragging a note of the part now not open opens it and moves the note, in one gesture.
            var firstNote = first.notes.Last();
            var from = NoteCenter(window, notesVm, canvas, first, firstNote);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from - new Point(0, notesVm.TrackHeight), RawInputModifiers.LeftMouseButton);
            window.MouseUp(from - new Point(0, notesVm.TrackHeight), MouseButton.Left);
            HeadlessUi.Flush();
            Assert.Same(first, notesVm.Part);
            Assert.Equal(63, firstNote.tone);
            Assert.Equal(viewStart, notesVm.Part.position + notesVm.TickOffset, 3);
        });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PhonemeLabelsDoNotGrabTimingHandles(bool detached) => WithPianoRoll((window, notes, _, parts) => {
            var prefs = Core.Util.Preferences.Default;
            bool oldMode = prefs.DiffSingerPhonemePanelMode;
            try {
                prefs.DiffSingerPhonemePanelMode = detached;
                notes.TickWidth = 0.4;
                notes.TickOffset = notes.ClampTickOffset(0);
                ReactiveUI.MessageBus.Current.SendMessage(new NotesRefreshEvent());
                HeadlessUi.Flush();
                var lane = window.GetVisualDescendants().OfType<PhonemeCanvas>().Single(c => c.IsEffectivelyVisible);
                var first = parts[0].phonemes[0];
                var second = parts[0].phonemes[1];
                double edge = notes.TickToneToPoint(second.position, 0).X;
                var label = new Point(edge + (detached ? -3 : 1), 24);
                var handle = new Point(edge, detached ? 24 : 48);
                Assert.False(notes.HitTest.HitTestPhoneme(label, out var alias).hit);
                Assert.True(alias.hit);
                Assert.Same(detached ? first : second, alias.phoneme);
                var pos = lane.TranslatePoint(label, window)!.Value;
                var doc = DocManager.Inst;
                var revision = doc.Revision;
                window.MouseMove(pos);
                window.MouseDown(pos, MouseButton.Left);
                Assert.False(doc.HasOpenUndoGroup);
                window.MouseMove(pos + new Point(10, 0), RawInputModifiers.LeftMouseButton);
                window.MouseUp(pos + new Point(10, 0), MouseButton.Left);
                Assert.Equal(revision, doc.Revision);
                Assert.Empty(second.Parent.phonemeOverrides);
                Assert.True(notes.HitTest.HitTestPhoneme(handle, out var handleAlias).hitPosition);
                Assert.False(handleAlias.hit);
                var at = lane.TranslatePoint(handle, window)!.Value;
                Click(window, at);
                Assert.Equal(revision, doc.Revision);
                Assert.Empty(second.Parent.phonemeOverrides);
                var end = at + new Point(12, 0);
                window.MouseDown(at, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                // The headless window rounds pointer coordinates to device pixels at fractional scale.
                var offset = Assert.Single(second.Parent.phonemeOverrides).offset;
                Assert.NotNull(offset);
                Assert.Equal(12, offset.Value * notes.TickWidth, 1.0);
                doc.Undo();
                Assert.Equal(0, second.Parent.phonemeOverrides.FirstOrDefault()?.offset ?? 0);
                HeadlessUi.Flush();
                Click(window, pos);
                Click(window, pos);
                var editor = window.GetVisualDescendants().OfType<LyricBox>().Single();
                Assert.True(editor.IsEffectivelyVisible);
                editor.EndEdit();
                Assert.False(doc.HasOpenUndoGroup);
            } finally {
                prefs.DiffSingerPhonemePanelMode = oldMode;
            }
        }, [(0, [0, 480, 60, 480, 480, 62])]);

        class AliasSinger : Singer {
            public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) {
                if (!isAlias) return new();
                return Enumerable.Range(0, 80).Select(i => $"vowel{i}").Append("a か_C4")
                    .Where(a => a.Contains(text)).ToDictionary(a => a, UOto.OfDummy);
            }
        }

        [Fact]
        public void PhonemeBrowserFindsJapaneseAliasBeyondFirstPageAndCommitsVerbatim() => WithPianoRoll((window, notes, _, parts) => {
            var part = parts[0];
            var phoneme = part.phonemes[0];
            notes.Project.tracks[0].Singer = new AliasSinger();
            var editor = window.GetVisualDescendants().OfType<LyricBox>().Single();
            editor.Show(part, new LyricBoxPhoneme(phoneme), phoneme.phoneme);
            var input = editor.FindControl<TextBox>("PART_Box")!;
            var list = editor.FindControl<ListBox>("PART_Suggestions")!;
            void WaitForCount(int count) {
                var timer = Stopwatch.StartNew();
                while (list.ItemCount != count && timer.ElapsedMilliseconds < 4000) {
                    Thread.Sleep(5);
                    HeadlessUi.Flush();
                }
                HeadlessUi.Flush();
                Assert.Equal(count, list.ItemCount);
            }
            WaitForCount(81);
            Assert.True(list.IsEffectivelyVisible);
            Assert.Equal(phoneme.phoneme, input.Text);
            Assert.Empty(phoneme.Parent.phonemeOverrides);
            input.Text = "vowel";
            input.Text = "ka";
            WaitForCount(1);
            Assert.Equal("a か_C4", Assert.IsType<LyricBoxViewModel.SuggestionItem>(list.Items[0]).Alias);
            var browse = editor.FindControl<Button>("PART_Browse")!;
            Click(window, browse.TranslatePoint(new Rect(browse.Bounds.Size).Center, window)!.Value);
            WaitForCount(81);
            Assert.Equal("ka", input.Text);
            list.ScrollIntoView(80);
            HeadlessUi.Flush();
            var item = list.ContainerFromIndex(80)!;
            Assert.NotNull(item);
            HeadlessUi.SaveScreenshot(window, "JapanesePhonemeBrowser");
            Click(window, item.TranslatePoint(new Rect(item.Bounds.Size).Center, window)!.Value);
            Assert.False(editor.IsVisible);
            Assert.Equal("a か_C4", Assert.Single(phoneme.Parent.phonemeOverrides).phoneme);
            DocManager.Inst.Undo();
            Assert.Null(phoneme.Parent.phonemeOverrides.FirstOrDefault()?.phoneme);
        });

        [Fact]
        public void ClickingAnotherPartsPhonemeOpensIt() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var second = parts[1];
            notesVm.TickWidth = 0.2;
            notesVm.TickOffset = notesVm.ClampTickOffset(480);
            HeadlessUi.Flush();
            Assert.True(notesVm.ShowPhoneme);
            var phonemeCanvas = window.GetVisualDescendants().OfType<Control>()
                .Single(c => c.GetType().Name == "PhonemeCanvas" && c.IsEffectivelyVisible);
            // Inside the phoneme's bar, away from its handles.
            var phoneme = second.phonemes.First();
            int tick = second.position + phoneme.position + 120 - notesVm.Part!.position;
            var at = phonemeCanvas.TranslatePoint(new Point(notesVm.TickToneToPoint(tick, 0).X, 45), window)!.Value;
            Click(window, at);
            Assert.Same(second, notesVm.Part);
        });

        [Fact]
        public void NotesCannotBeDrawnBeforeThePartStart() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var second = parts[1];
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(second, DocManager.Inst.Project, second.position));
            notesVm.TickOffset = notesVm.ClampTickOffset(second.position - 2400 - second.position);
            HeadlessUi.Flush();
            int notes = second.notes.Count;
            Assert.Null(notesVm.MaybeAddNote(notesVm.TickToneToPoint(-480, 60), false));
            Assert.Equal(notes, second.notes.Count);
        });

        [Fact]
        public void PlaybackTrailFollowsThePitchAndClearsOnSeekPauseAndRest() => WithPianoRoll((window, notes, canvas, parts) => {
            var prefs = Core.Util.Preferences.Default;
            var previous = (prefs.ShowPlaybackPitchTrail, prefs.ReduceAnimations, notes.ShowFinalPitch);
            try {
                prefs.ShowPlaybackPitchTrail = true;
                prefs.ReduceAnimations = false;
                notes.ShowFinalPitch = true;
                notes.TickOffset = notes.ClampTickOffset(0);
                notes.TickWidth = 0.65;
                HeadlessUi.Flush();
                var trail = window.GetVisualDescendants().OfType<PitchTrailCanvas>().Single();
                Assert.False(trail.IsHitTestVisible);
                var part = parts[0];
                Assert.True(SpinWait.SpinUntil(() => {
                    HeadlessUi.Flush();
                    return part.renderPhrases.Count > 0;
                }, TimeSpan.FromSeconds(5)));
                // A bend makes it visible if the overlay ever uses note centers instead of the final pitch.
                var pitch = new UCurve(notes.Project.expressions[Core.Format.Ustx.PITD]) {
                    xs = [0, 120, 180, 240, 300, 360, 390, 480],
                    ys = [0, 0, 55, 116, 48, -38, 0, 0],
                };
                part.curves.Add(pitch);
                var phrases = Core.Render.RenderPhrase.FromPart(notes.Project, notes.Project.tracks[0], part);
                lock (part) part.renderPhrases = phrases;
                canvas.InvalidateVisual();
                var phrase = phrases.First();
                var before = phrase.pitches.ToArray();
                var revision = DocManager.Inst.Revision;
                void Advance(int tick, bool playing = true) {
                    notes.PlayPosTick = tick;
                    notes.PlayPosX = notes.TickToneToPoint(tick, 0).X;
                    trail.Advance(notes, playing);
                    HeadlessUi.Flush();
                }
                // The playhead lands between pitch samples. Measure off the 1px base stroke.
                const int head = 423;
                var p = canvas.TranslatePoint(notes.TickToneToPoint(head - 16, 59.5), window)!.Value - new Point(0, 3);
                var ahead = p + new Point(30, 0);
                Advance(40);
                var baseline = PixelAt(window, p);
                var aheadBaseline = PixelAt(window, ahead);
                Advance(210);
                Advance(head);
                Assert.NotEqual(baseline, PixelAt(window, p));
                Assert.Equal(aheadBaseline, PixelAt(window, ahead));
                HeadlessUi.SaveScreenshot(window, "PlaybackPitchTrail");
                Advance(850);
                Assert.Equal(baseline, PixelAt(window, p));
                Advance(350);
                Assert.Equal(baseline, PixelAt(window, p));
                Advance(head);
                Assert.NotEqual(baseline, PixelAt(window, p));
                Advance(head, false);
                Assert.Equal(baseline, PixelAt(window, p));
                Advance(300);
                prefs.ReduceAnimations = true;
                Advance(head);
                Assert.Equal(baseline, PixelAt(window, p));
                Assert.Equal(revision, DocManager.Inst.Revision);
                Assert.Equal(before, phrase.pitches);
            } finally {
                (prefs.ShowPlaybackPitchTrail, prefs.ReduceAnimations, notes.ShowFinalPitch) = previous;
            }
        });

        [Fact]
        public void PlaybackPastTheOpenPartKeepsItOpen() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var (first, second) = (parts[0], parts[1]);
            DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(second.position + 240));
            HeadlessUi.Flush();
            Assert.Same(first, notesVm.Part);
            // The note under the playhead, for its highlight, is found in the other part too.
            Assert.Same(second.notes.First(), notesVm.FindVoiceNoteAtTick(second.position + 240 - first.position));
            Assert.Same(first.notes.First(), notesVm.FindVoiceNoteAtTick(240));
            Assert.Null(notesVm.FindVoiceNoteAtTick(second.position - 240 - first.position));
        });

        [Fact]
        public void GridAndSnappingReachBeforeTheOpenPart() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var second = parts[1];
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(second, DocManager.Inst.Project, second.position));
            notesVm.TickOffset = notesVm.HScrollBarMin;
            HeadlessUi.Flush();
            // A point near the project start snaps to the project start, not to the bar before the part.
            notesVm.TickToLineTick(-second.position + 100, out int left, out int right);
            // Before, the grid started at the bar before the part, and this snapped there.
            Assert.InRange(second.position + left, 0, 100);
            Assert.True(second.position + right > 100);
        });

        [Fact]
        public void OpeningAPartPutsItsStartAtTheLeft() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var second = parts[1];
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(second, DocManager.Inst.Project, second.position));
            HeadlessUi.Flush();
            Assert.Same(second, notesVm.Part);
            Assert.Equal(0, notesVm.TickOffset, 3);
        });

        [Fact]
        public void ClassicLivePitchFollowsThePartAndUndoInBothLayouts() => WithPianoRoll((window, vm, _, parts) => {
            var doc = DocManager.Inst;
            var roll = Assert.IsType<PianoRoll>(window.Content);
            var mode = Core.Util.Preferences.Default.RealTimePitchMode;
            bool showFinal = vm.ShowFinalPitch;
            ToggleButton Live() {
                HeadlessUi.Flush();
                return Assert.Single(window.GetVisualDescendants().OfType<ToggleButton>(), button => button.IsEffectivelyVisible &&
                    (button.Classes.Contains("livePitchToggle") || button.Classes.Contains("livePitchFastToggle")));
            }
            try {
                vm.ShowFinalPitch = false;
                var docked = Live();
                Assert.False(docked.IsChecked);
                docked.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                HeadlessUi.Flush();
                Assert.Equal(mode, Core.Util.Preferences.Default.RealTimePitchMode);
                Assert.True(Core.Editing.ClassicLivePitch.IsEnabled(parts[0]));
                Assert.True(vm.ShowFinalPitch);
                vm.ClassicLivePitchEnabled = true; // No second undo step.
                roll.ViewModel.PianoRollFullscreen = true;
                roll.NotifyDetachedLayoutChanged();
                var top = Live();
                Assert.NotSame(docked, top);
                Assert.True(top.IsChecked);
                doc.ExecuteCmd(new LoadPartNotification(parts[1], doc.Project, parts[1].position));
                Assert.False(Live().IsChecked);
                doc.ExecuteCmd(new LoadPartNotification(parts[0], doc.Project, parts[0].position));
                Assert.True(Live().IsChecked);
                doc.Undo();
                Assert.False(Live().IsChecked);
                doc.Redo();
                Assert.True(Live().IsChecked);
                var center = top.TranslatePoint(new Point(top.Bounds.Width / 2, top.Bounds.Height / 2), window)!.Value;
                Click(window, center);
                Assert.False(Core.Editing.ClassicLivePitch.IsEnabled(parts[0]));
                Assert.Equal(mode, Core.Util.Preferences.Default.RealTimePitchMode);
            } finally {
                vm.ShowFinalPitch = showFinal;
            }
        });

        [Fact]
        public void LiveSettingsSlideOutAndApplyOnlyToTheCurrentPart() => WithPianoRoll((window, vm, _, parts) => {
            var doc = DocManager.Inst;
            var roll = Assert.IsType<PianoRoll>(window.Content);
            var appearance = roll.ViewModel.AppearancePreferences;
            var previousMotion = appearance.ReduceAnimations;
            var previousFinal = vm.ShowFinalPitch;
            var part = parts[0];
            Button[] VisibleButtons() => window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Name == "AutoPitchSettingsButton" && b.IsEffectivelyVisible).ToArray();
            App.Views.SmartPitchDialog Open() {
                HeadlessUi.Flush();
                var live = Assert.Single(window.GetVisualDescendants().OfType<ToggleButton>(),
                    b => b.Name == "ClassicLivePitchToggle" && b.IsEffectivelyVisible);
                var settings = Assert.Single(VisibleButtons());
                var point = settings.TranslatePoint(new Point(settings.Bounds.Width / 2, 16), window)!.Value;
                var edge = live.TranslatePoint(new Point(live.Bounds.Width, 16), window)!.Value;
                Assert.True(point.X > edge.X && Math.Abs(point.Y - edge.Y) <= 2, $"Live {edge}, Settings {point}");
                HeadlessUi.SaveScreenshot(window, roll.ViewModel.PianoRollFullscreen ? "LivePitchTopBar" : "LivePitchSideBar");
                Click(window, point);
                return Assert.Single(window.OwnedWindows.OfType<App.Views.SmartPitchDialog>());
            }
            try {
                // The slide transition binds to the shared appearance VM, not the preferences field.
                appearance.ReduceAnimations = true;
                HeadlessUi.Flush();
                Assert.Empty(VisibleButtons());
                vm.ClassicLivePitchEnabled = true;
                var dialog = Open();
                Assert.False(dialog.FindControl<CheckBox>("ReplaceExisting")!.IsEffectivelyVisible);
                Assert.False(dialog.FindControl<TextBox>("Seed")!.IsEffectivelyVisible);
                dialog.FindControl<Slider>("Strength")!.Value = 92;
                dialog.FindControl<Slider>("VibratoStart")!.Value = 10;
                dialog.FindControl<Slider>("VibratoPeriod")!.Value = 132;
                HeadlessUi.Flush();
                HeadlessUi.SaveScreenshot(dialog, "LivePitchSettings");
                dialog.FindControl<Button>("GenerateButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                var config = Core.Editing.ClassicLivePitch.GetSettings(part);
                Assert.Equal(92, config.Expression);
                Assert.Equal(10, config.VibratoStart);
                Assert.Equal(132, config.VibratoPeriod);
                Assert.Single(Core.Editing.PitchTakes.List(part));
                Assert.Empty(part.curves);
                doc.Undo();
                Assert.Equal(Core.Editing.SmartPitchSettings.Natural, Core.Editing.ClassicLivePitch.GetSettings(part));
                Assert.True(vm.ClassicLivePitchEnabled);
                doc.Redo();
                roll.ViewModel.PianoRollFullscreen = true;
                roll.NotifyDetachedLayoutChanged();
                var top = Open();
                Assert.Equal(92, top.FindControl<Slider>("Strength")!.Value);
                top.FindControl<Slider>("Strength")!.Value = 20;
                top.Close(false);
                HeadlessUi.Flush();
                Assert.Equal(config, Core.Editing.ClassicLivePitch.GetSettings(part));
                vm.ClassicLivePitchEnabled = false;
                HeadlessUi.Flush();
                Assert.Empty(VisibleButtons());
                vm.ClassicLivePitchEnabled = true;
                Assert.Equal(config, Core.Editing.ClassicLivePitch.GetSettings(part));
                doc.ExecuteCmd(new LoadPartNotification(parts[1], doc.Project, parts[1].position));
                HeadlessUi.Flush();
                Assert.Empty(VisibleButtons());
                Assert.Equal(Core.Editing.SmartPitchSettings.Natural, Core.Editing.ClassicLivePitch.GetSettings(parts[1]));
            } finally {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                vm.ShowFinalPitch = previousFinal;
                appearance.ReduceAnimations = previousMotion;
            }
        });

        [Fact]
        public void MissingSingerPitchAnchorDragsAndUndoes() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var doc = DocManager.Inst;
            var project = doc.Project;
            project.tracks[0].Singer = USinger.CreateMissing("missing-test");
            var note = parts[0].notes.Last();
            note.pitch.data.Clear();
            note.pitch.AddPoint(new PitchPoint(-80, 0));
            note.pitch.AddPoint(new PitchPoint(100, 20));
            note.pitch.AddPoint(new PitchPoint(390, 0));
            note.Validate(new ValidateOptions(), project, project.tracks[0], parts[0]);
            Assert.True(note.Error);
            Assert.False(note.OverlapError);
            notesVm.ShowPitch = true;
            notesVm.TickWidth = 0.3;
            HeadlessUi.Flush();
            var pitch = note.pitch.data[1];
            int tick = project.timeAxis.MsPosToTickPos(note.PositionMs + pitch.X);
            var local = notesVm.TickToneToPoint(tick, note.AdjustedTone + pitch.Y / 10.0 - 0.5);
            Assert.True(notesVm.HitTest.HitTestPitchPoint(local + new Point(5, 0)).OnPoint);
            var at = canvas.TranslatePoint(local, window)!.Value;
            Click(window, at + new Point(4, 0));
            Assert.Equal(100f, pitch.X);
            Assert.Equal(20f, pitch.Y);
            Assert.Equal(3, note.pitch.data.Count);
            var to = at + new Point(18, -12);
            window.MouseDown(at, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            HeadlessUi.Flush();
            Assert.True(pitch.X > 100 && pitch.Y > 20);
            Assert.Equal(3, note.pitch.data.Count);
            doc.Undo();
            Assert.Equal(100f, pitch.X, 3);
            Assert.Equal(20f, pitch.Y, 3);
        });

        [Fact]
        public void PitchPointBeforeThePartStartIsTheOpenParts() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var (first, second) = (parts[0], parts[1]);
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(second, DocManager.Inst.Project, second.position));
            notesVm.ShowPitch = true;
            notesVm.TickOffset = notesVm.ClampTickOffset(-960);
            HeadlessUi.Flush();
            // The first pitch point of the second part's first note lies before the part, over the first part.
            var note = second.notes.First();
            var pit = note.pitch.data[0];
            float startX = pit.X;
            var timeAxis = DocManager.Inst.Project.timeAxis;
            int tick = timeAxis.MsPosToTickPos(note.PositionMs + pit.X) - second.position;
            Assert.True(tick < 0);
            var at = canvas.TranslatePoint(notesVm.TickToneToPoint(tick, note.AdjustedTone + pit.Y / 10)
                + new Point(0, notesVm.TrackHeight / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseMove(at - new Point(20, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(at - new Point(20, 0), MouseButton.Left);
            HeadlessUi.Flush();
            Assert.Same(second, notesVm.Part);
            // The drag moved the pitch point earlier. Its height snaps to the note before, so it stays.
            Assert.True(note.pitch.data[0].X < startX);
        }, AdjacentParts);

        [Fact]
        public void ShiftClickExtendsEitherEndAndFillsGaps() => WithPianoRoll((window, vm, canvas, parts) => {
            var part = parts[0];
            var notes = part.notes.ToArray();
            vm.TickWidth = 0.35;
            vm.TickOffset = 0;
            HeadlessUi.Flush();
            void ShiftClick(int index) {
                var at = NoteCenter(window, vm, canvas, part, notes[index]);
                window.MouseDown(at, MouseButton.Left, RawInputModifiers.Shift);
                window.MouseUp(at, MouseButton.Left, RawInputModifiers.Shift);
                HeadlessUi.Flush();
            }

            vm.SelectNote(notes[1]);
            vm.SelectNote(notes[3], false);
            ShiftClick(2);
            Assert.Equal(notes[1..4], vm.Selection.ToArray());
            ShiftClick(0);
            Assert.Equal(notes[..4], vm.Selection.ToArray());
            Assert.Same(notes[0], vm.Selection.Head);
            ShiftClick(4);
            Assert.Equal(notes, vm.Selection.ToArray());
            Assert.Same(notes[4], vm.Selection.Head);
            ShiftClick(1);
            Assert.Same(notes[4], vm.Selection.Head);
        }, new[] { (0, new[] { 0, 240, 60, 300, 240, 62, 600, 240, 64, 900, 240, 62, 1200, 240, 60 }) });

        [Fact]
        public void ShiftSelectionUsesCurrentPartAndIgnoresBoxPreview() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = DocManager.Inst.Project;
            var part = new UVoicePart { Duration = 1920 };
            // Simultaneous notes have distinct identities and a definite order within the part.
            foreach (int tick in new[] { 0, 300, 300, 900 }) {
                part.notes.Add(project.CreateNote(60, tick, 240));
            }
            using var vm = new NotesViewModel { Part = part };
            var other = project.CreateNote(60, 0, 240);
            var notes = part.notes.ToArray();
            vm.SelectNote(other);
            vm.SelectNotesUntil(notes[0]);
            Assert.Same(notes[0], Assert.Single(vm.Selection));
            vm.SelectNotesUntil(other);
            Assert.Same(notes[0], Assert.Single(vm.Selection));

            vm.Selection.SetTemporarySelection(new[] { notes[3] });
            vm.SelectNotesUntil(notes[1]);
            Assert.Equal(notes[..2], vm.Selection.ToArray());
            Assert.Same(notes[3], Assert.Single(vm.Selection.TempSelectedNotes));
            vm.SelectNotesUntil(notes[2]);
            Assert.Equal(notes[..3], vm.Selection.ToArray());
        });

        [Fact]
        public void ModifierClicksStayOnTheOpenPart() => WithPianoRoll((window, notesVm, canvas, parts) => {
            var (first, second) = (parts[0], parts[1]);
            notesVm.TickWidth = 0.2;
            notesVm.TickOffset = notesVm.ClampTickOffset(480);
            notesVm.SelectNote(first.notes.First());
            HeadlessUi.Flush();
            // The modifier that adds to the selection: Cmd on macOS, Ctrl elsewhere.
            var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            var at = NoteCenter(window, notesVm, canvas, second, second.notes.First());
            window.MouseDown(at, MouseButton.Left, modifier);
            window.MouseUp(at, MouseButton.Left, modifier);
            HeadlessUi.Flush();
            Assert.Same(first, notesVm.Part);
            Assert.Contains(first.notes.First(), notesVm.Selection);
        });

        [Fact]
        public void ThePartsPanelShowsTheViewPastTheOpenPart() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
            var preRender = Core.Util.Preferences.Default.PreRender;
            Core.Util.Preferences.Default.PreRender = false;
            var project = document.Project;
            project.tracks[0].Singer = new Singer();
            project.tracks[0].Phonemizer = new OnePhonemePhonemizer();
            var mainWindow = new App.Views.MainWindow { Width = 1280, Height = 800 };
            var model = new PianoRollViewModel { PlaybackViewModel = new PlaybackViewModel() };
            var pianoRollWindow = new Window { Width = 1280, Height = 800, Content = new PianoRoll(model) };
            try {
                mainWindow.Show();
                mainWindow.InitProject();
                var mainVm = Assert.IsType<MainWindowViewModel>(mainWindow.DataContext);
                mainVm.Page = 1;
                pianoRollWindow.Show();
                ((PianoRoll)pianoRollWindow.Content).InitializePianoRollWindowAsync();
                var parts = AddParts(project, Parts);
                var tracks = mainVm.TracksViewModel;
                tracks.TickWidth = 0.1;
                document.ExecuteCmd(new LoadPartNotification(parts[0], project, 0));
                var notesVm = model.NotesViewModel;
                notesVm.TickWidth = 0.3;
                // The view starts in the first part and ends in the gap after it.
                notesVm.TickOffset = notesVm.ClampTickOffset(parts[0].Duration - notesVm.ViewportTicks / 2);
                HeadlessUi.Flush();
                var partsCanvas = Assert.IsAssignableFrom<Canvas>(mainWindow.FindControl<Canvas>("partsCanvas"));
                // The top of the view's frame, inside the first part and in the gap after it.
                double viewEnd = parts[0].position + notesVm.TickOffset + notesVm.ViewportTicks;
                Point Frame(double tick, double dy) => partsCanvas.TranslatePoint(
                    tracks.TickTrackToPoint((int)tick, 0) + new Point(0, 1 + dy), mainWindow)!.Value;
                int Brightness(Color color) => color.R + color.G + color.B;
                HeadlessUi.SaveScreenshot(mainWindow, $"{nameof(PianoRollTrackTest)}-PartsPanel");
                double gapTick = (parts[0].End + viewEnd) / 2;
                Assert.True(viewEnd > parts[0].End + 240, "The view doesn't reach past the part");
                // Its white border shows by the dark outline around it, on the background between the parts.
                int frame = Enumerable.Range(-4, 9).Min(dy => Brightness(PixelAt(mainWindow, Frame(gapTick, dy))));
                int background = Brightness(PixelAt(mainWindow, Frame(gapTick, tracks.TrackHeight / 2)));
                Assert.True(frame < background - 30, $"No frame past the part ({frame} on {background})");
                HeadlessUi.SaveScreenshot(mainWindow, $"{nameof(PianoRollTrackTest)}-PartsPanel");
            } finally {
                pianoRollWindow.Close();
                (pianoRollWindow.Content as PianoRoll)?.Dispose();
                mainWindow.Closing -= mainWindow.WindowClosing;
                mainWindow.Close();
                document.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                Core.Util.Preferences.Default.PreRender = preRender;
            }
        });
    }
}
