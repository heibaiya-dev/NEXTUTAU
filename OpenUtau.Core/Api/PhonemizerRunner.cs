using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.PhonemizerExtension;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Api {
    internal class PhonemizerRequest {
        public USinger singer;
        public UVoicePart part;
        public long timestamp;
        public int[] noteIndexes;
        public Phonemizer.Note[][] notes;
        public Phonemizer[] phonemizers; 
        public int[] notePhonemizerIndices; 
        public TimeAxis timeAxis;
        public PhonemizerRequest[]? languageRuns;
        public UTrack? memberTrack;
        public Exception? setupError;
    }

    internal class PhonemizerResponse {
        public UVoicePart part;
        public long timestamp;
        public int[] noteIndexes;
        public Phonemizer.Phoneme[][] phonemes;
    }

    internal class PhonemizerRunner : IDisposable {
        private readonly TaskScheduler mainScheduler;
        private readonly CancellationTokenSource shutdown = new CancellationTokenSource();
        private readonly BlockingCollection<PhonemizerRequest> requests = new BlockingCollection<PhonemizerRequest>();
        private readonly object busyLock = new object();
        private Thread thread;

        public PhonemizerRunner(TaskScheduler mainScheduler) {
            this.mainScheduler = mainScheduler;
            thread = new Thread(PhonemizerLoop) {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
            };
            thread.Start();
        }

        public void Push(PhonemizerRequest request) {
            requests.Add(request);
        }

        void PhonemizerLoop() {
            var parts = new HashSet<UVoicePart>();
            var toRun = new List<PhonemizerRequest>();
            while (!shutdown.IsCancellationRequested) {
                lock (busyLock) {
                    while (requests.TryTake(out var request)) {
                        toRun.Add(request);
                    }
                    foreach (var request in toRun) {
                        parts.Add(request.part);
                    }
                    for (int i = toRun.Count - 1; i >= 0; i--) {
                        if (parts.Remove(toRun[i].part)) {
                            SendResponse(Phonemize(toRun[i]));
                        }
                    }
                    parts.Clear();
                    toRun.Clear();
                    try {
                        toRun.Add(requests.Take(shutdown.Token));
                    } catch (OperationCanceledException) { }
                }
            }
        }

        /// <summary>
        /// Calls SetSinger, showing "Initializing phonemizer..." only if it takes
        /// noticeably long, so the common no-op call does not flicker the progress bar.
        /// </summary>
        static void SetSingerWithProgress(Phonemizer p, USinger singer) {
            const int showAfterMs = 300;
            var gate = new object();
            bool shown = false;
            bool done = false;
            using var timer = new Timer(_ => {
                lock (gate) {
                    if (done) {
                        return;
                    }
                    shown = true;
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Initializing {p.Name}..."));
                }
            }, null, showAfterMs, Timeout.Infinite);
            try {
                p.SetSinger(singer);
            } finally {
                lock (gate) {
                    done = true;
                    if (shown) {
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ""));
                    }
                }
            }
        }

        void SendResponse(PhonemizerResponse response) {
            Task.Factory.StartNew(_ => {
                var project = DocManager.Inst.Project;
                if (project?.parts.Contains(response.part) != true || !response.part.SetPhonemizerResponse(response)) return;
                project.Validate(new ValidateOptions {
                    SkipTiming = true,
                    Part = response.part,
                    SkipPhonemizer = true,
                });
                DocManager.Inst.ExecuteCmd(new PhonemizedNotification(response.part));
            }, null, CancellationToken.None, TaskCreationOptions.None, mainScheduler);
        }

        internal static PhonemizerResponse Phonemize(PhonemizerRequest request) {
            var notes = request.notes;
            var phonemizers = request.phonemizers;

            if (request.languageRuns != null) {
                // Each run has its own singer and neighbours. Publish one response so a later
                // edit can supersede the whole part, never just one of its languages.
                return new PhonemizerResponse {
                    part = request.part, timestamp = request.timestamp, noteIndexes = request.noteIndexes,
                    phonemes = request.languageRuns.SelectMany(run => Phonemize(run).phonemes).ToArray(),
                };
            }
            if (request.setupError != null) {
                return new PhonemizerResponse {
                    part = request.part, timestamp = request.timestamp, noteIndexes = request.noteIndexes,
                    phonemes = notes.Select(group => new[] { new Phonemizer.Phoneme {
                        phoneme = "error", position = group[0].position, error = request.setupError,
                    } }).ToArray(),
                };
            }

            if (request.singer == null || phonemizers == null || phonemizers.Length == 0) {
                return new PhonemizerResponse() {
                    noteIndexes = request.noteIndexes,
                    part = request.part,
                    phonemes = new Phonemizer.Phoneme[][] { },
                    timestamp = request.timestamp,
                };
            }
            // The pass competes with these CPU models for cores, and the phonemes produced
            // here invalidate it anyway.
            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            // SetUp may replace the lyric with a romanized form. Cache by the original text.
            var originalNotes = PhonemizerExtensionService.IsEnabled ? notes.Select(group => group[0]).ToArray() : null;
            foreach (var p in phonemizers) {
                p.SetUpException = null;
                try {
                    SetSingerWithProgress(p, request.singer);
                } catch (Exception e) {
                    Log.Error(e, $"phonemizer failed to set singer.");
                    p.SetUpException = e;
                }
                p.SetTiming(request.timeAxis);
                if (p.SetUpException == null) {
                    try {
                        p.SetUp(notes, DocManager.Inst.Project, request.memberTrack ?? DocManager.Inst.Project.tracks[request.part.trackNo]);
                    } catch (Exception e) {
                        Log.Error(e, $"phonemizer failed to setup.");
                        p.SetUpException = e;
                    }
                }
            }
            // Process back to front for end pushback, but store each group in its final
            // slot. Prepending to a list shifts every later group on every iteration.
            var result = new Phonemizer.Phoneme[notes.Length][];
            for (int i = notes.Length - 1; i >= 0; i--) {
                var phonemizer = phonemizers[request.notePhonemizerIndices[i]];
                if (phonemizer.SetUpException != null) {
                    // Short-circuit: return an error phoneme for this note group
                    result[i] = new Phonemizer.Phoneme[] {
                        new Phonemizer.Phoneme {
                            phoneme = "error",
                            position = notes[i][0].position,
                            error = phonemizer.SetUpException
                        }
                    };
                    continue; // Skip processing and go to the next note
                }
                Phonemizer.Result phonemizerResult;
                bool prevIsNeighbour = false;
                bool nextIsNeighbour = false;
                Phonemizer.Note[] prevs = Array.Empty<Phonemizer.Note>();
                Phonemizer.Note? prev = null;
                Phonemizer.Note? next = null;
                if (i > 0) {
                    prevs = notes[i - 1];
                    prev = notes[i - 1][0];
                    var prevLast = prevs[^1];
                    prevIsNeighbour = prevLast.position + prevLast.duration >= notes[i][0].position;
                }
                if (i < notes.Length - 1) {
                    next = notes[i + 1][0];
                    var thisLast = notes[i][^1];
                    int end = thisLast.position + thisLast.duration;
                    nextIsNeighbour = end >= next.Value.position;
                    if (result[i + 1].Length > 0) {
                        notes[i][^1].duration += Math.Min(0, result[i + 1][0].position - end);
                    }
                }
                try {
                    phonemizerResult = phonemizer.Process(
                        notes[i],
                        prev,
                        next,
                        prevIsNeighbour ? prev : null,
                        nextIsNeighbour ? next : null,
                        prevIsNeighbour ? prevs : Array.Empty<Phonemizer.Note>());
                } catch (Exception e) {
                    Log.Error(e, $"phonemizer error {notes[i][0].lyric}");
                    phonemizerResult = new Phonemizer.Result() {
                        phonemes = new Phonemizer.Phoneme[] {
                            new Phonemizer.Phoneme {
                                phoneme = "error",
                                error = e
                            }
                        }
                    };
                }
                phonemizerResult.phonemes ??= Array.Empty<Phonemizer.Phoneme>();
                if (phonemizer.LegacyMapping) {
                    for (var k = 0; k < phonemizerResult.phonemes.Length; k++) {
                        var phoneme = phonemizerResult.phonemes[k];
                        if (phoneme.error != null || string.IsNullOrWhiteSpace(phoneme.phoneme)) continue;
                        if (request.singer.TryGetMappedOto(phoneme.phoneme, notes[i][0].tone, out var oto)) {
                            phonemizerResult.phonemes[k].phoneme = oto.Alias;
                        }
                    }
                }
                if (originalNotes != null && !phonemizerResult.phonemes.Any(p => p.error?.GetBaseException() is ModelAssetMissingException)) {
                    var original = originalNotes[i];
                    original.duration = notes[i][0].duration;
                    int tailTicks = 0;
                    if (JapaneseAliasBridge.Supports(request.singer, phonemizer)) {
                        // 在延音组末尾分配短韵尾，已有独立韵尾音符时保留原分配。
                        int endTick = notes[i][^1].position + notes[i][^1].duration;
                        original.duration = endTick - original.position;
                        double endMs = request.timeAxis.TickPosToMsPos(endTick);
                        tailTicks = endTick - request.timeAxis.MsPosToTickPos(endMs - 85);
                        original.hasWrittenTail = nextIsNeighbour &&
                            JapaneseAliasBridge.HasWrittenTail(original.lyric, originalNotes[i + 1].lyric);
                    }
                    phonemizerResult = PhonemizerExtensionService.Resolve(request.singer, phonemizer,
                        original, phonemizerResult, request.part, request.timestamp,
                        prevIsNeighbour ? originalNotes[i - 1] : null, tailTicks);
                }
                for (var j = 0; j < phonemizerResult.phonemes.Length; j++) {
                    phonemizerResult.phonemes[j].phoneme ??= string.Empty;
                    phonemizerResult.phonemes[j].position += notes[i][0].position;
                }
                result[i] = phonemizerResult.phonemes;
            } 
            foreach (var p in phonemizers) {
                try {
                    p.CleanUp();
                } catch (Exception e) {
                    Log.Error(e, $"phonemizer failed to cleanup.");
                }
            }

            return new PhonemizerResponse() {
                noteIndexes = request.noteIndexes,
                part = request.part,
                phonemes = result,
                timestamp = request.timestamp,
            };
        }

        /// <summary>
        /// Wait already queued phonemizer requests to finish.
        /// Should only be used in command line mode.
        /// </summary>
        public void WaitFinish() {
            while (true) {
                lock (busyLock) {
                    if (requests.Count == 0) {
                        return;
                    }
                }
            }
        }

        public void Dispose() {
            if (shutdown.IsCancellationRequested) {
                return;
            }
            shutdown.Cancel();
            requests.CompleteAdding();
            if (thread != null && thread.Join(TimeSpan.FromSeconds(2))) {
                thread = null;
                requests.Dispose();
            } else {
                Log.Warning("Phonemizer worker did not stop before shutdown.");
            }
        }
    }
}
