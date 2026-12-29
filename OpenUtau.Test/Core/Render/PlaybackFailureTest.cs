using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Audio;
using OpenUtau.Core.Render;
using Xunit;

namespace OpenUtau.Core {
    [Collection(RenderSingletonCollection.Name)]
    public class PlaybackFailureTest {
        sealed class BrokenOutput : IAudioOutput {
            public readonly Exception Failure = new InvalidOperationException("Device unavailable");
            public int CleanupThread;
            bool attempted;
            public PlaybackState PlaybackState => PlaybackState.Stopped;
            public int DeviceNumber => 0;
            public long GetPosition() => 0;
            public List<AudioOutputDevice> GetOutputDevices() => new();
            public void SelectDevice(Guid guid, int deviceNumber) { }
            public void Init(ISampleProvider sampleProvider) {
                attempted = true;
                throw Failure;
            }
            public void Stop() {
                if (attempted) CleanupThread = Environment.CurrentManagedThreadId;
            }
            public void Play() { }
            public void Pause() { }
            public void Dispose() { }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void StartupFailureReleasesTransportBeforeDispatchAndIgnoresObsoleteErrors(bool superseded) {
            var doc = DocManager.Inst;
            var playback = PlaybackManager.Inst;
            var originalOutput = playback.AudioOutput;
            var originalSink = doc.CommandSink;
            var originalPost = doc.PostOnUIThread;
            var project = Format.Ustx.Create();
            project.timeAxis.BuildSegments(project);
            var originalProject = doc.TakeProjectForTest(project);
            var output = new BrokenOutput();
            using var posted = new BlockingCollection<Action>();
            var commands = new ConcurrentQueue<UCommand>();
            try {
                doc.CommandSink = commands.Enqueue;
                doc.PostOnUIThread = posted.Add;
                playback.AudioOutput = output;
                playback.Play(project, 0);
                Assert.True(posted.TryTake(out var deliver, TimeSpan.FromSeconds(5)));
                Assert.False(playback.StartingToPlay);
                Assert.False(playback.PlayingMaster);
                Assert.NotEqual(0, output.CleanupThread);
                Assert.NotEqual(Environment.CurrentManagedThreadId, output.CleanupThread);
                if (superseded) playback.CancelActiveRender();
                deliver!();
                Assert.DoesNotContain(commands, cmd => cmd is ErrorMessageNotification);
                if (superseded) {
                    Assert.DoesNotContain(commands, cmd => cmd is ToastNotification);
                } else {
                    Assert.Contains(commands, cmd => cmd is ProgressBarNotification { Progress: 0, Info: "" });
                    var toast = Assert.IsType<ToastNotification>(Assert.Single(commands, cmd => cmd is ToastNotification));
                    Assert.Same(output.Failure, Assert.IsType<MessageCustomizableException>(toast.e).SubstanceException);
                }
            } finally {
                playback.CancelActiveRender();
                playback.AudioOutput = originalOutput;
                doc.TakeProjectForTest(originalProject);
                doc.PostOnUIThread = originalPost;
                doc.CommandSink = originalSink;
            }
        }

        [Fact]
        public void RenderErrorsKeepDetailsButCancellationDoesNotCreateAPrompt() {
            var cancelled = new OperationCanceledException();
            Assert.Null(PlaybackManager.PlaybackFailureNotification(new AggregateException(cancelled)));
            var cause = new ResamplerFailedException("render failed");
            var toast = PlaybackManager.PlaybackFailureNotification(new AggregateException(cancelled, cause));
            Assert.Equal("Error", toast!.type);
            var details = Assert.IsType<MessageCustomizableException>(toast.e);
            Assert.Same(cause, details.SubstanceException);
            Assert.Contains("errors.resampler.failed.message", details.TranslatableMessage);
        }
    }
}
