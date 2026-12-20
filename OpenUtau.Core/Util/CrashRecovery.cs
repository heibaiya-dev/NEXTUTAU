using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Util {
    public enum CrashSaveState { NoProject, Saved, Failed, NativeCrash }

    /// <summary>A crash copy is a separate USTX, never a regular save or an in-place autosave.</summary>
    public sealed record CrashRecovery(CrashSaveState State, string? FilePath = null, string? Failure = null) {
        public const string Suffix = "-Crashsave.ustx";

        public static CrashRecovery SaveProject(UProject? project, string backupsDirectory) {
            if (project == null) {
                return new(CrashSaveState.NoProject);
            }
            // A failed worker can still own the document lock. Do not deadlock the crash handler.
            if (!Monitor.TryEnter(project, TimeSpan.FromSeconds(1))) {
                return new(CrashSaveState.Failed, Failure: "Project busy");
            }
            try {
                var name = "Untitled";
                if (!string.IsNullOrWhiteSpace(project.FilePath)) {
                    try {
                        var original = Path.GetFullPath(project.FilePath);
                        name = Path.GetFileNameWithoutExtension(original);
                        return WriteCopy(project, Path.GetDirectoryName(original)!, name);
                    } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) {
                        // A read-only or disconnected project directory must not prevent recovery.
                    }
                }
                var directory = Directory.CreateDirectory(backupsDirectory).FullName;
                return WriteCopy(project, directory, name);
            } catch (Exception e) {
                return new(CrashSaveState.Failed, Failure: e.GetType().Name);
            } finally {
                Monitor.Exit(project);
            }
        }

        static CrashRecovery WriteCopy(UProject project, string directory, string name) {
            string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
            bool created = false;
            try {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    created = true;
                    using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true);
                    Serialize(project, temporary, writer);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }
                // Publish only a complete file. The move itself refuses replacement even if another
                // process creates the destination between choosing the name and committing it.
                for (int i = 1; ; i++) {
                    var stem = i == 1 ? name : $"{name}-{i}";
                    string destination = Path.Combine(directory, stem + Suffix);
                    try {
                        File.Move(temporary, destination, overwrite: false);
                        created = false;
                        return new(CrashSaveState.Saved, destination);
                    } catch (IOException) when (File.Exists(destination) || Directory.Exists(destination)) {
                        // Keep all previous recovery files.
                    }
                }
            } finally {
                if (created) {
                    try { File.Delete(temporary); } catch { }
                }
            }
        }

        static void Serialize(UProject project, string destination, TextWriter writer) {
            var original = project.FilePath;
            var version = project.ustxVersion;
            var paths = project.parts.OfType<UWavePart>().Select(p => (part: p, p.relativePath)).ToArray();
            try {
                // BeforeSave computes audio paths relative to the project. This also handles a new,
                // untitled project and a fallback directory on a different volume.
                project.FilePath = destination;
                project.ustxVersion = Format.Ustx.kUstxVersion;
                project.BeforeSave();
                // An unrelated worker may still be holding the shared YAML serializer lock.
                new Yaml().Serialize(writer, project);
            } finally {
                project.AfterSave();
                project.FilePath = original;
                project.ustxVersion = version;
                foreach (var (part, path) in paths) {
                    part.relativePath = path;
                }
            }
        }
    }
}
