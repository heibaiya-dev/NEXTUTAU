using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using OpenUtau.Audio;
using OpenUtau.Classic;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core.DiffSinger {
    [Collection(RenderSingletonCollection.Name)]
    public sealed class DiffSingerPreRenderTest : IDisposable {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        readonly DirectoryInfo root = Directory.CreateTempSubdirectory("OpenUtau.DiffSinger.");
        readonly List<string> waves = [];
        readonly ConcurrentQueue<UCommand> commands = new();
        readonly UProject project = Format.Ustx.Create();
        readonly DocManager doc = DocManager.Inst;
        readonly PlaybackManager playback = PlaybackManager.Inst;
        readonly UProject originalProject;
        readonly Action<UCommand> originalSink;
        readonly Action<Action> originalPost;
        readonly IAudioOutput originalOutput;
        readonly bool originalPreference = Preferences.Default.PreRender;
        readonly DiffSingerSinger singer;

        public DiffSingerPreRenderTest() {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var bank = new Voicebank { File = Path.Combine(root.FullName, VoicebankLoader.kCharTxt), BasePath = root.FullName };
            File.WriteAllText(bank.File, "name=render-test\n");
            File.WriteAllText(Path.Combine(root.FullName, VoicebankLoader.kDsconfigYaml),
                "phonemes: tokens.txt\nacoustic: unavailable.onnx\nhop_size: 441\n");
            File.WriteAllText(Path.Combine(root.FullName, "tokens.txt"), "SP\nA\n");
            VoicebankLoader.LoadVoicebank(bank);
            singer = new DiffSingerSinger(bank);
            project.timeAxis.BuildSegments(project);
            project.tracks[0].Singer = singer;
            project.tracks[0].RendererSettings.Renderer = new DiffSingerRenderer();
            originalProject = doc.TakeProjectForTest(project);
            (originalSink, originalPost, originalOutput) = (doc.CommandSink, doc.PostOnUIThread, playback.AudioOutput);
            doc.CommandSink = commands.Enqueue;
            doc.PostOnUIThread = action => action();
            playback.AudioOutput = new DummyAudioOutput();
            playback.CancelActiveRender();
            playback.MixPlanner.Clear();
            Preferences.Default.PreRender = true;
        }

        // 只提供干声，故意不放 ONNX 模型。若补扫或播放绕开缓存，测试会失败。
        UVoicePart AddPart(int position, int tone) {
            var track = project.tracks[0];
            var part = new UVoicePart { position = position, Duration = 480, trackNo = 0 };
            project.parts.Add(part);
            var note = project.CreateNote(tone, 0, 480);
            note.ExtendedDuration = 480;
            note.lyric = "A";
            part.notes.Add(note);
            var phone = new UPhoneme { Parent = note, rawPhoneme = "A", phoneme = "A" };
            part.phonemes.Add(phone);
            phone.Validate(new ValidateOptions(), project, track, part, note);
            Assert.False(phone.Error);
            var phrase = Assert.Single(RenderPhrase.FromPart(project, track, part));
            part.renderPhrases.Add(phrase);
            var cache = new DiffSingerWaveCache(phrase, singer);
            Directory.CreateDirectory(PathManager.Inst.CachePath);
            waves.Add(cache.WavPath);
            cache.Write(Enumerable.Repeat(tone / 128f, 29106).ToArray(), null);
            return part;
        }

        Task WhenComplete(params UVoicePart[] parts) {
            var pending = new HashSet<UPart>(parts);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            doc.CommandSink = cmd => {
                commands.Enqueue(cmd);
                if (cmd is PartRenderedNotification done) {
                    lock (pending) {
                        if (pending.Remove(done.part) && pending.Count == 0) completed.TrySetResult();
                    }
                }
                if (cmd is ToastNotification error) completed.TrySetException(error.e ?? new Exception(error.ToString()));
            };
            return completed.Task;
        }

        void CheckPcm(UVoicePart part, int tone) {
            var hash = Assert.Single(part.renderPhrases).hash;
            Assert.True(playback.MixPlanner.IsPartReady(part, [hash]));
            Assert.True(playback.MixPlanner.TryGetPhrasePcm(part, hash, out var audio));
            Assert.Equal(tone / 128f, audio.pcm.Buffer[1000]);
            Assert.False(singer.IsAcousticSessionLoaded);
            Assert.False(singer.IsVocoderLoaded);
        }

        [Fact]
        public async Task LoadWithoutPlayingRendersReadyPartsThenPicksUpLatePhrases() {
            var ready = AddPart(0, 60);
            var late = AddPart(4800, 69);
            late.phraseGate.MarkPending(++late.phraseGeneration);
            var first = WhenComplete(ready);
            playback.OnNext(new LoadProjectNotification(project), false);
            await first.WaitAsync(Timeout);
            CheckPcm(ready, 60);
            Assert.False(playback.MixPlanner.TryGetPhrasePcm(late, late.renderPhrases[0].hash, out _));
            var second = WhenComplete(late);
            late.phraseGate.MarkCompleted(late.phraseGeneration);
            playback.OnNext(new PhrasesUpdatedNotification(late), false);
            await second.WaitAsync(Timeout);
            CheckPcm(late, 69);
            Assert.False(playback.PlayingMaster);
            Assert.Equal(2, commands.OfType<PhraseRenderedNotification>().Count());
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task RangePlaybackBackfillsWhilePlayingPausedOrStopped(bool pause, bool stop) {
            var before = AddPart(0, 60);
            var selected = AddPart(2400, 62);
            var after = AddPart(4800, 64);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            doc.PostOnUIThread = action => { action(); started.TrySetResult(); };
            Task finished;
            using (playback.HoldPreRender()) {
                var first = WhenComplete(selected);
                playback.Play(project, 2400, 2880);
                await Task.WhenAll(started.Task, first).WaitAsync(Timeout);
                Assert.True(playback.MixPlanner.IsPartReady(selected));
                Assert.False(playback.MixPlanner.IsPartReady(before));
                Assert.False(playback.MixPlanner.IsPartReady(after));
                if (pause) playback.PausePlayback();
                if (stop) playback.StopPlayback();
                finished = WhenComplete(before, after);
            }
            await finished.WaitAsync(Timeout);
            CheckPcm(before, 60);
            CheckPcm(selected, 62);
            CheckPcm(after, 64);
            Assert.False(playback.MixPlanner.IsPartReady(before));
            Assert.False(playback.MixPlanner.IsPartReady(after));
            Assert.Equal(!pause && !stop, playback.PlayingMaster);
            Assert.Equal(!stop, playback.MixPlanner.IsPartReady(selected));
            Assert.Equal(3, commands.OfType<PhraseRenderedNotification>().Count());
        }

        [Fact]
        public async Task ForcedRetakeWaitsForItsPhraseWithAutoRenderOff() {
            var part = AddPart(0, 60);
            playback.SetAutoPreRender(false);
            part.phraseGate.MarkPending(++part.phraseGeneration);
            var finished = WhenComplete(part);
            playback.OnNext(new PreRenderNotification(part, 0, force: true), false);
            Assert.False(finished.IsCompleted);
            part.phraseGate.MarkCompleted(part.phraseGeneration);
            playback.OnNext(new PhrasesUpdatedNotification(part), false);
            await finished.WaitAsync(Timeout);
            CheckPcm(part, 60);
            Assert.False(Preferences.Default.PreRender);
        }

        [Fact]
        public void LoopComparesOnlyPhrasesInsideTheFrozenRange() {
            var selected = AddPart(2400, 62);
            var late = AddPart(2600, 64);
            var after = AddPart(4800, 67);
            var phrase = Assert.Single(selected.renderPhrases);
            var planner = playback.MixPlanner;
            planner.BeginSession([new MixPlanner.SlotSpec(selected, 0, phrase.hash, phrase.Layout.StartMs, phrase.Layout.EstimatedMs, 1)]);
            Assert.True(planner.MatchesLoopLayout(selected, 2400, 2880));
            Assert.False(planner.MatchesLoopLayout(late, 2400, 2880));
            Assert.True(planner.MatchesLoopLayout(after, 2400, 2880));
            selected.renderPhrases.Clear();
            Assert.False(planner.MatchesLoopLayout(selected, 2400, 2880));
        }

        [Fact]
        public async Task ExplicitCancelBlocksLateCallbacksUntilReenabled() {
            var part = AddPart(0, 60);
            var finished = WhenComplete(part);
            using (playback.HoldPreRender()) {
                playback.OnNext(new LoadProjectNotification(project), false);
                playback.CancelActiveRender();
                playback.OnNext(new PhrasesUpdatedNotification(part), false);
            }
            Assert.False(finished.IsCompleted);
            playback.SetAutoPreRender(true);
            await finished.WaitAsync(Timeout);
            CheckPcm(part, 60);
            Assert.Single(commands.OfType<PhraseRenderedNotification>());
        }

        public void Dispose() {
            playback.CancelActiveRender();
            playback.MixPlanner.Clear();
            PhraseWaveformCache.Clear();
            doc.TakeProjectForTest(originalProject);
            (doc.CommandSink, doc.PostOnUIThread, playback.AudioOutput) = (originalSink, originalPost, originalOutput);
            Preferences.Default.PreRender = originalPreference;
            foreach (string path in waves) File.Delete(path);
            root.Delete(recursive: true);
        }
    }
}
