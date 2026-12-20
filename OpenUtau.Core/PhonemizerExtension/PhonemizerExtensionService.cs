using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Nu;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.PhonemizerExtension {
    public enum PhonemizerExtensionOutcome { Idle, Matched, NoMatch, NoModel, RequestFailed, CacheError }

    public readonly record struct PhonemizerExtensionStatus(int Entries, int Pending, int Backoff,
        PhonemizerExtensionOutcome LastOutcome);

    internal readonly record struct ExtensionSettings(PhonemizerExtensionMode Mode, string ModelId) {
        public bool Enabled => Mode is PhonemizerExtensionMode.Normal or PhonemizerExtensionMode.Active
            && !string.IsNullOrWhiteSpace(ModelId);
    }

    public static class PhonemizerExtensionService {
        static ExtensionSettings Settings => new(Preferences.Default.PhonemizerExtensionMode,
            Preferences.Default.PhonemizerExtensionModelId);
        static readonly Lazy<PronunciationQueue> queue = new(() => new PronunciationQueue(
            Path.Combine(PathManager.Inst.CachePath, "phonemizer-extension-v1.json"),
            () => Settings, AgentModelCatalog.Find, () => DocManager.Inst.Project,
            action => DocManager.Inst.PostOnUIThread(action), Revalidate));

        public static bool IsEnabled => Settings.Enabled;
        public static PhonemizerExtensionStatus Status => queue.Value.Status;
        public static Task<bool> ClearCacheAsync() => queue.Value.ClearAsync();

        /// <summary>Called by the settings page on the UI thread. Do not change the chat model.</summary>
        public static void Configure(PhonemizerExtensionMode mode, string modelId) {
            if (!Enum.IsDefined(mode)) mode = PhonemizerExtensionMode.Off;
            var before = Settings;
            var after = new ExtensionSettings(mode, modelId);
            if (before == after) return;
            Preferences.Default.PhonemizerExtensionMode = mode;
            Preferences.Default.PhonemizerExtensionModelId = modelId;
            if (queue.IsValueCreated) queue.Value.CancelOutstanding();
            Preferences.Save();
            // Revert already generated phones when switched off. Never edit notes or project history.
            if ((!before.Enabled && !after.Enabled) || DocManager.Inst.PhonemizerRunner == null) return;
            var project = DocManager.Inst.Project;
            foreach (var part in project.parts.OfType<UVoicePart>().Where(p => p.notes.Count > 0).ToArray()) {
                Revalidate(project, part);
            }
        }

        static void Revalidate(UProject project, UVoicePart part) =>
            project.Validate(new ValidateOptions { Part = part, SkipTiming = true });

        public static Phonemizer.Result Resolve(USinger singer, Phonemizer phonemizer, Phonemizer.Note note,
                Phonemizer.Result original, UVoicePart part) =>
            Resolve(singer, phonemizer, note, original, part, part.NotesTimestampForExtension);

        internal static Phonemizer.Result Resolve(USinger singer, Phonemizer phonemizer, Phonemizer.Note note,
                Phonemizer.Result original, UVoicePart part, long timestamp,
                Phonemizer.Note? previous = null, int tailTicks = 0) {
            if (!IsEnabled || DocManager.Inst.PostOnUIThread == null) return original;
            try {
                return queue.Value.Resolve(singer, phonemizer, note, original, part, timestamp, previous, tailTicks);
            } catch (Exception ex) {
                // Plugins are third-party code. Don't let an optional lookup stop the runner or log the lyric.
                Log.Warning("Phonemizer extension skipped a lookup ({ErrorType})", ex.GetType().Name);
                return original;
            }
        }
    }

    /// <summary>Read the live notes and routing only on the UI thread.</summary>
    internal sealed record PronunciationTarget(UProject Project, UVoicePart Part, long Timestamp, int Position,
            int Tone, string Lyric, USinger Singer, Phonemizer Phonemizer) {
        public bool IsCurrent(UProject current) {
            if (!ReferenceEquals(current, Project) || !current.parts.Contains(Part)
                    || Timestamp != Part.NotesTimestampForExtension
                    || (uint)Part.trackNo >= (uint)current.tracks.Count) return false;
            var track = current.tracks[Part.trackNo];
            var note = Part.notes.FirstOrDefault(n => n.position + Part.position == Position && n.tone == Tone);
            if (note == null || note.OverlapError || note.Extends != null
                    || note.phonemeOverrides.Any(o => !string.IsNullOrWhiteSpace(o.phoneme))) return false;
            if (track.Singer is NuSinger nu) {
                var route = nu.Resolve(note.lyric.Trim());
                return ReferenceEquals(route.Singer, Singer) && route.Lyric == Lyric;
            }
            return ReferenceEquals(track.Singer, Singer) && note.lyric.Trim() == Lyric
                && (string.IsNullOrEmpty(note.PhonemizerOverride)
                    ? ReferenceEquals(track.Phonemizer, Phonemizer) : note.PhonemizerOverride == Phonemizer.Name);
        }
    }
}
