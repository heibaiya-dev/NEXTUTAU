using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public class SineGenerator : ISampleProvider {
        public WaveFormat WaveFormat => waveFormat;
        private WaveFormat waveFormat;

        private readonly double attackSampleCount;
        private readonly double releaseSampleCount;
        private int startSampleOffset;

        public double freq { get; set; }

        private int position;
        private int releasePosition = 0;
        private float gain = 1;

        public bool isActive { get; private set; } = true;
        public bool isPlaying { get; private set; } = true;

        public SineGenerator(double freq, float gain, int attackMs = 25, int releaseMs = 25) {
            waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
            this.freq = freq;
            this.gain = gain;
            position = 0;

            // Number of samples the attack & release fades take
            attackSampleCount = (attackMs / 1000.0f) * waveFormat.SampleRate;
            releaseSampleCount = (releaseMs / 1000.0f) * waveFormat.SampleRate;
        }

        public SineGenerator(double freq, float gain, int attackMs, int releaseMs, int startSampleOffset)
            : this(freq, gain, attackMs, releaseMs) {
            this.startSampleOffset = Math.Max(0, startSampleOffset);
        }

        public void SetGain(float gain) {
            this.gain = gain;
        }

        public int Read(float[] buffer, int offset, int count) {
            // Duplicate sample across two channels
            for (int i = 0; i < count / 2; i++) {
                float sample = i < startSampleOffset ? 0 : GetNextSample();
                buffer[offset + (i * 2)] += (float)sample * gain;
                buffer[offset + (i * 2) + 1] += (float)sample * gain;
            }
            startSampleOffset = Math.Max(0, startSampleOffset - count / 2);
            return count;
        }

        private float GetNextSample() {
            double delta = 2 * Math.PI * freq / waveFormat.SampleRate;
            double sample = Math.Sin(position * delta);

            // Calculate attack envelope
            sample *= Math.Clamp(position / attackSampleCount, 0, 1);

            // Calculate release envelope
            double releaseEnvelope = 1;
            if (!isActive) {
                releaseEnvelope = Math.Clamp(1.0f - ((position - releasePosition) / releaseSampleCount), 0, 1);
            }
            sample *= releaseEnvelope;

            if (releaseEnvelope < double.Epsilon) {
                // Stop sampling this generator if release is completed
                // Instance will be cleaned up later
                isPlaying = false;
            }

            position++;
            return (float)sample * gain;
        }

        public void Stop() {
            if (!isActive) return;

            isActive = false;
            releasePosition = position;
        }
    }

    public class ToneGenerator : ISignalSource {
        private Dictionary<double, SineGenerator> activeFrequencies = new Dictionary<double, SineGenerator>();
        private List<SineGenerator> inactiveFrequencies = new List<SineGenerator>();
        private float gain = 0.4f;

        private readonly object _lockObj = new object();

        public ToneGenerator() {}

        public ToneGenerator(float gain) {
            this.gain = gain;
        }

        public void SetGain(float gain) {
            this.gain = gain;
            lock (_lockObj) {
                foreach (var generator in activeFrequencies.Values) {
                    generator.SetGain(gain);
                }
                foreach (var generator in inactiveFrequencies) {
                    generator.SetGain(gain);
                }
            }
        }

        public bool IsReady(int position, int count) {
            return true;
        }

        public int Mix(int position, float[] buffer, int offset, int count) {
            lock (_lockObj) {
                foreach (var freqEntry in activeFrequencies) {
                    if (freqEntry.Value.isPlaying) {
                        freqEntry.Value.Read(buffer, offset, count);
                    }
                }
                foreach (var generator in inactiveFrequencies) {
                    if (generator.isPlaying) {
                        generator.Read(buffer, offset, count);
                    }
                }
            }

            return position + count;
        }
        public void StartTone(double freq) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        // Don't cut off tone to replace with the same frequency
                        // Should never happen
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain);
            }
        }

        public void StartTone(double freq, int attackMs, int releaseMs, int startSampleOffset) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain, attackMs, releaseMs, startSampleOffset);
            }
        }

        public void StartTones(int startSampleOffset, params (double freq, int attackMs, int releaseMs)[] tones) {
            foreach (var tone in tones) {
                StartTone(tone.freq, tone.attackMs, tone.releaseMs, startSampleOffset);
            }
        }

        public void EndTones(params double[] freqs) {
            foreach (var freq in freqs) {
                EndTone(freq);
            }
        }

        public void EndTone(double freq) {

            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    activeFrequencies[freq].Stop();
                    // Move to inactive frequencies list
                    inactiveFrequencies.Add(activeFrequencies[freq]);
                    activeFrequencies.Remove(freq);
                }
            }
            CleanupTones();
        }

        public void EndAllTones() {
            lock (_lockObj) {
                foreach (var tone in activeFrequencies.Values) {
                    tone.Stop();
                    inactiveFrequencies.Add(tone);
                }
                activeFrequencies.Clear();
            }

            CleanupTones();
        }

        private void CleanupTones() {
            lock (_lockObj) {
                inactiveFrequencies.RemoveAll(gen => !gen.isPlaying);
            }
        }
    }

    class PlaybackMix : ISignalSource {
        private readonly ISignalSource masterSource;
        private readonly ISignalSource overlaySource;
        private readonly NextUTAU.Watermarks.AudioMark.Stream? mark = PlaybackManager.OutputMark?.CreateStream(44100, 2);

        public PlaybackMix(ISignalSource masterSource, ISignalSource overlaySource) {
            this.masterSource = masterSource;
            this.overlaySource = overlaySource;
        }

        public bool IsReady(int position, int count) {
            return masterSource.IsReady(position, count) && overlaySource.IsReady(position, count);
        }

        public int Mix(int position, float[] buffer, int offset, int count) {
            int masterPos = masterSource.Mix(position, buffer, offset, count);
            mark?.Process(buffer.AsSpan(offset, Math.Clamp(masterPos - position, 0, count)));
            overlaySource.Mix(position, buffer, offset, count);
            return masterPos;
        }
    }

    public class PlaybackManager : SingletonBase<PlaybackManager>, ICmdSubscriber {
        internal static NextUTAU.Watermarks.AudioMark? OutputMark { get; private set; }

        // The application resolves the identity once, before any audio device is initialized.
        public static void ConfigureOutputMark(string code, string? screenTarget) => OutputMark = new(code, screenTarget);

        private static ISampleProvider ForExport(ISampleProvider source) => OutputMark?.Wrap(source) ?? source;

        private PlaybackManager() {
            DocManager.Inst.AddSubscriber(this);
            try {
                Directory.CreateDirectory(PathManager.Inst.CachePath);
                RenderEngine.ReleaseSourceTemp();
            } catch (Exception e) {
                Log.Error(e, "Failed to release source temp.");
            }

            toneGenerator = new ToneGenerator();
            metronomeEngine = new MetronomeEngine();
            editingMix = new MasterAdapter(toneGenerator);
        }

        public readonly ToneGenerator toneGenerator;
        private readonly MetronomeEngine metronomeEngine;
        List<Fader> faders;
        MasterAdapter masterMix;
        MasterAdapter editingMix;

        /// <summary>
        /// The frozen-slot transport: phrase pcm cache (document lifetime) and the
        /// active playback session's per-track slot sources. See MixPlanner.
        /// </summary>
        public MixPlanner MixPlanner { get; } = new MixPlanner();

        double startMs;
        int playbackStartTick;
        /// <summary>
        /// While the master mix is holding for unready audio, freeze the playhead
        /// clock so GetPosition/Waited races cannot jitter it forward/back.
        /// </summary>
        double? playheadHoldMs;
        public int StartTick => DocManager.Inst.Project.timeAxis.MsPosToTickPos(startMs);
        /// <summary>Tick where the current playback session started (for lock start time on pause).</summary>
        public int PlaybackStartTick => playbackStartTick;
        // Playback and pre-render share one lane: both publish into MixPlanner, so a
        // newer pass simply takes over from the older one. Export renders into its own
        // planner and keeps its own lane.
        RenderCancellation? renderCancellation;
        RenderCancellation? exportCancellation;
        bool pausedWithMix;
        int playbackRenderGeneration;
        bool playbackMixDirty;
        volatile bool shuttingDown;
        readonly object lifecycleLock = new();
        UVoicePart preRenderFocusPart;
        int preRenderFocusTick = -1;

        // Interactive ONNX edits share the render lane's session (and DirectML) lock, so a
        // pre-render pass in flight makes them wait one audio phrase render per phrase.
        readonly object preRenderGate = new object();
        int preRenderHolders;
        bool preRenderDeferred;
        bool preRenderSuspended;
        readonly HashSet<UVoicePart> pendingForcedParts = new();
        RenderCancellation? backgroundRender;
        int preRenderDebounceGen;

        // Loop playback state
        private int loopStartTick = 0;
        private int loopEndTick = -1;
        // 播放指针可以在暂停或定位时移动，已冻结的选区边界不会随之改变。
        private int mixStartTick, mixEndTick = -1, mixTrackNo = -1;

        public Audio.IAudioOutput AudioOutput { get; set; } = new Audio.DummyAudioOutput();
        public bool OutputActive => !StartingToPlay && AudioOutput.PlaybackState == PlaybackState.Playing;
        private volatile bool startingToPlay;
        public bool StartingToPlay {
            get => startingToPlay;
            private set => startingToPlay = value;
        }
        // Master playback can start on the caller or render thread. Wake a sleeping
        // UI clock on entry, including warm resumes. Preview tones do not use it.
        public event Action? MasterPlaybackStarted;
        /// <summary>仅在工程播放、暂停或停止时通知一次，不在音频回调上逐帧采样。</summary>
        public event Action? MasterPlaybackChanged;
        private volatile bool playingMaster;
        public bool PlayingMaster {
            get => playingMaster;
            private set {
                if (playingMaster == value) return;
                playingMaster = value;
                if (value) MasterPlaybackStarted?.Invoke();
                MasterPlaybackChanged?.Invoke();
            }
        }
        public bool MetronomeEnabled { get; private set; }

        public void PlayTestSound() {
            masterMix = null;
            PlayingMaster = false;
            AudioOutput.Stop();
            AudioOutput.Init(new SignalGenerator(44100, 1).Take(TimeSpan.FromSeconds(1)));
            AudioOutput.Play();
        }

        public void PlayMetronomeClick() {
            masterMix = null;
            PlayingMaster = false;
            toneGenerator.EndAllTones();
            AudioOutput.Stop();
            AudioOutput.Init(new MixingSampleProvider(new[] {
                CreateMetronomePreviewTone(Preferences.Default.MetronomeHighFrequency, TimeSpan.Zero),
                CreateMetronomePreviewTone(Preferences.Default.MetronomeLowFrequency, TimeSpan.FromMilliseconds(300)),
            }) {
                ReadFully = true,
            });
            AudioOutput.Play();
        }

        private static ISampleProvider CreateMetronomePreviewTone(double frequency, TimeSpan delay) {
            return new OffsetSampleProvider(new SineGenerator(frequency, GetMetronomePreviewGain(), 5, 80)) {
                DelayBy = delay,
                Take = TimeSpan.FromMilliseconds(120),
            };
        }

        private static float GetMetronomePreviewGain() {
            return MathF.Sqrt(Math.Clamp(Preferences.Default.MetronomeVolume / 100f, 0f, 1f));
        }

        public static float GetMetronomeGain() {
            return GetMetronomePreviewGain();
        }

        public void PlayTone(double freq) {
            toneGenerator.StartTone(freq);

            // If nothing is playing, start editing mix
            if (!OutputActive) {
                AudioOutput.Stop();
                AudioOutput.Init(editingMix);
                AudioOutput.Play();
            }
        }

        public void EndTone(double freq) {
            toneGenerator.EndTone(freq);
        }

        public void EndAllTones() {
            toneGenerator.EndAllTones();
        }

        public void PlayFile(string file) {
            masterMix = null;
            if (AudioOutput.PlaybackState == PlaybackState.Playing) {
                AudioOutput.Stop();
            }
            try{
                var playSound = Wave.OpenFile(file);
                AudioOutput.Init(playSound.ToSampleProvider());
            } catch (Exception ex) {
                Log.Error(ex, $"Failed to load sample {file}.");
                return;
            }
            AudioOutput.Play();
        } 

        public void PlayOrPause(int tick = -1, int endTick = -1, int trackNo = -1) {
            if (PlayingMaster) {
                PausePlayback();
            } else {
                int rangeStart = DocManager.Inst.rangeStartTick;
                int rangeEnd = DocManager.Inst.rangeEndTick;
                if (rangeEnd > rangeStart) {
                    int playPos = DocManager.Inst.playPosTick;
                    loopStartTick = rangeStart;
                    loopEndTick = rangeEnd;
                    Play(
                        DocManager.Inst.Project,
                        tick: tick == -1 ? ((playPos >= rangeStart && playPos < rangeEnd) ? playPos : rangeStart) : tick,
                        endTick: endTick == -1 ? rangeEnd : endTick,
                        trackNo: trackNo);
                } else {
                    loopEndTick = -1;
                    Play(
                        DocManager.Inst.Project,
                        tick: tick == -1 ? DocManager.Inst.playPosTick : tick,
                        endTick: endTick,
                        trackNo: trackNo);
                }
            }
        }

        // Explicit cache clears are not edits. Never warm-resume their frozen
        // snapshot, even if the experimental edit invalidation option is off.
        private bool NeedsFreshMix => MixPlanner.SessionInvalidated ||
            (Preferences.Default.ExperimentalInvalidatePlaybackOnEdit && playbackMixDirty);

        public void Play(UProject project, int tick, int endTick = -1, int trackNo = -1) {
            if (shuttingDown) {
                return;
            }
            bool forceFreshRender = NeedsFreshMix || masterMix != null &&
                (mixEndTick != endTick || mixTrackNo != trackNo || tick < mixStartTick || endTick >= 0 && playbackMixDirty);
            if (!forceFreshRender && pausedWithMix && masterMix != null) {
                var timeAxis = project.timeAxis;
                startMs = timeAxis.TickPosToMsPos(tick);
                // Keep playbackStartTick: warm resume is the same play session
                // (LockStartTime 1/2 must still jump back to where Play began).
                masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                pausedWithMix = false;
                PlayingMaster = true;
                StartingToPlay = false;
                metronomeEngine.StartPlayback(timeAxis, tick);
                AudioOutput.Stop();
                AudioOutput.Init(masterMix);
                AudioOutput.Play();
                // 暖恢复沿用原有播放槽和正在进行的补渲染。
                return;
            }
            if (!forceFreshRender && AudioOutput.PlaybackState == PlaybackState.Paused) {
                var timeAxis = project.timeAxis;
                startMs = timeAxis.TickPosToMsPos(tick);
                // Seek the paused mix to the requested tick — required when
                // LockStartTime moved the playhead back while audio stayed paused.
                if (masterMix != null) {
                    masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                }
                PlayingMaster = true;
                metronomeEngine.StartPlayback(timeAxis, tick);
                AudioOutput.Play();
                return;
            }
            if (forceFreshRender) {
                pausedWithMix = false;
                masterMix = null;
            }
            AudioOutput.Stop();
            playbackMixDirty = false;
            (mixStartTick, mixEndTick, mixTrackNo) = (tick, endTick, trackNo);
            RenderCancellation render;
            int generation;
            lock (preRenderGate) {
                StartingToPlay = true;
                preRenderSuspended = false;
                // 先填满播放快照，再接着补齐播放头之前、选区之外和其他轨道；不扩大实际播放范围。
                preRenderDeferred |= Preferences.Default.PreRender && (tick > 0 || endTick != -1 || trackNo != -1);
                render = RenderCancellation.Replace(ref renderCancellation);
                backgroundRender = null;
                generation = Interlocked.Increment(ref playbackRenderGeneration);
            }
            PlayingMaster = true;
            Render(project, tick, endTick, trackNo, render, generation);
        }

        public void StopPlayback() {
            if (shuttingDown) {
                return;
            }
            Interlocked.Increment(ref playbackRenderGeneration);
            StopPlaybackCore(continueRendering: Preferences.Default.PreRender);
        }

        private void StopPlaybackCore(bool continueRendering = false) {
            lock (preRenderGate) {
                if (PlayingMaster || StartingToPlay || masterMix != null || pausedWithMix) {
                    // 建立会话前只能取消，避免迟到的 BeginSession 重新挂上已停止的设备。
                    bool keep = continueRendering && !StartingToPlay && !preRenderSuspended;
                    if (keep) {
                        // 设备已卸下，剩余乐句与普通预渲染一样接受编辑、关闭开关和交互式推理的让路请求。
                        backgroundRender = renderCancellation;
                        if (preRenderHolders > 0 && backgroundRender is { IsRunning: true }) {
                            preRenderDeferred = true;
                            backgroundRender.Cancel();
                        }
                    } else {
                        if (continueRendering && !preRenderSuspended) preRenderDeferred = true;
                        renderCancellation?.Cancel();
                    }
                    MixPlanner.EndSession(keepRender: keep);
                }
            }
            StartingToPlay = false;
            pausedWithMix = false;
            masterMix = null;
            PlayingMaster = false;
            metronomeEngine.Stop();
            loopEndTick = -1;
            playheadHoldMs = null;
            AudioOutput.Stop();
            if (continueRendering) RunDeferredPreRender();
        }

        public void PausePlayback() {
            if (StartingToPlay) {
                StopPlayback();
                return;
            }
            if (Preferences.Default.UseSystemDefaultAudioDevice && masterMix != null) {
                var timeAxis = DocManager.Inst.Project.timeAxis;
                int tick = DocManager.Inst.playPosTick;
                startMs = timeAxis.TickPosToMsPos(tick);
                masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                AudioOutput.Stop();
                pausedWithMix = true;
            } else {
                AudioOutput.Pause();
            }
            PlayingMaster = false;
            metronomeEngine.Stop();
            loopEndTick = -1;
            // "Do nothing": the pause position becomes the next session start.
            // LockStartTime 1/2 keep the original playbackStartTick for jump-back.
            if (Preferences.Default.LockStartTime == 0) {
                playbackStartTick = DocManager.Inst.playPosTick;
            }
        }

        public void PlayMetronome(bool enabled) {
            MetronomeEnabled = enabled;
            metronomeEngine.SetEnabled(
                enabled,
                PlayingMaster ? DocManager.Inst.Project.timeAxis : null,
                PlayingMaster ? DocManager.Inst.playPosTick : -1);
        }

        private void StartPlayback(double startMs, MasterAdapter masterAdapter, List<Fader> mixFaders, int generation) {
            lock (lifecycleLock) {
                if (shuttingDown || generation != Volatile.Read(ref playbackRenderGeneration)) {
                    return;
                }
                faders = mixFaders;
                toneGenerator.EndAllTones();
                this.startMs = startMs;
                playbackStartTick = StartTick;
                playheadHoldMs = null;
                metronomeEngine.StartPlayback(DocManager.Inst.Project.timeAxis, playbackStartTick);
                var start = TimeSpan.FromMilliseconds(startMs);
                Log.Information($"StartPlayback at {start}");
                masterMix = masterAdapter;
                AudioOutput.Stop();
                AudioOutput.Init(masterMix);
                if (generation != Volatile.Read(ref playbackRenderGeneration)) {
                    AudioOutput.Stop();
                    return;
                }
                AudioOutput.Play();
                StartingToPlay = false;
            }
        }

        private void Render(UProject project, int tick, int endTick, int trackNo, RenderCancellation render, int generation) {
            _ = Task.Run(async () => {
                if (shuttingDown || generation != Volatile.Read(ref playbackRenderGeneration)) {
                    render.Dispose();
                    return;
                }
                Task rendering = Task.CompletedTask;
                try {
                    var engine = new RenderEngine(project, startTick: tick, endTick: endTick, trackNo: trackNo);
                    var result = engine.RenderMixdown(render, wait: false, applyMixFx: true, planner: MixPlanner);
                    rendering = result.Rendering;
                    if (!rendering.IsFaulted && generation == Volatile.Read(ref playbackRenderGeneration)) {
                        double start = project.timeAxis.TickPosToMsPos(tick);
                        var adapter = new MasterAdapter(new PlaybackMix(result.Mix, metronomeEngine)) {
                            HoldWhenUnready = loopEndTick <= 0,
                        };
                        adapter.SetPosition((int)(start * 44100 / 1000) * 2);
                        StartPlayback(start, adapter, result.Faders, generation);
                        DocManager.Inst.PostOnUIThread(() => DocManager.Inst.ExecuteCmd(new WaveformReadyNotification()));
                    }
                } catch (Exception e) {
                    // Device or mix setup failed. Still observe the phrase worker below.
                    render.Cancel();
                    FailPlayback(generation, e);
                }
                try {
                    await rendering.ConfigureAwait(false);
                    RunDeferredPreRender(render);
                } catch (Exception e) {
                    // An edit can replace the pass without replacing the playing mix.
                    if (render == Volatile.Read(ref renderCancellation) && !render.Source.IsCancellationRequested) {
                        FailPlayback(generation, rendering.Exception?.Flatten() ?? e);
                    }
                }
            });
        }

        void FailPlayback(int generation, Exception error) {
            int stopped = unchecked(generation + 1);
            lock (lifecycleLock) {
                // Only the failing session can claim the stop. A retry or a manual stop wins.
                if (shuttingDown || Interlocked.CompareExchange(ref playbackRenderGeneration, stopped, generation) != generation) return;
                // WASAPI disposal can wait for its audio thread. Never do this on the dispatcher.
                try {
                    StopPlaybackCore();
                } catch (Exception stopError) {
                    Log.Warning(stopError, "Failed to release audio after playback failure.");
                }
            }
            var notification = PlaybackFailureNotification(error);
            if (notification != null) Log.Error(error, "Failed to render.");
            DocManager.Inst.PostOnUIThread(() => {
                if (shuttingDown || Volatile.Read(ref playbackRenderGeneration) != stopped) return;
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, string.Empty));
                if (notification != null) DocManager.Inst.ExecuteCmd(notification);
            });
        }

        internal static ToastNotification? PlaybackFailureNotification(Exception error) {
            var errors = (error as AggregateException)?.Flatten().InnerExceptions
                .Where(e => e is not OperationCanceledException).ToArray() ?? [error];
            if (errors.Length == 0 || error is OperationCanceledException) return null;
            string message = errors.Any(e => e is DllNotFoundException)
                ? "<translate:errors.failed.render>: <translate:errors.install.cpp>"
                : errors.Any(e => e is ResamplerFailedException)
                    ? "<translate:errors.resampler.failed.message>" : "<translate:errors.failed.render>";
            var details = new MessageCustomizableException("Failed to render.", message,
                errors.Length == 1 ? errors[0] : error);
            return new ToastNotification("Pianoroll", "Failed to render.", "errors.failed.render", details) {
                type = "Error", durationSec = 8,
            };
        }

        void InvalidatePlaybackForProjectChange() {
            playbackMixDirty = true;
            if (!Preferences.Default.ExperimentalInvalidatePlaybackOnEdit) {
                return;
            }
            bool isActivelyPlaying = PlayingMaster
                && AudioOutput.PlaybackState == PlaybackState.Playing;
            if (isActivelyPlaying) {
                return;
            }
            Interlocked.Increment(ref playbackRenderGeneration);
            if (masterMix != null || pausedWithMix || StartingToPlay
                || AudioOutput.PlaybackState == PlaybackState.Paused) {
                StopPlaybackCore();
            }
            renderCancellation?.Cancel();
        }

        /// <summary>
        /// After solo/mute, VolumeChange already retargets live faders. Never stop
        /// the transport here — that caused a hitch when switching solo between tracks.
        /// Only drop a <em>paused</em> warm mix when muted tracks may be missing from
        /// the session (<see cref="Preferences.SerializablePreferences.SkipRenderingMutedTracks"/>),
        /// so the next Play rebuilds with the unmuted tracks included.
        /// </summary>
        void DiscardWarmMixAfterSoloMuteChange() {
            if (PlayingMaster || StartingToPlay) {
                return;
            }
            if (!pausedWithMix && masterMix == null) {
                return;
            }
            if (!Preferences.Default.SkipRenderingMutedTracks) {
                // Warm mix faders were already corrected via VolumeChange; keep it.
                return;
            }
            // 丢弃暂停快照时一并卸下 Pending 槽，否则取消旧任务后再没有写入者能补齐它们。
            StopPlayback();
            faders = null;
        }

        /// <summary>
        /// Cancels in-flight playback/pre-render work and clears the progress bar.
        /// Does not cancel export. Also drops any incomplete playback mix so
        /// HoldWhenUnready cannot hang forever on phrases that will never arrive;
        /// the next Play starts a fresh render pass.
        /// </summary>
        public void CancelActiveRender() {
            if (shuttingDown) return;
            Interlocked.Increment(ref playbackRenderGeneration);
            Interlocked.Increment(ref preRenderDebounceGen);
            lock (preRenderGate) {
                preRenderSuspended = true;
                preRenderDeferred = false;
                pendingForcedParts.Clear();
                renderCancellation?.Cancel();
            }
            StartingToPlay = false;
            // Incomplete mix after a cancelled RenderRequests would wait forever
            // under HoldWhenUnready; warm-resume would replay that dead mix.
            if (masterMix != null || pausedWithMix || PlayingMaster
                || AudioOutput.PlaybackState == PlaybackState.Playing
                || AudioOutput.PlaybackState == PlaybackState.Paused) {
                StopPlaybackCore();
            }
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, string.Empty));
        }

        public void ClearPhraseCache(UVoicePart part, IReadOnlyList<RenderPhrase> phrases) {
            foreach (var phrase in phrases) phrase.DeleteCacheFiles();
            lock (part) {
                MixPlanner.EvictPart(part);
                foreach (var phrase in phrases) PhraseWaveformCache.Remove(phrase.hash);
            }
            foreach (var phrase in phrases) {
                DocManager.Inst.ExecuteCmd(new PhraseRenderStateNotification(part, phrase, false));
            }
            DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
        }

        internal void ClearPlaybackCache() {
            var project = DocManager.Inst.Project;
            PhraseWaveformCache.Clear(MixPlanner);
            if (project == null || shuttingDown) return;
            lock (project) {
                foreach (var part in project.parts.OfType<UVoicePart>()) {
                    lock (part) {
                        // A very short replacement may already have completed.
                        if (!MixPlanner.IsPartReady(part, part.renderPhrases.Select(p => p.hash))) {
                            part.SetRenderMixComplete(false);
                        }
                    }
                }
            }
            DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
        }

        /// <summary>步数不属于工程的乐句哈希。切换质量时仅淘汰 DiffSinger 的播放缓存，保留分档磁盘缓存。</summary>
        public void RefreshDiffSingerQuality(bool force = false) {
            var project = DocManager.Inst.Project;
            if (project == null) return;
            bool changed = false;
            foreach (var part in project.parts.OfType<UVoicePart>()) {
                if ((uint)part.trackNo >= (uint)project.tracks.Count ||
                        project.tracks[part.trackNo].RendererSettings?.Renderer is not DiffSinger.DiffSingerRenderer) continue;
                if (!changed) CancelActiveRender();
                changed = true;
                MixPlanner.EvictPart(part);
                part.SetRenderMixComplete(false);
                lock (part) {
                    foreach (var phrase in part.renderPhrases) PhraseWaveformCache.Remove(phrase.hash);
                }
            }
            if (changed) DocManager.Inst.ExecuteCmd(new PreRenderNotification(force: force));
        }

        /// <summary>Stops owned playback work and releases the audio backend during application exit.</summary>
        public void Shutdown() {
            lock (lifecycleLock) {
                if (shuttingDown) {
                    return;
                }
                shuttingDown = true;
            }
            renderCancellation?.Cancel();
            exportCancellation?.Cancel();
            Interlocked.Increment(ref playbackRenderGeneration);
            StartingToPlay = false;
            pausedWithMix = false;
            masterMix = null;
            faders = null;
            loopEndTick = -1;
            playheadHoldMs = null;
            lock (preRenderGate) {
                preRenderDeferred = false;
                preRenderHolders = 0;
            }
            toneGenerator.EndAllTones();
            metronomeEngine.Stop();
            lock (lifecycleLock) {
                PlayingMaster = false;
                try {
                    AudioOutput.Stop();
                } catch (Exception e) {
                    Log.Warning(e, "Failed to stop audio during shutdown.");
                }
                try {
                    AudioOutput.Dispose();
                } catch (Exception e) {
                    Log.Warning(e, "Failed to dispose audio during shutdown.");
                }
            }
            DocManager.Inst.RemoveSubscriber(this);
        }

        public void UpdatePlayPos() {
            // A loop must not queue another Play on each UI tick while the device is starting.
            if (!PlayingMaster || StartingToPlay || AudioOutput == null) return;
            var state = AudioOutput.PlaybackState;
            if (state == PlaybackState.Playing) {
                var currentMasterMix = masterMix;
                if (currentMasterMix == null) {
                    return;
                }
                double currentMs = GetPlayheadClockMs(currentMasterMix);
                var timeAxis = DocManager.Inst.Project.timeAxis;
                int tick = timeAxis.MsPosToTickPos(currentMs);
                if (loopEndTick > 0 && tick >= loopEndTick) {
                    RestartLoop();
                    return;
                }
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, currentMasterMix.IsWaiting));
            } else if (state == PlaybackState.Stopped && loopEndTick > 0) {
                RestartLoop();
            }
        }

        void RestartLoop() {
            // 短循环不能每圈都取消长乐句。首次从选区中间起播或快照失效时才重建。
            if (masterMix != null && mixStartTick == loopStartTick && mixEndTick == loopEndTick && !NeedsFreshMix && !playbackMixDirty) {
                AudioOutput.Stop();
                pausedWithMix = true;
            }
            Play(DocManager.Inst.Project, tick: loopStartTick, endTick: loopEndTick, trackNo: mixTrackNo);
        }

        /// <summary>
        /// Post-fader peak for a track since the last poll (0 when not playing / no fader).
        /// </summary>
        public bool TryGetTrackPeak(int trackNo, out float peak) {
            peak = 0;
            if (!PlayingMaster || faders == null || trackNo < 0 || trackNo >= faders.Count) {
                return false;
            }
            peak = faders[trackNo].ConsumePeak();
            return true;
        }

        /// <summary>Fractional project tick from the audio clock for smooth UI scrolling.</summary>
        public bool TryGetSmoothPlayTick(out double tick) {
            tick = 0;
            if (!PlayingMaster || StartingToPlay || AudioOutput == null || AudioOutput.PlaybackState != PlaybackState.Playing) {
                return false;
            }
            var currentMasterMix = masterMix;
            if (currentMasterMix == null) {
                return false;
            }
            double currentMs = GetPlayheadClockMs(currentMasterMix);
            var timeAxis = DocManager.Inst.Project.timeAxis;
            int baseTick = timeAxis.MsPosToTickPos(currentMs);
            double tickStartMs = timeAxis.TickPosToMsPos(baseTick);
            double tickEndMs = timeAxis.TickPosToMsPos(baseTick + 1);
            double span = tickEndMs - tickStartMs;
            double frac = span > 1e-6 ? Math.Clamp((currentMs - tickStartMs) / span, 0, 1) : 0;
            tick = baseTick + frac;
            return true;
        }

        /// <summary>
        /// Playback clock in project ms. While the mix holds for render, reuse the
        /// first held sample so the playhead freezes instead of jittering.
        /// </summary>
        double GetPlayheadClockMs(MasterAdapter mix) {
            double ms = (AudioOutput.GetPosition() / sizeof(float) - mix.Waited / 2) * 1000.0 / 44100;
            double currentMs = startMs + ms;
            if (mix.IsWaiting) {
                playheadHoldMs ??= currentMs;
                return playheadHoldMs.Value;
            }
            playheadHoldMs = null;
            return currentMs;
        }

        public static float DecibelToVolume(double db) {
            return (db <= -24) ? 0 : (float)MusicMath.DecibelToLinear((db < -16) ? db * 2 + 16 : db);
        }

        // Exporting mixdown
        public async Task RenderMixdown(UProject project, string exportPath, int startTick = 0, int endTick = -1) {
            await Task.Run(() => {
                try {
                    RenderEngine engine = new RenderEngine(project, startTick, endTick);
                    var (startMs, endMs) = ExportRangeMs(project, startTick, endTick);
                    // A throwaway planner: the export session must not clobber a live
                    // playback session on the shared planner.
                    var planner = new MixPlanner();
                    var projectMix = engine.RenderMixdown(
                        RenderCancellation.Replace(ref exportCancellation), wait: true, applyMixFx: true, planner).Mix;
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exporting to {exportPath}."));

                    CheckFileWritable(exportPath);
                    WaveFileWriter.CreateWaveFile16(exportPath, ForExport(new ExportAdapter(projectMix, startMs, endMs)));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exported to {exportPath}."));
                } catch (IOException ioe) {
                    var customEx = new MessageCustomizableException($"Failed to export {exportPath}.", $"<translate:errors.failed.export>: {exportPath}", ioe);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to export {exportPath}."));
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to render.", $"<translate:errors.failed.render>: {exportPath}", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to render."));
                }
            });
        }

        // Export each unmuted voice track. A declined overwrite or a failed write is not a successful batch.
        public Task<bool> RenderToFiles(UProject project, string exportPath, int startTick = 0, int endTick = -1,
                Func<string[], Task<bool>>? confirmOverwrite = null) {
            return Task.Run(async () => {
                string file = exportPath;
                try {
                    RenderEngine engine = new RenderEngine(project, startTick, endTick);
                    var (startMs, endMs) = ExportRangeMs(project, startTick, endTick);
                    // A throwaway planner: the export session must not clobber a live
                    // playback session on the shared planner.
                    var planner = new MixPlanner();
                    (string TrackName, bool Muted)[] tracks;
                    lock (project) {
                        tracks = project.tracks.Select(t => (t.TrackName, t.Muted)).ToArray();
                    }
                    var trackMixes = engine.RenderTracks(DocManager.Inst.MainScheduler, ref exportCancellation, planner);
                    var outputs = PathManager.BuildExportPaths(exportPath, ".wav", trackMixes
                        .Select((mix, index) => (mix, index))
                        .Where(t => t.mix != null && t.index < tracks.Length && !tracks[t.index].Muted)
                        .Select(t => (t.mix, t.index, tracks[t.index].TrackName)));
                    if (confirmOverwrite != null) {
                        var existing = outputs.Select(o => o.File).Where(File.Exists).ToArray();
                        if (existing.Length > 0 && !await confirmOverwrite(existing)) return false;
                    }
                    foreach (var (mix, path) in outputs) {
                        file = path;
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exporting to {file}."));

                        CheckFileWritable(file);
                        WaveFileWriter.CreateWaveFile16(file, ForExport(new ExportAdapter(mix, startMs, endMs).ToMono(1, 0)));
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exported to {file}."));
                    }
                    return outputs.Length > 0;
                } catch (Exception ioe) when (ioe is IOException or UnauthorizedAccessException) {
                    var customEx = new MessageCustomizableException($"Failed to export {file}.", $"<translate:errors.failed.export>: {file}", ioe);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to export {file}."));
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to render."));
                }
                return false;
            });
        }

        private static (double startMs, double endMs) ExportRangeMs(UProject project, int startTick, int endTick) {
            if (endTick == -1) {
                return (0, double.PositiveInfinity);
            }
            return (project.timeAxis.TickPosToMsPos(startTick), project.timeAxis.TickPosToMsPos(endTick));
        }

        private void CheckFileWritable(string filePath) {
            if (!File.Exists(filePath)) {
                return;
            }
            using (FileStream fp = File.Open(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) {
                return;
            }
        }

        /// <summary>
        /// Keeps the background pre-render off the ONNX locks until the token is disposed:
        /// the pass in flight is cancelled and a fresh one is scheduled on release.
        /// </summary>
        public IDisposable HoldPreRender() {
            lock (preRenderGate) {
                preRenderHolders++;
                // 只让后台推理给交互式音高/音素计算让路，不能取消仍在填充设备快照的任务。
                if (backgroundRender is { IsRunning: true } && backgroundRender == renderCancellation) {
                    preRenderDeferred = true;
                    backgroundRender.Cancel();
                }
            }
            return new PreRenderHold(this);
        }

        void ReleasePreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0) {
                    preRenderHolders--;
                }
            }
            RunDeferredPreRender();
        }

        // 只消费当前代次欠下的一次请求。已经完成的工程没有定时轮询。
        void RunDeferredPreRender(RenderCancellation? completed = null) {
            lock (preRenderGate) {
                if (completed != null && completed != renderCancellation) return;
                if (preRenderDeferred) StartPreRenderIfReady();
            }
        }

        public void SetAutoPreRender(bool enabled) {
            Interlocked.Increment(ref preRenderDebounceGen);
            lock (preRenderGate) {
                Preferences.Default.PreRender = enabled;
                pendingForcedParts.Clear();
                preRenderSuspended = !enabled;
                preRenderDeferred = enabled;
                if (enabled) StartPreRenderIfReady();
                else backgroundRender?.Cancel();
            }
        }

        sealed class PreRenderHold : IDisposable {
            PlaybackManager owner;

            public PreRenderHold(PlaybackManager owner) {
                this.owner = owner;
            }

            public void Dispose() {
                Interlocked.Exchange(ref owner, null)?.ReleasePreRender();
            }
        }

        void SchedulePreRender(bool catchUp = false, bool force = false) {
            lock (preRenderGate) {
                if (shuttingDown || (!force && !Preferences.Default.PreRender)) return;
                if (catchUp && preRenderSuspended) return;
                preRenderSuspended = false;
                preRenderDeferred = true;
                // 新乐句陆续到齐只需补扫一次，不要让大工程的分句通知反复打断同一轮推理。
                if (!catchUp) backgroundRender?.Cancel();
                StartPreRenderIfReady();
            }
        }

        // 持有 preRenderGate。暂停和播放中均可补齐工程，但不能抢走冻结快照的唯一写入者。
        void StartPreRenderIfReady() {
            if (shuttingDown || preRenderSuspended || preRenderHolders > 0 || StartingToPlay ||
                    renderCancellation is { IsRunning: true } || MixPlanner.HasPendingSlots) return;
            preRenderDeferred = false;
            var doc = DocManager.Inst;
            if (doc.Project == null) return;
            var engine = new RenderEngine(doc.Project,
                focusPart: PlayingMaster ? null : preRenderFocusPart,
                focusTick: PlayingMaster ? doc.playPosTick : preRenderFocusTick);
            var render = backgroundRender = RenderCancellation.Replace(ref renderCancellation);
            _ = engine.PreRenderProject(render, MixPlanner).ContinueWith(_ => RunDeferredPreRender(render),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        #region ICmdSubscriber

        // A detached part can stay in undo history. Retire its PCM without
        // silencing a live or paused mix, and reclaim it on undo if still cached.
        void UpdatePartCache(UPart part, bool attached) {
            if (part is not UVoicePart voice) return;
            lock (voice) {
                MixPlanner.SetCurrentPhrases(voice, attached ? voice.renderPhrases.Select(p => p.hash) : []);
            }
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is RemovePartCommand remove) {
                UpdatePartCache(remove.part, isUndo);
            } else if (cmd is AddPartCommand add) {
                UpdatePartCache(add.part, !isUndo);
            } else if (cmd is ReplacePartCommand replace) {
                UpdatePartCache(isUndo ? replace.part : replace.newPart, true);
                UpdatePartCache(isUndo ? replace.newPart : replace.part, false);
            } else if (cmd is RemoveTrackCommand removeTrack) {
                foreach (var part in removeTrack.removedParts) UpdatePartCache(part, isUndo);
            } else if (cmd is SeekPlayPosTickNotification) {
                var _cmd = cmd as SeekPlayPosTickNotification;
                int tick = _cmd!.playPosTick;
                bool forceFresh = NeedsFreshMix;
                // Playhead-only seek: keep a warm masterMix (same as Pause) so the next
                // Play can resume without re-running RenderRequests. StopPlayback only
                // when there is no mix or the mix is dirty after edits.
                if (!forceFresh && masterMix != null) {
                    var timeAxis = DocManager.Inst.Project.timeAxis;
                    startMs = timeAxis.TickPosToMsPos(tick);
                    masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                    AudioOutput.Stop();
                    pausedWithMix = true;
                    PlayingMaster = false;
                    metronomeEngine.Stop();
                    loopEndTick = -1;
                    playheadHoldMs = null;
                } else {
                    StopPlayback();
                }
                playbackStartTick = tick;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, false, _cmd.pause));
            } else if (cmd is VolumeChangeNotification) {
                var _cmd = cmd as VolumeChangeNotification;
                if (faders != null && faders.Count > _cmd.TrackNo) {
                    // Soft-ramp only: instant SetScaleToTarget clicks when solo switches.
                    faders[_cmd.TrackNo].Scale = DecibelToVolume(_cmd.Volume);
                }
            } else if (cmd is SoloTrackNotification) {
                // Solo changes which tracks are effectively muted and which phrases
                // belong in the mix. Drop any warm paused mix so the next Play
                // rebuilds faders/slots from current Muted flags.
                DiscardWarmMixAfterSoloMuteChange();
            } else if (cmd is PanChangeNotification) {
                var _cmd = cmd as PanChangeNotification;
                if (faders != null && faders.Count > _cmd!.TrackNo) {
                    faders[_cmd.TrackNo].Pan = (float)_cmd.Pan;
                }
            } else if (cmd is TrackChangeMixFxCommand) {
                // Mix FX are baked into the per-track signal chain created at playback render time.
                // Simplest correct behavior is to stop playback so the next play recreates the mix with updated FX.
                StopPlayback();
            } else if (cmd is BpmCommand ||
                cmd is TimeSignatureCommand ||
                cmd is AddTempoChangeCommand ||
                cmd is DelTempoChangeCommand ||
                cmd is AddTimeSigCommand ||
                cmd is DelTimeSigCommand) {
                if (PlayingMaster && MetronomeEnabled) {
                    metronomeEngine.UpdateSchedule(DocManager.Inst.Project.timeAxis, DocManager.Inst.playPosTick);
                }
            } else if (cmd is LoadProjectNotification) {
                Interlocked.Increment(ref preRenderDebounceGen);
                lock (preRenderGate) {
                    preRenderDeferred = false;
                    preRenderSuspended = false;
                    pendingForcedParts.Clear();
                    renderCancellation?.Cancel();
                    backgroundRender = null;
                }
                Interlocked.Increment(ref playbackRenderGeneration);
                StopPlaybackCore();
                exportCancellation?.Cancel();
                MixPlanner.Clear();
                // Revoke the old writer before the final waveform reset.
                RenderEngine.InvalidateBlends();
                PhraseWaveformCache.Clear();
                preRenderFocusPart = null;
                preRenderFocusTick = -1;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(0));
            } else if (cmd is LoadPartNotification loadPart) {
                preRenderFocusPart = loadPart.part as UVoicePart;
                preRenderFocusTick = loadPart.tick;
            } else if (cmd is FocusNoteNotification focusNote) {
                preRenderFocusPart = focusNote.part as UVoicePart;
                preRenderFocusTick = focusNote.part?.position + focusNote.note.position ?? preRenderFocusTick;
            } else if (cmd is SetPlayPosTickNotification setPlayPosTick) {
                preRenderFocusTick = setPlayPosTick.playPosTick;
            } else if (cmd is PreRenderNotification preRender) {
                InvalidatePlaybackForProjectChange();
                if (preRender.part is UVoicePart voicePart) {
                    preRenderFocusPart = voicePart;
                }
                if (preRender.focusTick >= 0) {
                    preRenderFocusTick = preRender.focusTick;
                }
            }
            if (cmd is LoadProjectNotification) {
                SchedulePreRender();
            } else if (cmd is PhrasesUpdatedNotification { LivePitchOnly: false, part: UVoicePart ready } &&
                    DocManager.Inst.Project?.parts.Contains(ready) == true) {
                if (mixEndTick > 0 && (StartingToPlay || masterMix != null) &&
                        (mixTrackNo == -1 || mixTrackNo == ready.trackNo) &&
                        !MixPlanner.MatchesLoopLayout(ready, mixStartTick, mixEndTick)) {
                    playbackMixDirty = true;
                }
                lock (preRenderGate) {
                    bool forced = pendingForcedParts.Remove(ready);
                    if (forced || !DocManager.Inst.HasOpenUndoGroup) SchedulePreRender(catchUp: true, force: forced);
                }
            } else if (cmd is PreRenderNotification pre) {
                if (!(pre.force || Preferences.Default.PreRender)) return;
                int gen = Interlocked.Increment(ref preRenderDebounceGen);
                if (pre.force) {
                    lock (preRenderGate) {
                        // 关闭自动预渲染时，重录仍要等目标分句落地一次。不能让其他迟到的分句重启后台渲染。
                        if (!Preferences.Default.PreRender && DocManager.Inst.Project is { } project) {
                            foreach (var part in project.parts.OfType<UVoicePart>()) {
                                if (pre.part != null && pre.part != part) continue;
                                if (!part.PhonemesUpToDate || !part.WaitPhraseSource(TimeSpan.Zero)) pendingForcedParts.Add(part);
                            }
                            if (pre.part is UVoicePart target && pendingForcedParts.Contains(target)) {
                                preRenderSuspended = false;
                                return;
                            }
                        }
                        SchedulePreRender(force: true);
                    }
                    return;
                }
                // 只合并实际编辑；打开工程和空闲调档没有这段等待。
                Task.Delay(80).ContinueWith(_ => {
                    if (gen != Volatile.Read(ref preRenderDebounceGen)) {
                        return;
                    }
                    DocManager.Inst.PostOnUIThread?.Invoke(() => {
                        if (gen == Volatile.Read(ref preRenderDebounceGen)) SchedulePreRender();
                    });
                });
            }
        }

        #endregion
    }
    public class WaveformReadyNotification : UNotification {
        public override string ToString() => "Waveform rendered and ready";
    }
}
