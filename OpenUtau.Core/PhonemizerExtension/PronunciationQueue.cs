using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.PhonemizerExtension {
    /// <summary>
    /// The runner only checks in-memory data and registers interest. File access, model catalog
    /// resolution (including key decryption), candidate selection and HTTP all run off that thread.
    /// </summary>
    internal sealed class PronunciationQueue {
        sealed class Job {
            public readonly Dictionary<(UVoicePart, int), PronunciationTarget> Targets = new();
            public Task Work = Task.CompletedTask;
        }

        const int MaxPending = 128;
        const int MaxStored = 4096;
        readonly object gate = new();
        readonly Dictionary<string, string[]> cache = new(StringComparer.Ordinal);
        readonly Dictionary<string, DateTimeOffset> retryAfter = new(StringComparer.Ordinal);
        readonly Dictionary<string, Job> pending = new(StringComparer.Ordinal);
        readonly SemaphoreSlim requests = new(2);
        readonly SemaphoreSlim writes = new(1);
        readonly string path;
        readonly Func<ExtensionSettings> settings;
        readonly Func<string, AgentModelConfiguration?> findModel;
        readonly Func<UProject> project;
        readonly Action<Action> post;
        readonly Action<UProject, UVoicePart> revalidate;
        readonly HttpClient? http;
        readonly TimeProvider clock;
        readonly Task ready;
        CancellationTokenSource generation = new();
        PhonemizerExtensionOutcome outcome;
        bool cleared;

        internal PronunciationQueue(string path, Func<ExtensionSettings> settings,
                Func<string, AgentModelConfiguration?> findModel, Func<UProject> project, Action<Action> post,
                Action<UProject, UVoicePart> revalidate, HttpClient? http = null, TimeProvider? clock = null) {
            this.path = path;
            this.settings = settings;
            this.findModel = findModel;
            this.project = project;
            this.post = post;
            this.revalidate = revalidate;
            this.http = http;
            this.clock = clock ?? TimeProvider.System;
            ready = Task.Run(Load);
        }

        internal PhonemizerExtensionStatus Status {
            get {
                lock (gate) {
                    var now = clock.GetUtcNow();
                    return new(cache.Count, pending.Count, retryAfter.Count(p => p.Value > now), outcome);
                }
            }
        }

        internal Task WhenIdleAsync() {
            lock (gate) return Task.WhenAll(pending.Values.Select(j => j.Work).Append(ready));
        }

        internal Phonemizer.Result Resolve(USinger singer, Phonemizer phonemizer, Phonemizer.Note note,
                Phonemizer.Result original, UVoicePart part, long timestamp,
                Phonemizer.Note? previous = null, int tailTicks = 0) {
            var options = settings();
            if (!options.Enabled || part.NotesTimestampForExtension != timestamp) return original;
            var gap = PronunciationGap.Detect(singer, phonemizer, note, ref original, options.Mode, options.ModelId,
                previous, tailTicks);
            if (gap == null) return original;
            string[]? cached;
            lock (gate) cache.TryGetValue(gap.Key, out cached);
            if (cached != null && gap.IsUsable(cached)) return gap.Apply(original, cached);

            var target = new PronunciationTarget(project(), part, timestamp, note.position, note.tone, gap.Lyric,
                singer, phonemizer);
            lock (gate) {
                if (settings() != options || part.NotesTimestampForExtension != timestamp) return original;
                if (cached != null && cache.GetValueOrDefault(gap.Key) == cached) cache.Remove(gap.Key);
                if (retryAfter.TryGetValue(gap.Key, out var retry) && retry > clock.GetUtcNow()) return original;
                if (pending.TryGetValue(gap.Key, out var existing)) {
                    existing.Targets[(part, note.position)] = target;
                } else if (pending.Count < MaxPending) {
                    var job = new Job();
                    job.Targets[(part, note.position)] = target;
                    pending.Add(gap.Key, job);
                    var token = generation.Token;
                    job.Work = Task.Run(() => RunAsync(gap, job, options, token));
                }
            }
            return original;
        }

        // Never enumerate the editor's note collection on a worker. Recheck before sending queued
        // lyrics, and again after the model returns because the user may have edited or closed the part.
        async Task<bool> StillNeededAsync(Job job, ExtensionSettings options, CancellationToken token) {
            var checkedOnUi = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            post(() => {
                try {
                    PronunciationTarget[] targets;
                    lock (gate) targets = job.Targets.Values.ToArray();
                    checkedOnUi.TrySetResult(!token.IsCancellationRequested && options == settings()
                        && targets.Any(t => t.IsCurrent(project())));
                } catch (Exception ex) {
                    checkedOnUi.TrySetException(ex);
                }
            });
            return await checkedOnUi.Task.WaitAsync(token).ConfigureAwait(false);
        }

        async Task RunAsync(PronunciationGap gap, Job job, ExtensionSettings options, CancellationToken token) {
            string[]? aliases = null;
            var result = PhonemizerExtensionOutcome.Idle;
            try {
                await ready.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // A disk hit during startup needs one refresh but no HTTP call.
                string[]? loaded;
                lock (gate) cache.TryGetValue(gap.Key, out loaded);
                if (loaded != null && gap.IsUsable(loaded)) {
                    aliases = loaded;
                } else {
                    await requests.WaitAsync(token).ConfigureAwait(false);
                    try {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(35));
                        if (!await StillNeededAsync(job, options, deadline.Token).ConfigureAwait(false)) return;
                        var model = findModel(options.ModelId);
                        if (model?.IsValid != true || model.Id != options.ModelId) {
                            result = PhonemizerExtensionOutcome.NoModel;
                            return;
                        }
                        aliases = await PronunciationModel.RequestAsync(gap, model, deadline.Token, http).ConfigureAwait(false);
                        if (aliases == null) {
                            result = PhonemizerExtensionOutcome.NoMatch;
                            return;
                        }
                    } finally {
                        requests.Release();
                    }
                    lock (gate) {
                        if (token.IsCancellationRequested || settings() != options) return;
                        cache[gap.Key] = aliases;
                    }
                    if (!await PersistAsync().ConfigureAwait(false)) result = PhonemizerExtensionOutcome.CacheError;
                }
                if (result == PhonemizerExtensionOutcome.Idle) result = PhonemizerExtensionOutcome.Matched;
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                result = PhonemizerExtensionOutcome.RequestFailed;
                Log.Debug("Phonemizer extension request failed ({ErrorType})", ex.GetType().Name);
            } finally {
                PronunciationTarget[] targets = [];
                lock (gate) {
                    if (pending.GetValueOrDefault(gap.Key) == job) {
                        pending.Remove(gap.Key);
                        if (result != PhonemizerExtensionOutcome.Idle) {
                            outcome = result;
                            if (aliases == null) {
                                retryAfter[gap.Key] = clock.GetUtcNow().AddMinutes(2);
                            } else {
                                retryAfter.Remove(gap.Key);
                                targets = job.Targets.Values.ToArray();
                            }
                        }
                    }
                }
                if (targets.Length > 0) Refresh(targets, options, token);
            }
        }

        void Refresh(PronunciationTarget[] targets, ExtensionSettings options, CancellationToken token) {
            try {
                post(() => {
                    if (token.IsCancellationRequested || settings() != options) return;
                    var refreshed = new HashSet<UVoicePart>();
                    foreach (var target in targets) {
                        try {
                            if (!refreshed.Contains(target.Part) && target.IsCurrent(project())) {
                                refreshed.Add(target.Part);
                                revalidate(target.Project, target.Part);
                            }
                        } catch (Exception ex) {
                            Log.Warning("Phonemizer extension refresh failed ({ErrorType})", ex.GetType().Name);
                        }
                    }
                });
            } catch (Exception ex) {
                Log.Debug("Phonemizer extension dispatcher unavailable ({ErrorType})", ex.GetType().Name);
            }
        }

        internal void CancelOutstanding() {
            lock (gate) {
                _ = generation.CancelAsync();
                generation = new();
                pending.Clear();
                retryAfter.Clear();
                outcome = PhonemizerExtensionOutcome.Idle;
            }
        }

        internal Task<bool> ClearAsync() {
            lock (gate) {
                CancelOutstanding();
                cleared = true;
                cache.Clear();
            }
            return Task.Run(PersistAsync);
        }

        void Load() {
            try {
                if (!File.Exists(path)) return;
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (input.Length > 16 * 1024 * 1024) throw new InvalidDataException();
                var data = JsonSerializer.Deserialize<Dictionary<string, string[]>>(input);
                if (data == null) return;
                var valid = data.Where(p => p.Key.Length == 64 && p.Key.All(char.IsAsciiHexDigit)
                    && p.Value is { Length: > 0 and <= PronunciationGap.MaxPhones }
                    && p.Value.All(PronunciationGap.ValidAlias)).Take(MaxStored).ToArray();
                lock (gate) {
                    if (cleared) return;
                    foreach (var entry in valid) cache.TryAdd(entry.Key, entry.Value);
                }
            } catch (Exception ex) {
                lock (gate) if (!cleared) outcome = PhonemizerExtensionOutcome.CacheError;
                Log.Debug("Phonemizer cache read failed ({ErrorType})", ex.GetType().Name);
            }
        }

        async Task<bool> PersistAsync() {
            await writes.WaitAsync().ConfigureAwait(false);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                Dictionary<string, string[]> snapshot;
                lock (gate) snapshot = cache.TakeLast(MaxStored).ToDictionary(p => p.Key, p => p.Value);
                if (snapshot.Count == 0) {
                    if (File.Exists(path)) File.Delete(path);
                } else {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                        await JsonSerializer.SerializeAsync(output, snapshot).ConfigureAwait(false);
                    }
                    File.Move(temp, path, overwrite: true);
                }
                return true;
            } catch (Exception ex) {
                lock (gate) outcome = PhonemizerExtensionOutcome.CacheError;
                Log.Debug("Phonemizer cache write failed ({ErrorType})", ex.GetType().Name);
                try { File.Delete(temp); } catch { }
                return false;
            } finally {
                writes.Release();
            }
        }
    }
}
