using System;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Transcribe;
using OpenUtau.Core.Ustx;
using Xunit;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.UiTest {
    public class PitchExtractionTest {
        static void WithProject(Action<UProject> test) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            try {
                var project = Expr.Create();
                project.tempos[0].bpm = 120;
                project.tempos.Add(new UTempo(960, 60));
                project.timeAxis.BuildSegments(project);
                project.tracks[0].TrackName = "Voice";
                project.tracks.Add(new UTrack("Voice") { TrackNo = 1 });
                doc.ExecuteCmd(new LoadProjectNotification(project));
                test(project);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
            }
        });

        static UVoicePart AddPart(UProject project, int track, int position, int tone = 60) {
            var part = new UVoicePart { trackNo = track, position = position, Duration = 480 };
            var note = project.CreateNote(tone, 0, 480);
            note.lyric = "la";
            part.notes.Add(note);
            project.parts.Add(part);
            return part;
        }

        static RmvpeFrameTrack Frames(int count) => new(Enumerable.Repeat(60.25f, count).ToArray(),
            Enumerable.Repeat(true, count).ToArray(), .01);

        [Fact]
        public void PitchOnlyUsesExistingNotesAndOneUndoAcrossTempoChange() => WithProject(project => {
            var doc = DocManager.Inst;
            var other = AddPart(project, 0, 120);
            var first = AddPart(project, 1, 120);
            var second = AddPart(project, 1, 960, 61);
            var later = AddPart(project, 1, 1920);
            var note = second.notes.Single();
            note.tuning = 10;
            var original = new UCurve(project.expressions[Expr.PITD]) {
                xs = [0, 50, 80, 480], ys = [16, 16, 42, 42], breaks = [65],
            };
            var dyn = new UCurve(project.expressions[Expr.DYN]) { xs = [0, 300], ys = [10, 20] };
            first.curves.AddRange([original, dyn]);
            var track = Frames(150);
            Array.Fill(track.VoicedFrames, false, 20, 10);
            var request = new AssistantTranscribeRequest {
                Target = TranscribeTarget.PitchOnly, PitchTarget = project.tracks[1], OffsetSeconds = .25,
            };
            var preview = new RmvpeTranscribeEngine().BuildResult(new RmvpeRunResult(track, [], 1.5, .1), request);
            Assert.True(preview.Ok);
            Assert.Empty(preview.Notes);
            Assert.False(doc.GetUndoState(out _));
            var written = AssistantTranscribeService.Shared.Apply(request, preview, project, other);
            Assert.True(written.Ok, written.Summary);
            Assert.Equal(2, project.tracks.Count);
            Assert.Equal(4, project.parts.Count);
            Assert.Empty(other.curves);
            Assert.Empty(later.curves);
            Assert.Same(dyn, first.curves[1]);
            Assert.Same(note, Assert.Single(second.notes));
            Assert.Equal((61, 0, 480, "la"), (note.tone, note.position, note.duration, note.lyric));
            var curve = first.curves[0];
            Assert.Equal(0, curve.Sample(65));
            Assert.Contains(65, curve.breaks);
            Assert.Equal(42, curve.Sample(119));
            Assert.Equal(25, curve.Sample(120));
            Assert.Equal(42, curve.Sample(340)); // 无声帧保留手绘值
            Assert.Equal(25, curve.Sample(460));
            var next = Assert.Single(second.curves);
            Assert.Equal(-85, next.Sample(350));
            Assert.Equal(0, next.Sample(360)); // 60 BPM 下精确结束于 1.75 s
            Assert.False(doc.HasOpenUndoGroup);
            doc.Undo();
            Assert.Same(original, first.curves[0]);
            Assert.Empty(second.curves);
            Assert.False(doc.GetUndoState(out _));
            doc.Redo();
            Assert.Equal(25, first.curves[0].Sample(120));
            Assert.Equal(-85, Assert.Single(second.curves).Sample(350));
        });

        [Fact]
        public void PartialFinalFrameStopsAtTheAudioEndAfterNegativeOffset() => WithProject(project => {
            var part = AddPart(project, 0, 0);
            part.curves.Add(new UCurve(project.expressions[Expr.PITD]) { xs = [0, 100], ys = [37, 37] });
            var request = new AssistantTranscribeRequest {
                Target = TranscribeTarget.PitchOnly, PitchTarget = project.tracks[0], OffsetSeconds = -.01,
            };
            var run = new RmvpeRunResult(Frames(3), [], .025, 0);
            var preview = new RmvpeTranscribeEngine().BuildResult(run, request);
            var written = AssistantTranscribeService.Shared.Apply(request, preview, project, null);
            Assert.True(written.Ok, written.Summary);
            var curve = Assert.Single(part.curves);
            Assert.Equal(25, curve.Sample(14));
            Assert.Equal(37, curve.Sample(15)); // 15 ms = 14.4 ticks，末帧不可向后补足 10 ms。
            DocManager.Inst.Undo();
            Assert.Equal(37, Assert.Single(part.curves).Sample(14));
        });

        [Fact]
        public void MissingTargetSilenceAndNoOverlapNeverCreateNotesOrHistory() => WithProject(project => {
            var part = AddPart(project, 0, 0);
            var service = AssistantTranscribeService.Shared;
            var frames = Frames(8);
            var preview = new AssistantTranscribeResult(true, "", []) { PitchTrack = frames };
            var request = new AssistantTranscribeRequest { Target = TranscribeTarget.PitchOnly };
            foreach (var track in new UTrack?[] { null, new UTrack("Voice"), project.tracks[1] }) {
                Assert.False(service.Apply(request with { PitchTarget = track }, preview, project, part).Ok);
            }
            request = request with { PitchTarget = project.tracks[0] };
            Assert.False(service.Apply(request with { OffsetSeconds = 2 }, preview, project, part).Ok);
            Array.Fill(frames.VoicedFrames, false);
            Assert.False(service.Apply(request, preview, project, part).Ok);
            Assert.False(new RmvpeTranscribeEngine().BuildResult(new RmvpeRunResult(frames, [], .08, 0), request).Ok);
            Assert.Empty(part.curves);
            Assert.Single(part.notes);
            Assert.Single(project.parts);
            Assert.Equal(2, project.tracks.Count);
            Assert.False(DocManager.Inst.GetUndoState(out _));
        });

        [Fact]
        public void ClipFiltersTracksAndReverseMenuOnlyChangesRequestedPart() => WithProject(project => {
            var first = AddPart(project, 1, 120);
            var second = AddPart(project, 1, 640);
            AddPart(project, 0, 0);
            var source = new UWavePart { position = 480, skip = 240, trim = 120, fileDurationMs = 1000 };
            source.Validate(default, project, project.tracks[0]);
            var target = Assert.Single(PitchTrackOption.ForProject(project, source));
            Assert.Equal("2. Voice", target.Label);
            var result = new RmvpeResult { MidiPitch = Frames(100).MidiPitch };
            var axis = project.timeAxis;
            Assert.Equal(1, result.ApplyToTrack(project, target.Track, axis.TickPosToMsPos(source.position),
                axis.TickPosToMsPos(source.End), second));
            Assert.Empty(first.curves);
            var curve = Assert.Single(second.curves);
            Assert.Equal(25, curve.Sample(100));
            Assert.Equal(0, curve.Sample(source.End - second.position));
            DocManager.Inst.Undo();
        });

        sealed class ClipExtractor : MidiExtractor<object> {
            protected override int ExpectedSampleRate => AudioSlicer.SampleRate;
            protected override System.Collections.Generic.List<TranscribedNote> TranscribeWaveform(float[] samples, object options) =>
                [new((float)samples.Length / ExpectedSampleRate, 60, true)];
            protected override void DisposeManaged() { }
        }

        [Fact]
        public void NotesOnlyUsesTheVisibleClipNotTheWholeFile() => WithProject(project => {
            var folder = Directory.CreateTempSubdirectory("nextutau-clip-");
            try {
                var path = Path.Combine(folder.FullName, "source.wav");
                Core.Format.Wave.WriteMono16Wav(path, new float[44100]);
                var wave = new UWavePart { FilePath = path, position = 240, skip = 240, trim = 120 };
                wave.Load(project);
                wave.Peaks.GetAwaiter().GetResult();
                using var engine = new ClipExtractor();
                var part = engine.Transcribe(project, wave, null, null, null, (_, _) => { })!;
                Assert.Equal(wave.position, part.position);
                Assert.Equal(wave.End, part.position + Assert.Single(part.notes).End);
                Assert.Empty(part.curves);
            } finally {
                folder.Delete(true);
            }
        });

        [Fact]
        public void RealModelCanWriteFromClipAndSidebarWithoutNotesModel() => WithProject(project => {
            if (!RmvpeTranscriber.IsInstalled()) {
                Assert.Skip("Requires the local RMVPE model.");
                return;
            }
            var doc = DocManager.Inst;
            var folder = Directory.CreateTempSubdirectory("nextutau-pit-");
            var window = new MainWindow { Width = 1360, Height = 820 };
            try {
                var path = Path.Combine(folder.FullName, "tone.wav");
                var samples = new float[44100];
                for (int i = 0; i < samples.Length; i++) {
                    double phase = Math.Tau * i * (i < 11025 ? 330 : 267) / 44100;
                    samples[i] = (float)(.45 * Math.Sin(phase) + .2 * Math.Sin(2 * phase) + .1 * Math.Sin(3 * phase));
                }
                Core.Format.Wave.WriteMono16Wav(path, samples);
                var wave = new UWavePart { FilePath = path, position = 240, skip = 240, trim = 120 };
                wave.Load(project);
                wave.Peaks.GetAwaiter().GetResult();
                project.parts.Add(wave);
                var first = AddPart(project, 1, 120);
                var second = AddPart(project, 1, 660);
                window.Show();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                ((MainWindowViewModel)window.DataContext!).Page = 1;
                HeadlessUi.Flush();
                HeadlessUi.Errors.Clear();
                var canvas = window.FindControl<PartsCanvas>("partsCanvas")!;
                var clip = canvas.Children.OfType<PartControl>().Single(c => c.part == wave);
                var point = clip.TranslatePoint(new Point(clip.Bounds.Width / 2, clip.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                HeadlessUi.Flush();
                var menu = canvas.ContextMenu!;
                var item = Assert.Single(menu.Items.OfType<MenuItem>(), i => Equals(i.Header, window.FindResource("context.part.extractpitchto")));
                Assert.True(item.IsVisible);
                var destination = Assert.Single(item.Items.OfType<MenuItemViewModel>());
                Assert.Equal("2. Voice", destination.Header);
                destination.Command!.Execute(null);
                menu.Close();
                void WaitFor(Func<bool> done) => Assert.True(SpinWait.SpinUntil(() => {
                    HeadlessUi.Flush();
                    return done();
                }, TimeSpan.FromSeconds(45)), string.Join("\n", HeadlessUi.Errors.Snapshot()));
                WaitFor(() => first.curves.Count > 0 || HeadlessUi.Errors.Snapshot().Count > 0);
                Assert.Empty(HeadlessUi.Errors.Snapshot());
                Assert.Equal(0, first.curves[0].Sample(110));
                Assert.InRange(first.curves[0].Sample(240), 5, 80);
                Assert.Equal(0, Assert.Single(second.curves).Sample(wave.End - second.position));
                doc.Undo();
                Assert.Empty(first.curves);
                Assert.Empty(second.curves);

                window.FindControl<Button>("AssistantToggleButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var panel = window.FindControl<AssistantSidebar>("AssistantPanel")!;
                panel.ViewModel.SelectedTab = AssistantSidebarTab.Transcribe;
                var vm = panel.ViewModel.Transcribe;
                vm.SetAudioPath(path);
                vm.ModeIndex = 1;
                vm.SelectedPitchTarget = Assert.Single(vm.PitchTargets);
                vm.MinNoteMs = 10000;
                vm.StartCommand.Execute(null);
                WaitFor(() => !vm.IsRunning);
                Assert.True(vm.CanWrite, vm.StatusText);
                Assert.Empty(first.curves);
                vm.WriteCommand.Execute(null);
                Assert.InRange(Assert.Single(first.curves).Sample(300), 5, 80);
                Assert.Equal(3, project.parts.Count);
                Assert.Equal(2, project.tracks.Count);
                doc.Undo();
                Assert.Empty(first.curves);
                Assert.Empty(second.curves);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(Expr.Create()));
                window.Close();
                folder.Delete(true);
            }
        });

        [Fact]
        public void SidebarModesKeepTrackIdentityAndNotesOnlyDoesNotWritePitch() => WithProject(project => {
            var first = AddPart(project, 0, 120);
            var second = AddPart(project, 1, 120);
            var context = new AssistantContext { Project = project, Part = first };
            var window = new MainWindow { Width = 1440, Height = 900 };
            try {
                window.Show();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
                ((MainWindowViewModel)window.DataContext!).Page = 1;
                HeadlessUi.Flush();
                window.FindControl<Button>("AssistantToggleButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var panel = window.FindControl<AssistantSidebar>("AssistantPanel")!;
                panel.ViewModel.SelectedTab = AssistantSidebarTab.Transcribe;
                var vm = panel.ViewModel.Transcribe;
                vm.UpdateContext(context);
                vm.SetAudioPath("test.wav");
                HeadlessUi.Flush();
                var mode = panel.FindControl<ComboBox>("TranscribeMode")!;
                var tracks = panel.FindControl<ComboBox>("PitchTargetTrack")!;
                Assert.Equal(2, mode.SelectedIndex);
                mode.SelectedIndex = 1;
                HeadlessUi.Flush();
                Assert.True(tracks.IsEffectivelyVisible);
                Assert.Equal(2, tracks.ItemCount);
                tracks.SelectedIndex = 1;
                HeadlessUi.Flush();
                Assert.Equal(TranscribeTarget.PitchOnly, vm.BuildRequest().Target);
                Assert.Same(project.tracks[1], vm.BuildRequest().PitchTarget);
                HeadlessUi.SaveScreenshot(window, "PitchOnlyTarget");
                project.parts.Remove(second);
                vm.UpdateContext(context);
                HeadlessUi.Flush();
                Assert.Null(vm.BuildRequest().PitchTarget);
                Assert.False(vm.CanRun);
                mode.SelectedIndex = 0;
                HeadlessUi.Flush();
                Assert.False(tracks.IsEffectivelyVisible);
                var notesOnly = vm.BuildRequest();
                Assert.Equal(0, notesOnly.PitchCurveAmount);
                var preview = new AssistantTranscribeResult(true, "", [new(0, 120, 60, 1)]) { PitchTrack = Frames(20) };
                Assert.True(AssistantTranscribeService.Shared.Apply(notesOnly, preview, project, first).Ok);
                var created = Assert.IsType<UVoicePart>(project.parts.Last());
                Assert.Empty(created.curves);
                Assert.Single(created.notes);
                DocManager.Inst.Undo();
            } finally {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Expr.Create()));
                window.Close();
            }
        });
    }
}
