using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    public class AudioSeparationTest {
        static void WithProject(Action<UProject, string> test) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var folder = Directory.CreateTempSubdirectory("nextutau-separation-");
            try {
                var project = Core.Format.Ustx.Create();
                project.FilePath = Path.Combine(folder.FullName, "song.ustx");
                doc.ExecuteCmd(new LoadProjectNotification(project));
                test(project, folder.FullName);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(recursive: true);
            }
        });

        static UWavePart AddWave(UProject project, string name, int position) {
            string path = Path.Combine(Path.GetDirectoryName(project.FilePath)!, name);
            if (!File.Exists(path)) Core.Format.Wave.WriteMono16Wav(path, new float[44100]);
            var part = new UWavePart {
                FilePath = path, position = position, skip = 20, trim = 37, fadein = 45, fadeout = 83,
            };
            part.Load(project);
            part.Peaks.GetAwaiter().GetResult();
            project.parts.Add(part);
            return part;
        }

        static void WaitFor(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(() => {
            HeadlessUi.Flush();
            return condition();
        }, TimeSpan.FromSeconds(8)));

        [Fact]
        public void WholeTrackReusesSlicesPreservesEditsAndTransfersSoloInOneUndoStep() => WithProject((project, folder) => {
            var doc = DocManager.Inst;
            var source = project.tracks[0];
            source.Solo = true;
            source.Volume = -3;
            source.Pan = 25;
            var first = AddWave(project, "mix.wav", 240);
            var second = AddWave(project, "mix.wav", 1680);
            second.fadein = 0;
            second.trim = 140;
            second.Validate(default, project, source);
            project.tracks.Add(new UTrack("Other") { TrackNo = 1 });
            var other = new UVoicePart { trackNo = 1, Duration = 960 };
            project.parts.Add(other);
            var originalBytes = File.ReadAllBytes(first.FilePath);
            var directory = Directory.CreateDirectory(Path.Combine(folder, "Separated Audio"));
            string existing = Path.Combine(directory.FullName, "mix-instrumental.wav");
            File.WriteAllText(existing, "previous export");

            using var request = WavePartSeparation.Capture(source)!;
            Assert.True(request.MuteSource);
            int count = 0;
            var job = request.ApplyAsync(false, "Instrumental", "context.part.removevocals", (input, output, vocals, progress, token) => {
                count++;
                Assert.False(vocals);
                Assert.Equal(first.FilePath, input);
                Assert.NotEqual(input, output);
                File.Copy(input, output, overwrite: true);
                return Task.CompletedTask;
            }, new Progress<(string, double)>());
            WaitFor(() => job.IsCompleted);
            var result = job.GetAwaiter().GetResult();
            Assert.Equal(1, count);
            Assert.True(source.Mute && source.Muted && !source.Solo);
            Assert.True(result.Solo && !result.Muted);
            Assert.Equal(source.Volume, result.Volume);
            Assert.Equal(source.Pan, result.Pan);
            Assert.Equal(2, other.trackNo);
            var parts = project.parts.OfType<UWavePart>().Where(p => p.trackNo == result.TrackNo).ToArray();
            Assert.Equal(2, parts.Length);
            Assert.Same(parts[0].Samples, parts[1].Samples);
            Assert.NotEqual(parts[0].Id, parts[1].Id);
            foreach (var (before, after) in new[] { first, second }.Zip(parts)) {
                Assert.NotEqual(before.Id, after.Id);
                Assert.Equal((before.position, before.Duration, before.skip, before.trim, before.fadein, before.fadeout),
                    (after.position, after.Duration, after.skip, after.trim, after.fadein, after.fadeout));
                after.BeforeSave(project, result);
                Assert.Equal(Path.Combine("Separated Audio", "mix-instrumental (2).wav"), after.relativePath);
                Assert.True(File.Exists(after.FilePath));
            }
            Assert.Equal("previous export", File.ReadAllText(existing));
            Assert.Equal(originalBytes, File.ReadAllBytes(first.FilePath));
            Assert.True(doc.GetUndoState(out var key));
            Assert.Equal("context.part.removevocals", key);
            doc.Undo();
            Assert.False(doc.GetUndoState(out _));
            Assert.True(source.Solo && !source.Mute && !source.Muted);
            Assert.Equal(1, other.trackNo);
            Assert.Equal(new UPart[] { first, second, other }, project.parts);
            doc.Redo();
            Assert.Same(result, project.tracks[1]);
            Assert.True(source.Muted && result.Solo);
            Assert.All(parts, part => Assert.True(File.Exists(part.FilePath)));
        });

        [Theory]
        [InlineData("cancel")]
        [InlineData("fail")]
        [InlineData("switch")]
        [InlineData("edit")]
        [InlineData("fade")]
        public void AbortedSecondFileLeavesNoOutputsOrPartialTrack(string stop) => WithProject((project, folder) => {
            var doc = DocManager.Inst;
            var first = AddWave(project, "a.wav", 0);
            AddWave(project, "b.wav", 1200);
            var source = project.tracks[0];
            using var request = WavePartSeparation.Capture(source)!;
            int count = 0;
            var job = request.ApplyAsync(true, "Vocals", "context.part.removeaccompaniment", (input, output, vocals, progress, token) => {
                File.Copy(input, output, overwrite: true);
                if (++count == 2) {
                    if (stop == "cancel") request.Cancel();
                    if (stop == "fail") throw new IOException("test failure");
                    if (stop == "switch") doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                    if (stop == "fade") first.fadein++;
                    if (stop == "edit") {
                        doc.StartUndoGroup();
                        doc.ExecuteCmd(new MovePartCommand(project, first, 480, 0));
                        doc.EndUndoGroup();
                    }
                }
                // Even a backend returning a late success must not commit a cancelled request.
                return Task.CompletedTask;
            }, new Progress<(string, double)>());
            WaitFor(() => job.IsCompleted);
            Assert.Equal(2, count);
            if (stop == "fail") Assert.IsType<IOException>(job.Exception?.GetBaseException());
            else Assert.True(job.IsCanceled);
            Assert.Equal(stop is "switch" or "edit" or "fade", request.ProjectChanged);
            Assert.False(doc.HasOpenUndoGroup);
            Assert.Equal(stop == "edit", doc.GetUndoState(out _));
            Assert.Equal(stop == "edit" ? 480 : 0, first.position);
            Assert.Single(doc.Project.tracks);
            Assert.Single(project.tracks);
            Assert.False(source.Mute);
            Assert.Equal(2, project.parts.Count);
            Assert.False(Directory.Exists(Path.Combine(folder, "Separated Audio")));
        });

        [Fact]
        public void SingleClipMutesOnlyWhenItIsTheEntireTrack() => WithProject((project, folder) => {
            var track = project.tracks[0];
            Assert.Null(WavePartSeparation.Capture(track));
            var part = AddWave(project, "solo.wav", 240);
            using (var single = WavePartSeparation.Capture(track, part)!) Assert.True(single.MuteSource);
            project.parts.Add(new UVoicePart { trackNo = 0, position = 1440, Duration = 480 });
            using var mixed = WavePartSeparation.Capture(track)!;
            Assert.False(mixed.MuteSource);
            var job = mixed.ApplyAsync(true, "Vocals", "context.part.removeaccompaniment", (input, output, vocals, progress, token) => {
                File.Copy(input, output, overwrite: true);
                return Task.CompletedTask;
            }, new Progress<(string, double)>());
            WaitFor(() => job.IsCompleted);
            var result = job.GetAwaiter().GetResult();
            Assert.False(track.Mute || track.Muted);
            Assert.Equal(0, part.trackNo);
            Assert.IsType<UWavePart>(Assert.Single(project.parts, p => p.trackNo == result.TrackNo));
        });

        static void RightClick(Window window, Control target) {
            var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            HeadlessUi.Flush();
        }

        [Fact]
        public void HeaderAndClipMenusUseTheClickedScopeAndAllowCancel() => WithProject((project, folder) => {
            var doc = DocManager.Inst;
            var first = AddWave(project, "first.wav", 240);
            var second = AddWave(project, "second.wav", 1440);
            project.tracks.Add(new UTrack("Empty") { TrackNo = 1 });
            var window = new MainWindow { Width = 1280, Height = 800 };
            var modelIds = new List<string>();
            var calls = new List<(string, bool)>();
            window.EnsureSeparationModel = (owner, ids, token) => {
                modelIds.AddRange(ids);
                return Task.FromResult(true);
            };
            window.SeparateAudioFile = (input, output, vocals, progress, token) => {
                calls.Add((input, vocals));
                progress.Report(.5);
                return Task.Delay(Timeout.Infinite, token);
            };
            try {
                window.Show();
                doc.ExecuteCmd(new LoadProjectNotification(project));
                ((MainWindowViewModel)window.DataContext!).Page = 1;
                HeadlessUi.Flush();
                var headers = window.GetVisualDescendants().OfType<TrackHeader>().OrderBy(h => h.TrackNo).ToArray();
                ContextMenu OpenHeader(TrackHeader header) {
                    RightClick(window, header.FindControl<Border>("TrackNoStripe")!);
                    return header.GetVisualDescendants().OfType<Grid>().Single(grid => grid.ContextMenu != null).ContextMenu!;
                }
                MenuItem ActionItem(ContextMenu menu, string key) => Assert.Single(menu.Items.OfType<MenuItem>(),
                    item => Equals(item.Header, window.FindResource(key)));
                var empty = OpenHeader(headers[1]);
                Assert.False(ActionItem(empty, "context.part.removevocals").IsVisible);
                empty.Close();
                var menu = OpenHeader(headers[0]);
                Assert.True(ActionItem(menu, "context.part.removeaccompaniment").IsVisible);
                var instrumental = ActionItem(menu, "context.part.removevocals");
                Assert.True(instrumental.IsVisible);
                HeadlessUi.SaveScreenshot(window, "SeparateAudioTrackMenu");
                instrumental.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                HeadlessUi.Flush();
                var dialog = Assert.Single(window.OwnedWindows.OfType<AudioSeparationDialog>());
                Assert.Equal(.25, dialog.FindControl<ProgressBar>("Progress")!.Value);
                HeadlessUi.SaveScreenshot(dialog, "SeparateAudioProgress");
                Assert.Equal((first.FilePath, false), Assert.Single(calls));
                dialog.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitFor(() => !Directory.Exists(Path.Combine(folder, "Separated Audio")));
                Assert.False(doc.GetUndoState(out _));
                Assert.False(project.tracks[0].Mute);

                window.SeparateAudioFile = (input, output, vocals, progress, token) => {
                    calls.Add((input, vocals));
                    File.Copy(input, output, overwrite: true);
                    return Task.CompletedTask;
                };
                var canvas = window.FindControl<PartsCanvas>("partsCanvas")!;
                RightClick(window, canvas.Children.OfType<PartControl>().Single(control => control.part == second));
                var clipMenu = canvas.ContextMenu!;
                Assert.True(ActionItem(clipMenu, "context.part.removevocals").IsVisible);
                var vocals = ActionItem(clipMenu, "context.part.removeaccompaniment");
                Assert.Same(second, vocals.CommandParameter);
                HeadlessUi.SaveScreenshot(window, "SeparateClipMenu");
                vocals.Command!.Execute(vocals.CommandParameter);
                clipMenu.Close();
                WaitFor(() => project.tracks.Count == 3);
                Assert.Equal(new[] { "uvr-mdx", "uvr-mdx" }, modelIds);
                Assert.Equal(new[] { (first.FilePath, false), (second.FilePath, true) }, calls);
                Assert.False(project.tracks[0].Mute);
                Assert.Equal(second.position, Assert.Single(project.parts, p => p.trackNo == 1).position);
                doc.Undo();
                Assert.Equal(2, project.tracks.Count);

                var sourceHeader = headers[0].ViewModel!;
                var wholeTrack = window.SeparateAudioAsync(project.tracks[0], vocalsOnly: false);
                WaitFor(() => wholeTrack.IsCompleted);
                Assert.True(sourceHeader.Mute && sourceHeader.Muted);
                Assert.Equal(2, project.parts.Count(part => part.trackNo == 1));
                doc.Undo();
                Assert.False(sourceHeader.Mute || sourceHeader.Muted);
                window.EnsureSeparationModel = (_, _, _) => Task.FromResult(false);
                var declined = window.SeparateAudioAsync(project.tracks[0], vocalsOnly: true);
                WaitFor(() => declined.IsCompleted);
                Assert.Equal(4, calls.Count);
                Assert.Equal(2, project.tracks.Count);
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                window.Close();
            }
        });
    }
}
