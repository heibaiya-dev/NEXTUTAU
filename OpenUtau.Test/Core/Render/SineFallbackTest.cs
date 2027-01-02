using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Audio;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    [Collection(RenderSingletonCollection.Name)]
    public class SineFallbackTest {
        static UProject CreateProject(out UTrack track, out UVoicePart part) {
            var project = new UProject();
            project.RegisterExpression(new UExpressionDescriptor("pitch deviation", Format.Ustx.PITD, -1200, 1200, 0) {
                type = UExpressionType.Curve,
            });
            foreach (var abbr in new[] { Format.Ustx.VEL, Format.Ustx.VOL, Format.Ustx.MOD, Format.Ustx.DIR, Format.Ustx.SHFT, Format.Ustx.CLR, Format.Ustx.CLRY }) {
                project.RegisterExpression(new UExpressionDescriptor(abbr, abbr, 0, 100, 0));
            }
            project.RegisterExpression(new UExpressionDescriptor("resampler", Format.Ustx.ENG, 0, 0, 0) {
                type = UExpressionType.Options,
                options = new string[] { "default" },
            });
            track = new UTrack(project);
            project.tracks.Add(track);
            track.RendererSettings.Validate(track);
            part = new UVoicePart { trackNo = 0 };
            project.parts.Add(part);
            return project;
        }

        static UNote MakeNote(int position, int duration, int tone) {
            var note = UNote.Create();
            note.position = position;
            note.duration = duration;
            note.tone = tone;
            return note;
        }

        static void Link(UNote first, UNote second) {
            first.Next = second;
            second.Prev = first;
        }

        [Fact]
        public void FromPartBuildsOnePhrasePerNote() {
            var project = CreateProject(out var track, out var part);
            var first = MakeNote(0, 480, 60);
            var second = MakeNote(480, 240, 64);
            Link(first, second);
            part.notes.Add(first);
            part.notes.Add(second);

            var phrases = RenderPhrase.FromPart(project, track, part);

            Assert.Equal(2, phrases.Count);
            Assert.All(phrases, phrase => Assert.Same(SineRenderer.Instance, phrase.renderer));
            Assert.Equal(480, phrases[0].duration);
            Assert.Equal(240, phrases[1].duration);
            Assert.Equal(60 * 100, phrases[0].pitches[0], 0);
            Assert.Equal(64 * 100, phrases[1].pitches[0], 0);
        }

        static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(10);

        sealed class CursorProbe(ISignalSource mix) : ISignalSource {
            public int Position;
            public bool IsReady(int position, int count) => mix.IsReady(position, count);
            public int Mix(int position, float[] buffer, int index, int count) =>
                Position = mix.Mix(position, buffer, index, count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ClearAfterWarmScanRefillsLaterPartWithoutRestart(bool clearAll) {
            var project = CreateProject(out var track, out var a);
            var b = new UVoicePart { trackNo = 0, position = 7680 };
            project.parts.Add(b);
            a.notes.Add(MakeNote(0, 480, 60));
            b.notes.Add(MakeNote(0, 480, 67));
            a.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, a));
            b.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, b));
            var hash = Assert.Single(b.renderPhrases).hash;
            var planner = new MixPlanner();
            var original = DocManager.Inst.CommandSink;
            var prefs = Preferences.Default;
            var saved = (prefs.PreRender, prefs.NumRenderThreads);
            try {
                (prefs.PreRender, prefs.NumRenderThreads) = (false, 1);
                DocManager.Inst.CommandSink = _ => { };
                var warm = new RenderEngine(project, 7680).RenderMixdown(new RenderCancellation(), false, false, planner);
                await warm.Rendering.WaitAsync(RenderTimeout);
                Assert.True(planner.TryGetPhrasePcm(b, hash, out var old));
                planner.EndSession();
                int hits = 0;
                DocManager.Inst.CommandSink = cmd => {
                    // Synchronous worker seam: B has been counted, but the cold A has
                    // not yet entered the worker queue. No timer or scheduling race.
                    if (cmd is not RebuildPhraseBlocksNotification n || n.Part != b || n.Cached?.Contains(hash) != true) return;
                    ++hits;
                    Assert.False(planner.IsPartReady(a));
                    if (clearAll) PhraseWaveformCache.Clear(planner);
                    else planner.EvictPart(b);
                    planner.EvictPart(b);
                    Assert.False(planner.TryGetPhrasePcm(b, hash, out _));
                    Assert.True(planner.IsPartReady(b)); // Frozen snapshot remains audible.
                };
                var live = new RenderEngine(project).RenderMixdown(new RenderCancellation(), false, false, planner);
                await live.Rendering.WaitAsync(RenderTimeout);
                Assert.Equal(1, hits);
                Assert.True(planner.IsPartReady(a));
                Assert.True(planner.IsPartReady(b, [hash]));
                Assert.True(planner.TryGetPhrasePcm(b, hash, out var fresh));
                Assert.NotSame(old.pcm.Buffer, fresh.pcm.Buffer);
                var probe = new CursorProbe(live.Mix);
                var master = new MasterAdapter(probe);
                master.SetPosition(705600);
                var buffer = new float[2048];
                for (int i = 0; i < 10; ++i) {
                    Assert.Equal(buffer.Length, master.Read(buffer, 0, buffer.Length));
                    Assert.Contains(buffer, sample => Math.Abs(sample) > 0.01f);
                }
                Assert.False(master.IsWaiting);
                Assert.Equal(0, master.Waited);
                Assert.Equal(726080, probe.Position);
            } finally {
                (prefs.PreRender, prefs.NumRenderThreads) = saved;
                DocManager.Inst.CommandSink = original;
                PhraseWaveformCache.Clear();
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task InFlightClearRetriesOnlyForItsOwnSession(bool cancel, bool changeProject) {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 480, 60));
            part.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, part));
            var hash = Assert.Single(part.renderPhrases).hash;
            var planner = new MixPlanner();
            var original = DocManager.Inst.CommandSink;
            var render = new RenderCancellation();
            using var resume = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0, published = 0;
            void OnChanged() {
                if (!PhraseWaveformCache.HasRendering(0) || Interlocked.Increment(ref attempts) != 1) return;
                entered.TrySetResult(true);
                Assert.True(resume.Wait(RenderTimeout));
            }
            try {
                PhraseWaveformCache.Clear();
                PhraseWaveformCache.Changed += OnChanged;
                DocManager.Inst.CommandSink = cmd => {
                    if (cmd is PhraseRenderedNotification n && n.part == part) Interlocked.Increment(ref published);
                };
                var pass = new RenderEngine(project).RenderMixdown(render, false, false, planner);
                await entered.Task.WaitAsync(RenderTimeout);
                planner.EvictPart(part);
                Assert.True(planner.HasPendingSlots);
                if (cancel) render.Cancel();
                if (changeProject) {
                    planner.Clear();
                    PhraseWaveformCache.Clear();
                    var next = CreateProject(out var otherTrack, out var other);
                    other.notes.Add(MakeNote(0, 480, 60));
                    other.renderPhrases.AddRange(RenderPhrase.FromPart(next, otherTrack, other));
                    Assert.Equal(hash, Assert.Single(other.renderPhrases).hash);
                    var current = new RenderEngine(next).RenderMixdown(new RenderCancellation(), false, false, planner);
                    await current.Rendering.WaitAsync(RenderTimeout);
                    Assert.True(planner.TryGetPhrasePcm(other, hash, out var pcm));
                    resume.Set();
                    await pass.Rendering.WaitAsync(RenderTimeout);
                    Assert.True(PhraseWaveformCache.TryGet(hash, out var wave));
                    Assert.Same(pcm.pcm.Buffer, wave.Samples);
                    Assert.True(planner.IsPartReady(other, [hash]));
                } else {
                    resume.Set();
                    if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.Rendering.WaitAsync(RenderTimeout));
                    else await pass.Rendering.WaitAsync(RenderTimeout);
                }
                bool replaced = !cancel && !changeProject;
                Assert.Equal(replaced ? 1 : 0, published);
                Assert.Equal(replaced, part.RenderMixComplete);
                Assert.Equal(replaced, planner.TryGetPhrasePcm(part, hash, out _));
                if (replaced) {
                    Assert.True(attempts >= 2);
                    Assert.False(planner.HasPendingSlots);
                    Assert.True(planner.IsPartReady(part, [hash]));
                }
                Assert.False(PhraseWaveformCache.HasRendering(0));
            } finally {
                resume.Set();
                render.Cancel();
                PhraseWaveformCache.Changed -= OnChanged;
                DocManager.Inst.CommandSink = original;
                PhraseWaveformCache.Clear();
            }
        }

        sealed class PlaybackOutput : IAudioOutput {
            public MasterAdapter Master { get; private set; } = null!;
            public int Starts;
            public long Bytes;
            public PlaybackState PlaybackState { get; private set; }
            public int DeviceNumber => 0;
            public long GetPosition() => Bytes;
            public List<AudioOutputDevice> GetOutputDevices() => new();
            public void SelectDevice(Guid guid, int deviceNumber) { }
            public void Init(ISampleProvider source) {
                Master = (MasterAdapter)source;
                Bytes = 0;
            }
            public void Stop() => PlaybackState = PlaybackState.Stopped;
            public void Play() { PlaybackState = PlaybackState.Playing; Starts++; }
            public void Pause() => PlaybackState = PlaybackState.Paused;
            public void Dispose() { }
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task ClearWhilePausedRebuildsOnResumeAndNeverRestartsStoppedOutput(bool systemDevice, bool loop) {
            var doc = DocManager.Inst;
            var playback = PlaybackManager.Inst;
            var prefs = Preferences.Default;
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 480, 60));
            part.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, part));
            var phrase = Assert.Single(part.renderPhrases);
            var previous = doc.TakeProjectForTest(project);
            var saved = (doc.CommandSink, doc.PostOnUIThread, playback.AudioOutput);
            var settings = (prefs.UseSystemDefaultAudioDevice, prefs.PreRender, prefs.ExperimentalInvalidatePlaybackOnEdit);
            var range = (doc.playPosTick, doc.rangeStartTick, doc.rangeEndTick);
            var output = new PlaybackOutput();
            using var started = new SemaphoreSlim(0);
            using var rendered = new SemaphoreSlim(0);
            async Task<MasterAdapter> NextMix() {
                Assert.True(await started.WaitAsync(RenderTimeout));
                Assert.True(await rendered.WaitAsync(RenderTimeout));
                Assert.False(playback.StartingToPlay);
                Assert.Equal(!loop, output.Master.HoldWhenUnready);
                var buffer = new float[2048];
                Assert.Equal(buffer.Length, output.Master.Read(buffer, 0, buffer.Length));
                Assert.Contains(buffer, v => Math.Abs(v) > 0.01f);
                return output.Master;
            }
            try {
                (prefs.UseSystemDefaultAudioDevice, prefs.PreRender, prefs.ExperimentalInvalidatePlaybackOnEdit) = (systemDevice, false, false);
                (doc.playPosTick, doc.rangeStartTick, doc.rangeEndTick) = (0, 0, loop ? 480 : 0);
                playback.AudioOutput = output;
                doc.CommandSink = cmd => {
                    if (cmd is PartRenderedNotification n && n.part == part) rendered.Release();
                };
                doc.PostOnUIThread = action => { action(); started.Release(); };
                playback.CancelActiveRender();
                playback.PlayOrPause();
                var first = await NextMix();
                playback.PausePlayback();
                playback.ClearPhraseCache(part, [phrase]);
                playback.ClearPhraseCache(part, [phrase]);
                Assert.False(playback.PlayingMaster);
                Assert.Equal(1, output.Starts);
                Assert.False(playback.MixPlanner.TryGetPhrasePcm(part, phrase.hash, out _));
                playback.PlayOrPause();
                var second = await NextMix();
                Assert.NotSame(first, second);
                if (loop) {
                    playback.ClearPlaybackCache();
                    output.Bytes = 44100 * sizeof(float);
                    playback.UpdatePlayPos();
                    Assert.NotSame(second, await NextMix());
                }
                playback.StopPlayback();
                playback.ClearPhraseCache(part, [phrase]);
                Assert.Equal(loop ? 3 : 2, output.Starts);
                Assert.Equal(PlaybackState.Stopped, output.PlaybackState);
                Assert.False(playback.PlayingMaster);
                Assert.False(playback.MixPlanner.IsPartReady(part));
            } finally {
                playback.CancelActiveRender();
                playback.MixPlanner.Clear();
                PhraseWaveformCache.Clear();
                doc.TakeProjectForTest(previous);
                (doc.playPosTick, doc.rangeStartTick, doc.rangeEndTick) = range;
                (prefs.UseSystemDefaultAudioDevice, prefs.PreRender, prefs.ExperimentalInvalidatePlaybackOnEdit) = settings;
                (doc.CommandSink, doc.PostOnUIThread, playback.AudioOutput) = saved;
            }
        }

        [Fact]
        public void ClearedBlendCannotRepopulateAfterAReplacement() {
            const string key = "0123456789abcdef|voice";
            var cache = new CrossSynthCache(1024);
            Assert.False(cache.TryGetValue(key, out _, out var old));
            cache.Put(key, [0.2f]);
            cache.Invalidate(["0123456789abcdef"]);
            Assert.False(cache.TryGetValue(key, out _, out var current));
            cache.Put(key, [0.4f], current);
            cache.Put(key, [0.8f], old);
            Assert.True(cache.TryGetValue(key, out var actual));
            Assert.Equal(0.4f, Assert.Single(actual));
        }

        [Theory]
        [InlineData(1000)]
        [InlineData(999)]
        public async System.Threading.Tasks.Task WarmPlaybackRebuildsCachedBlocksOncePerPart(int hits) {
            var project = CreateProject(out var track, out var part);
            UNote previous = null;
            for (int i = 0; i < 1000; i++) {
                var note = MakeNote(i * 60, 60, 60 + i % 5);
                if (previous != null) Link(previous, note);
                part.notes.Add(note);
                previous = note;
            }
            part.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, part));
            Assert.Equal(1000, part.renderPhrases.Count);
            var planner = new MixPlanner();
            foreach (var phrase in part.renderPhrases.Take(hits)) {
                planner.RegisterPcm(part, phrase.hash, phrase.Layout.StartMs, phrase.Layout.EstimatedMs, 1, [0.1f]);
            }
            var commands = new System.Collections.Concurrent.ConcurrentQueue<UCommand>();
            var original = DocManager.Inst.CommandSink;
            try {
                DocManager.Inst.CommandSink = commands.Enqueue;
                var pass = new RenderEngine(project).RenderMixdown(new RenderCancellation(), false, false, planner);
                await pass.Rendering;
                var rebuild = Assert.Single(commands.OfType<RebuildPhraseBlocksNotification>());
                Assert.True(rebuild.Cached!.SetEquals(part.renderPhrases.Take(hits).Select(p => p.hash)));
                Assert.Equal(1000 - hits, commands.OfType<PhraseRenderStateNotification>().Count());
                Assert.Single(commands.OfType<PartRenderedNotification>());
                Assert.True(part.RenderMixComplete);
                Assert.True(planner.IsPartReady(part, part.renderPhrases.Select(p => p.hash)));
            } finally {
                DocManager.Inst.CommandSink = original;
                PhraseWaveformCache.Clear();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ExportPublishesAudioOnlyToItsOwnPlanner(bool mixdown) {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 240, 60));
            var phrase = Assert.Single(RenderPhrase.FromPart(project, track, part));
            part.renderPhrases.Add(phrase);
            part.SetRenderMixComplete(false);
            float[] editorPcm = [0.25f];
            PhraseWaveformCache.Put(0, phrase.hash, phrase.Layout.StartMs, editorPcm);
            var commands = new System.Collections.Concurrent.ConcurrentQueue<UCommand>();
            var original = DocManager.Inst.CommandSink;
            try {
                DocManager.Inst.CommandSink = commands.Enqueue;
                var planner = new MixPlanner();
                var engine = new RenderEngine(project);
                if (mixdown) {
                    engine.RenderMixdown(new RenderCancellation(), true, true, planner);
                } else {
                    RenderCancellation cancel = null;
                    engine.RenderTracks(System.Threading.Tasks.TaskScheduler.Default, ref cancel, planner);
                }
                Assert.True(planner.TryGetPhrasePcm(part, phrase.hash, out var audio));
                Assert.Contains(audio.pcm.Buffer, sample => sample != 0);
                Assert.False(part.RenderMixComplete);
                Assert.True(PhraseWaveformCache.TryGet(phrase.hash, out var entry));
                Assert.Same(editorPcm, entry.Samples);
                Assert.DoesNotContain(commands, cmd => cmd is RebuildPhraseBlocksNotification or PhraseRenderedNotification
                    or PartRenderedNotification or PhraseRenderStateNotification or RealCurvesUpdatedNotification);
            } finally {
                DocManager.Inst.CommandSink = original;
                PhraseWaveformCache.Clear();
            }
        }

        [Fact]
        public void FromPartSplitsPhrasesAtGaps() {
            var project = CreateProject(out var track, out var part);
            var first = MakeNote(0, 480, 60);
            var second = MakeNote(960, 240, 64);
            Link(first, second);
            part.notes.Add(first);
            part.notes.Add(second);

            var phrases = RenderPhrase.FromPart(project, track, part);

            Assert.Equal(2, phrases.Count);
            Assert.Equal(60 * 100, phrases[0].pitches[0], 0);
            Assert.Equal(64 * 100, phrases[1].pitches[0], 0);
        }

        [Fact]
        public void SinePhraseCoversExtendedNoteChain() {
            var project = CreateProject(out var track, out var part);
            var note1 = MakeNote(0, 480, 60);
            var note2 = MakeNote(480, 240, 60);
            note2.lyric = "+~";
            note2.Extends = note1;
            note1.Next = note2;
            note2.Prev = note1;
            part.notes.Add(note1);
            part.notes.Add(note2);

            var phrases = RenderPhrase.FromPart(project, track, part);

            var phrase = Assert.Single(phrases);
            Assert.Equal(720, phrase.duration);
        }

        [Fact]
        public void SinePhrasePitchesApplyPitdCurve() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 240, 60));
            var pitd = new UCurve(project.expressions[Format.Ustx.PITD]);
            pitd.xs.AddRange(new[] { 0, 240 });
            pitd.ys.AddRange(new[] { 100, 200 });
            part.curves.Add(pitd);

            var phrases = RenderPhrase.FromPart(project, track, part);

            var phrase = Assert.Single(phrases);
            Assert.Equal(60 * 100 + 100, phrase.pitches[0], 0);
            Assert.True(Math.Abs(phrase.pitches.Last() - (60 * 100 + 200)) < 1);
        }

        [Fact]
        public void FromPartUsesPhonemesWhenSingerLoaded() {
            var project = CreateProject(out var track, out var part);
            track.Singer = new MockLoadedSinger();
            track.RendererSettings.Validate(track);
            part.notes.Add(MakeNote(0, 480, 60));

            Assert.False(SineRenderer.IsFallbackActive(track));

            var phoneme = new UPhoneme {
                position = 0,
                phoneme = "a",
                Parent = part.notes.First(),
            };
            part.phonemes.Add(phoneme);

            var phrases = RenderPhrase.FromPart(project, track, part);
            Assert.NotEmpty(phrases);
            Assert.All(phrases, phrase => Assert.NotSame(SineRenderer.Instance, phrase.renderer));
        }

        [Theory]
        [InlineData("HELIOS")]
        [InlineData("missing-renderer")]
        public void ProjectWithUnavailableRendererStillBuildsPhrasesAcrossRests(string id) {
            var (project, track, part) = Pipeline.PhraseSourceHashTest.BuildFixture();
            track.Singer = new MockLoadedSinger();
            track.RendererSettings = new URenderSettings { renderer = id };
            track.RendererSettings.Validate(track);

            var phrases = RenderPhrase.FromPart(project, track, part);
            Assert.Equal(2, phrases.Count);
            Assert.Equal(Renderers.GetDefaultRenderer(USingerType.Classic), track.RendererSettings.renderer);
            Assert.All(phrases, phrase => Assert.Same(track.RendererSettings.Renderer, phrase.renderer));
        }

        [Fact]
        public void MissingRendererDropsOldPhonemesAndSnapshotUntilTheTrackRecovers() {
            var (project, track, part) = Pipeline.PhraseSourceHashTest.BuildFixture();
            var settings = track.RendererSettings;
            var source = Pipeline.PhraseSource.FromPart(project, track, part, 0);
            Pipeline.DocumentSnapshotStore.Inst.SetPart(part, source);
            part.renderPhrases.AddRange(source.BuildPhrases());
            track.RendererSettings = new URenderSettings();
            part.Validate(new ValidateOptions { SkipPhonemizer = true, SkipPhoneme = true }, project, track);
            Assert.Empty(part.renderPhrases);
            Assert.False(Pipeline.DocumentSnapshotStore.Inst.TryGetPart(part.Id, out _));
            Assert.True(part.WaitPhraseSource(TimeSpan.Zero));
            track.RendererSettings = null;
            Assert.Empty(RenderPhrase.FromPart(project, track, part));
            track.RendererSettings = settings;
            Assert.Equal(2, RenderPhrase.FromPart(project, track, part).Count);
        }

        [Fact]
        public void PreferenceOffRemovesSineRenderer() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 480, 60));

            var original = Preferences.Default.PlaySineWhenNoSinger;
            try {
                Preferences.Default.PlaySineWhenNoSinger = false;
                track.RendererSettings.Validate(track);
                Assert.Null(track.RendererSettings.Renderer);
                Assert.Null(Pipeline.PhraseSource.FromPart(project, track, part, 0));

                Preferences.Default.PlaySineWhenNoSinger = true;
                track.RendererSettings.Validate(track);
                Assert.Same(SineRenderer.Instance, track.RendererSettings.Renderer);
                Assert.NotNull(Pipeline.PhraseSource.FromPart(project, track, part, 0));
            } finally {
                Preferences.Default.PlaySineWhenNoSinger = original;
            }
        }

        [Fact]
        public void AssigningSingerReplacesSineRenderer() {
            var project = CreateProject(out var track, out var part);
            Assert.Same(SineRenderer.Instance, track.RendererSettings.Renderer);

            track.Singer = new MockLoadedSinger();
            track.RendererSettings.Validate(track);

            Assert.NotSame(SineRenderer.Instance, track.RendererSettings.Renderer);
        }

        class MockLoadedSinger : USinger {
            public MockLoadedSinger() {
                found = true;
                loaded = true;
            }
            public override string Id => "mock";
            public override string Name => "mock";
            public override USingerType SingerType => USingerType.Classic;
            public override System.Collections.Generic.IList<USubbank> Subbanks => new USubbank[0];
        }

        static float Peak(float[] samples, int from, int to) {
            float peak = 0;
            for (int i = from; i < to; i++) {
                peak = Math.Max(peak, Math.Abs(samples[i]));
            }
            return peak;
        }

        [Fact]
        public void PlusStartsNewPhraseAndSlurStaysInIt() {
            var project = CreateProject(out var track, out var part);
            var head = MakeNote(0, 480, 60);
            var plus = MakeNote(480, 480, 64);
            plus.lyric = "+";
            var slur = MakeNote(960, 480, 67);
            slur.lyric = "+*";
            Link(head, plus);
            Link(plus, slur);
            plus.Extends = head;
            slur.Extends = head;
            part.notes.Add(head);
            part.notes.Add(plus);
            part.notes.Add(slur);

            var phrases = RenderPhrase.FromPart(project, track, part);

            Assert.Equal(2, phrases.Count);
            Assert.Equal(480, phrases[0].duration);
            Assert.Equal(960, phrases[1].duration);
            Assert.Equal(60 * 100, phrases[0].pitches[0], 0);
            Assert.Equal(60 * 100, phrases[0].pitches[phrases[0].pitches.Length - 2], 0);
            Assert.Equal(64 * 100, phrases[1].pitches[0], 0);
            Assert.Equal(67 * 100, phrases[1].pitches.Last(), 0);
        }

        [Fact]
        public void SlurWithoutTouchingNoteGetsItsOwnPhrase() {
            var project = CreateProject(out var track, out var part);
            var first = MakeNote(0, 480, 60);
            var slur = MakeNote(960, 480, 64);
            slur.lyric = "+~";
            Link(first, slur);
            part.notes.Add(first);
            part.notes.Add(slur);

            var phrases = RenderPhrase.FromPart(project, track, part);

            Assert.Equal(2, phrases.Count);
        }

        [Fact]
        public void ToneFadesOutGraduallyAtTheTail() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 960, 60));
            var phrase = RenderPhrase.FromPart(project, track, part).Single();
            var layout = SineRenderer.Instance.Layout(phrase);
            int total = (int)Math.Ceiling(layout.estimatedLengthMs / 1000.0 * 44100);

            var samples = SineRenderer.Instance.Synthesize(phrase, layout, total);

            int ms = 44100 / 1000;
            float middle = Peak(samples, total / 2, total / 2 + 20 * ms);
            float early = Peak(samples, total - 80 * ms, total - 60 * ms);
            float late = Peak(samples, total - 20 * ms, total);
            Assert.True(middle > 0.2f);
            Assert.True(early < middle);
            Assert.True(late < early);
            Assert.True(late < 0.1f);
        }

        [Fact]
        public void ShortToneStillReachesFullAmplitudeBeforeReleasing() {
            var project = CreateProject(out var track, out var part);
            part.notes.Add(MakeNote(0, 60, 60));
            var phrase = RenderPhrase.FromPart(project, track, part).Single();
            var layout = SineRenderer.Instance.Layout(phrase);
            int total = (int)Math.Ceiling(layout.estimatedLengthMs / 1000.0 * 44100);

            var samples = SineRenderer.Instance.Synthesize(phrase, layout, total);

            Assert.True(Peak(samples, 0, total) > 0.1f);
        }
    }
}
