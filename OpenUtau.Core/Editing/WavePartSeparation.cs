using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Editing {
    /// <summary>One local separation request, from the menu click through the UI-thread commit.</summary>
    public sealed class WavePartSeparation : ICmdSubscriber, IDisposable {
        public delegate Task SeparateFile(string input, string destination, bool vocalsOnly,
            IProgress<double> progress, CancellationToken token);

        readonly record struct Clip(UWavePart Source, string FilePath, int Position, int Skip, int Trim, int FadeIn, int FadeOut) {
            public static Clip Capture(UWavePart part) => new(part, part.FilePath, part.position,
                part.skip, part.trim, part.fadein, part.fadeout);
        }

        readonly DocManager document = DocManager.Inst;
        readonly CancellationTokenSource cancellation = new();
        readonly UProject project;
        readonly UTrack source;
        readonly int trackNo;
        readonly UPart[] originalParts;
        readonly Clip[] clips;
        readonly string projectFile;
        readonly (bool Mute, bool Solo, double Volume, double Pan) mix;
        readonly string outputDirectory;

        public bool MuteSource => clips.Length == originalParts.Length;
        public bool ProjectChanged { get; private set; }
        public CancellationToken Token => cancellation.Token;

        public static WavePartSeparation? Capture(UTrack track, UWavePart? selected = null) {
            var document = DocManager.Inst;
            var project = document.Project;
            if (document.HasOpenUndoGroup || project.tracks.ElementAtOrDefault(track.TrackNo) != track) {
                return null;
            }
            var parts = project.parts.Where(part => part.trackNo == track.TrackNo).ToArray();
            var clips = parts.OfType<UWavePart>().Where(part => selected == null || part == selected)
                .OrderBy(part => part.position).Select(Clip.Capture).ToArray();
            if (clips.Length == 0) return null;
            foreach (var clip in clips) {
                if (!File.Exists(clip.FilePath)) throw new FileNotFoundException(null, clip.FilePath);
            }
            return new WavePartSeparation(project, track, parts, clips);
        }

        WavePartSeparation(UProject project, UTrack track, UPart[] parts, Clip[] clips) {
            this.project = project;
            source = track;
            trackNo = track.TrackNo;
            originalParts = parts;
            this.clips = clips;
            projectFile = project.FilePath;
            mix = (track.Mute, track.Solo, track.Volume, track.Pan);
            string folder = string.IsNullOrWhiteSpace(projectFile)
                ? PathManager.Inst.DataPath : Path.GetDirectoryName(Path.GetFullPath(projectFile))!;
            outputDirectory = Path.Combine(folder, "Separated Audio");
            document.AddSubscriber(this);
        }

        public void Cancel() => cancellation.Cancel();

        public void Dispose() {
            document.RemoveSubscriber(this);
            cancellation.Dispose();
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            // Background phonemization can advance DocRevision even without an edit.
            if (cmd is not UNotification || cmd is LoadProjectNotification) {
                ProjectChanged = true;
                Cancel();
            }
        }

        void CheckDocument() {
            // The mix controls can update track fields directly, outside an undo group.
            if (document.Project != project || project.FilePath != projectFile || document.HasOpenUndoGroup ||
                mix != (source.Mute, source.Solo, source.Volume, source.Pan) || source.TrackNo != trackNo ||
                project.tracks.ElementAtOrDefault(trackNo) != source ||
                !project.parts.Where(part => part.trackNo == trackNo).SequenceEqual(originalParts) ||
                clips.Any(clip => clip != Clip.Capture(clip.Source))) {
                ProjectChanged = true;
                Cancel();
            }
            Token.ThrowIfCancellationRequested();
        }

        // Only publish complete WAVs. File.Move without overwrite also protects a file that
        // appears between inference and commit, including a previous run of the same job.
        string PublishOutput(string temporary, string input, bool vocalsOnly) {
            string suffix = vocalsOnly ? "vocals" : "instrumental";
            string basename = $"{Path.GetFileNameWithoutExtension(input)}-{suffix}";
            for (int i = 1; ; i++) {
                string name = i == 1 ? basename : $"{basename} ({i})";
                string path = Path.Combine(outputDirectory, name + ".wav");
                try {
                    File.Move(temporary, path);
                    return path;
                } catch (IOException) when (File.Exists(path)) { }
            }
        }

        public async Task<UTrack> ApplyAsync(bool vocalsOnly, string trackLabel, string undoKey,
                SeparateFile separate, IProgress<(string File, double Fraction)> progress) {
            CheckDocument();
            var track = new UTrack($"{source.TrackName} ({trackLabel})") {
                TrackNo = trackNo + 1,
                Volume = source.Volume, Pan = source.Pan, MixFx = source.MixFx?.Clone(),
                Solo = MuteSource && source.Solo,
            };
            var files = clips.GroupBy(clip => Path.GetFullPath(clip.FilePath),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
            var waves = new List<UWavePart>();
            var parts = new List<UWavePart>();
            bool createdDirectory = false;
            try {
                if (!Directory.Exists(outputDirectory)) {
                    Directory.CreateDirectory(outputDirectory);
                    createdDirectory = true;
                }
                for (int i = 0; i < files.Length; i++) {
                    CheckDocument();
                    string input = files[i].Key;
                    string path = Path.Combine(outputDirectory, $".{Guid.NewGuid():N}.tmp");
                    // The separator replaces its destination. Only give it a name we own.
                    using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    var wave = new UWavePart { FilePath = path };
                    waves.Add(wave);
                    var step = new FileProgress(progress, Path.GetFileName(input), i, files.Length);
                    step.Report(0);
                    await separate(input, path, vocalsOnly, step, Token);
                    CheckDocument();

                    // Process each source file once, even if it has been cut into many regions.
                    // Wait for all file handles to close before allowing cancellation cleanup.
                    wave.Load(project);
                    if (await wave.Peaks == null || wave.Samples is not { Length: > 0 }) {
                        throw new InvalidDataException($"Invalid WAV file: {path}");
                    }
                }
                CheckDocument();
                for (int i = 0; i < files.Length; i++) {
                    var wave = waves[i];
                    wave.FilePath = PublishOutput(wave.FilePath, files[i].Key, vocalsOnly);
                    foreach (var clip in files[i]) {
                        var part = wave.SliceAt(project, 0, wave.End, 0, track.TrackNo);
                        part.position = clip.Position;
                        part.skip = clip.Skip;
                        part.trim = clip.Trim;
                        part.fadein = clip.FadeIn;
                        part.fadeout = clip.FadeOut;
                        part.Validate(default, project, track);
                        if (part.Duration <= 0) throw new InvalidDataException($"Invalid WAV duration: {wave.FilePath}");
                        parts.Add(part);
                    }
                }
                CheckDocument();
                document.RemoveSubscriber(this);
                document.StartUndoGroup(undoKey);
                try {
                    document.ExecuteCmd(new AddTrackCommand(project, track));
                    foreach (var part in parts) document.ExecuteCmd(new AddPartCommand(project, part));
                    if (MuteSource) document.ExecuteCmd(new MuteSourceCommand(project, source));
                } catch {
                    document.RollBackUndoGroup();
                    throw;
                } finally {
                    document.EndUndoGroup();
                }
                return track;
            } finally {
                // A committed track needs its audio after saving, undoing and redoing.
                if (!project.tracks.Contains(track)) {
                    foreach (var wave in waves) {
                        try { File.Delete(wave.FilePath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                            Log.Warning(ex, "Could not remove unused separation output {File}", wave.FilePath);
                        }
                    }
                    if (createdDirectory) {
                        // Never remove a pre-existing directory or any files added by someone else.
                        try { Directory.Delete(outputDirectory, recursive: false); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                            Log.Debug(ex, "Keeping separation directory {Directory}", outputDirectory);
                        }
                    }
                }
            }
        }

        sealed class FileProgress(IProgress<(string, double)> progress, string name, int index, int total) : IProgress<double> {
            public void Report(double value) => progress.Report((name, (index + Math.Clamp(value, 0, 1)) / total));
        }

        sealed class MuteSourceCommand : TrackCommand {
            readonly bool mute, solo;
            public MuteSourceCommand(UProject project, UTrack track) {
                this.project = project;
                this.track = track;
                mute = track.Mute;
                solo = track.Solo;
            }
            public override void Execute() { track.Solo = false; track.Mute = true; project.RefreshMutedStates(); }
            public override void Unexecute() { track.Solo = solo; track.Mute = mute; project.RefreshMutedStates(); }
            public override string ToString() => "Mute source after audio separation";
        }
    }
}
