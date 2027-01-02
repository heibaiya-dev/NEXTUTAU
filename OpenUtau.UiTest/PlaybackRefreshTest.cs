using System;
using System.Linq;
using System.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    // The headless app shares one transport. The timer test yields the UI thread
    // between checks, so another test must not replace its project mid-playback.
    [CollectionDefinition(nameof(PlaybackRefreshCollection), DisableParallelization = true)]
    public class PlaybackRefreshCollection { }

    [Collection(nameof(PlaybackRefreshCollection))]
    public class PlaybackRefreshTest {
        [Fact]
        public void CursorMovesWithoutChangingTrackExtentsOrWindowTitle() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            int scroll = Preferences.Default.PlaybackAutoScroll;
            var project = Core.Format.Ustx.Create();
            try {
                Preferences.Default.PlaybackAutoScroll = 0;
                doc.ExecuteCmd(new LoadProjectNotification(project));
                using var model = new MainWindowViewModel();
                var tracks = model.TracksViewModel;
                doc.ExecuteCmd(new SetPlayPosTickNotification(0));
                int extents = 0, visibility = 0, titles = 0;
                tracks.PropertyChanged += (_, change) => {
                    if (change.PropertyName is nameof(tracks.TickCount) or nameof(tracks.TrackCount)
                            or nameof(tracks.HScrollBarMax) or nameof(tracks.VScrollBarMax)) extents++;
                    if (change.PropertyName == nameof(tracks.ShowWidePlayPosBar)) visibility++;
                };
                model.PropertyChanged += (_, change) => {
                    if (change.PropertyName == nameof(model.Title)) titles++;
                };
                for (int tick = 1; tick <= 120; tick++) {
                    doc.ExecuteCmd(new SetPlayPosTickNotification(tick));
                    tracks.RefreshPlaybackHighlightVisibility();
                }
                Assert.Equal(120 * tracks.TickWidth, tracks.PlayPosX);
                Assert.Equal(0, extents);
                Assert.Equal(0, visibility);
                Assert.Equal(0, titles);

                doc.ExecuteCmd(new SetRangeSelectionNotification(20, 90));
                Assert.True(tracks.ShowWidePlayPosBar);
                Assert.Equal(1, visibility);
                int beforeSave = titles;
                project.FilePath = "playback-test.ustx";
                project.Saved = true;
                doc.ExecuteCmd(new SetPlayPosTickNotification(121));
                Assert.Equal(beforeSave + 1, titles);
                Assert.Contains(project.FilePath, model.Title);
            } finally {
                project.FilePath = string.Empty;
                Preferences.Default.PlaybackAutoScroll = scroll;
                doc.ExecuteCmd(new LoadProjectNotification(previous));
            }
        });

        [Fact]
        public void RenderBurstChangesOnlyTheLastProgressNotTheDocumentLayout() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var project = Core.Format.Ustx.Create();
            var part = new UVoicePart { trackNo = 0 };
            project.parts.Add(part);
            try {
                doc.ExecuteCmd(new LoadProjectNotification(project));
                using var model = new MainWindowViewModel();
                var tracks = model.TracksViewModel;
                int extents = 0, titles = 0, progress = 0;
                tracks.PropertyChanged += (_, change) => {
                    if (change.PropertyName is nameof(tracks.TickCount) or nameof(tracks.TrackCount)
                            or nameof(tracks.HScrollBarMax) or nameof(tracks.VScrollBarMax)) extents++;
                };
                model.PropertyChanged += (_, change) => {
                    if (change.PropertyName == nameof(model.Title)) titles++;
                    if (change.PropertyName == nameof(model.ProgressText)) progress++;
                };
                doc.ExecuteCmd(new RebuildPhraseBlocksNotification(part));
                for (int i = 1; i <= 1000; ++i) {
                    doc.ExecuteCmd(new ProgressBarNotification(i / 10.0, $"phrase {i}"));
                    doc.ExecuteCmd(new PhraseRenderStateNotification(part, i - 1, i, true));
                }
                doc.ExecuteCmd(new PartRenderedNotification(part));
                HeadlessUi.Flush();
                Assert.Equal("phrase 1000", model.ProgressText);
                Assert.True(extents == 0 && titles == 0 && progress == 1,
                    $"extent changes: {extents}, title changes: {titles}, progress changes: {progress}");
                doc.ExecuteCmd(new ProgressBarNotification(0, string.Empty));
                HeadlessUi.Flush();
                Assert.Empty(model.ProgressText);
                Assert.Equal(0, model.Progress);
                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                Assert.True(extents > 0 && titles > 0);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
            }
        });

        [Fact]
        public void WaveformClipsOutOfRangePeaksToTheAllocatedColumn() {
            var pixels = new int[12];
            PartControl.DrawPeak(pixels, 3, 1, 149, -42);
            PartControl.DrawPeak(pixels, 3, 2, 200, 210);
            PartControl.DrawPeak(pixels, 3, 0, -100, -1);
            Assert.Equal(new[] { 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0 }, pixels);
        }

        [Fact]
        public void TrackHeightDoesNotGrowWithTrackCount() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var project = Core.Format.Ustx.Create();
            while (project.tracks.Count < 200) project.tracks.Add(new UTrack { TrackNo = project.tracks.Count });
            try {
                doc.ExecuteCmd(new LoadProjectNotification(project));
                using var tracks = new TracksViewModel { Bounds = new Avalonia.Rect(0, 0, 640, 336) };
                tracks.SetTrackHeight(84);
                Assert.Equal(84, tracks.TrackHeight);
                tracks.SetTrackHeight(400);
                Assert.Equal(tracks.TrackHeightMax, tracks.TrackHeight);
                Assert.True(tracks.VScrollBarMax > 190);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
            }
        });

        [Fact]
        public void IdleClockRestartsForPlaybackAndClearsTheLastMeter() {
            MainWindow? window = null;
            UProject? previous = null;
            bool previousOutput = false;
            void WaitFor(string name, Func<bool> condition) {
                string state = string.Empty;
                bool success = SpinWait.SpinUntil(() => {
                    bool ready = false;
                    HeadlessUi.Run(() => {
                        // Polling a headless session alone does not dispatch due timers.
                        HeadlessUi.Flush();
                        ready = condition();
                        state = $"{name}, timer={window?.PlaybackTimerRunning}, playing={PlaybackManager.Inst.PlayingMaster}, starting={PlaybackManager.Inst.StartingToPlay}";
                    });
                    return ready;
                }, TimeSpan.FromSeconds(5));
                Assert.True(success, state);
            }
            try {
                HeadlessUi.Run(() => {
                    MainWindowTest.InitCore();
                    previous = DocManager.Inst.Project;
                    previousOutput = Preferences.Default.UseSystemDefaultAudioDevice;
                    Preferences.Default.UseSystemDefaultAudioDevice = true;
                    PlaybackManager.Inst.CancelActiveRender();
                    window = new MainWindow();
                    window.Show();
                    DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                    ((MainWindowViewModel)window.DataContext!).Page = 1;
                    HeadlessUi.Flush();
                });
                WaitFor("initial idle", () => !window!.PlaybackTimerRunning);
                HeadlessUi.Run(() => PlaybackManager.Inst.Play(DocManager.Inst.Project, 0));
                WaitFor("play", () => window!.PlaybackTimerRunning && !PlaybackManager.Inst.StartingToPlay);
                TrackHeaderViewModel? meter = null;
                HeadlessUi.Run(() => {
                    var canvas = window!.GetVisualDescendants().OfType<TrackHeaderCanvas>().Single();
                    var header = canvas.GetVisualDescendants().OfType<TrackHeader>().Single();
                    var tracks = ((MainWindowViewModel)window.DataContext!).TracksViewModel;
                    meter = header.ViewModel!;
                    // A silent track has no peak. Its bound level should update only
                    // when it intersects the viewport or playback ends.
                    tracks.TrackOffset = 2;
                    HeadlessUi.Flush();
                    Assert.True(header.Bounds.Bottom <= 0);
                    meter.PlaybackLevel = 0.75;
                    canvas.UpdatePlaybackLevels();
                    Assert.Equal(0.75, meter.PlaybackLevel);
                    tracks.TrackOffset = 0;
                    HeadlessUi.Flush();
                    canvas.UpdatePlaybackLevels();
                    Assert.Equal(0, meter.PlaybackLevel);
                    meter.PlaybackLevel = 0.75;
                    PlaybackManager.Inst.PausePlayback();
                });
                WaitFor("pause", () => !window!.PlaybackTimerRunning && meter!.PlaybackLevel == 0);
                HeadlessUi.Run(() => {
                    PlaybackManager.Inst.Play(DocManager.Inst.Project, 0);
                    Assert.True(window!.PlaybackTimerRunning);
                    meter!.PlaybackLevel = 0.75;
                    PlaybackManager.Inst.CancelActiveRender();
                });
                WaitFor("stop", () => !window!.PlaybackTimerRunning && meter!.PlaybackLevel == 0);
            } finally {
                HeadlessUi.Run(() => {
                    PlaybackManager.Inst.CancelActiveRender();
                    Preferences.Default.UseSystemDefaultAudioDevice = previousOutput;
                    window?.Close();
                    if (previous != null) DocManager.Inst.ExecuteCmd(new LoadProjectNotification(previous));
                });
            }
        }
    }
}
