using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public partial class DocManager {
        long saveGeneration;
        bool manualSaveInProgress;
        Task<bool>? pendingSave;

        public Task<bool>? PendingSave => pendingSave is { IsCompleted: false } ? pendingSave : null;

        internal void ProjectWritten(UProject project) {
            if (!ReferenceEquals(project, Project)) return;
            saveGeneration++;
            PreservePendingSidecarOnly(project);
        }

        /// <summary>
        /// Called on the UI thread. True means it is safe to continue a close or
        /// project switch. A successful write of an earlier edit can return false.
        /// </summary>
        public async Task<bool> SaveProjectAsync(string file = "", bool automatic = false,
                CancellationToken cancellationToken = default) {
            ThreadGuard.AssertUi();
            var project = Project;
            if (file == null || project == null || HasOpenUndoGroup) return false;
            while (PendingSave is { } previous) {
                if (automatic) return false;
                bool saved = await previous;
                if (!ReferenceEquals(project, Project) || HasOpenUndoGroup || cancellationToken.IsCancellationRequested) {
                    return false;
                }
                if (saved && ChangesSaved && (file == "" || file == project.FilePath)) return true;
            }
            if (cancellationToken.IsCancellationRequested) return false;
            var path = file == "" ? project.FilePath : file;
            if (string.IsNullOrWhiteSpace(path)) return false;
            pendingSave = WriteSnapshotAsync(project, path, automatic, cancellationToken);
            return await pendingSave;
        }

        async Task<bool> WriteSnapshotAsync(UProject project, string path, bool automatic, CancellationToken token) {
            var generation = saveGeneration;
            var undoPoint = undoQueue.LastOrDefault();
            var originalPath = project.FilePath;
            string? temp = null;
            bool Superseded() => token.IsCancellationRequested || generation != saveGeneration
                || !ReferenceEquals(project, Project) || originalPath != project.FilePath;
            try {
                if (!automatic) {
                    manualSaveInProgress = true;
                    ExecuteCmd(new LoadingNotification(typeof(DocManager), true, "save"));
                }
                var snapshot = project.CaptureForSave(path);
                // Stage next to the target. Only the UI thread may publish the file,
                // in order with project switches, synchronous saves and autosaves.
                string target = await Task.Run(() => {
                    var info = new FileInfo(path);
                    var dest = info.LinkTarget == null ? info.FullName : info.ResolveLinkTarget(true)!.FullName;
                    temp = Path.Combine(Path.GetDirectoryName(dest)!, $"{Guid.NewGuid():N}.tmp");
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(stream, Encoding.UTF8)) {
                        Yaml.DefaultSerializer.Serialize(writer, snapshot);
                    }
                    return dest;
                }, token);
                if (Superseded()) return false;
                if (automatic && (HasOpenUndoGroup || undoPoint != undoQueue.LastOrDefault())) return false;
                if (File.Exists(target)) {
                    if ((File.GetAttributes(target) & FileAttributes.ReadOnly) != 0) {
                        throw new UnauthorizedAccessException(target);
                    }
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp!, File.GetUnixFileMode(target));
                }
                File.Move(temp!, target, true);
                temp = null;
                Format.Ustx.CompleteSave(path, project);
                savedPoint = undoPoint;
            } catch (Exception ex) {
                if (!Superseded()) {
                    var error = new MessageCustomizableException($"Failed to save ustx: {path}",
                        $"<translate:errors.failed.save>: {path}", ex);
                    ExecuteCmd(new ErrorMessageNotification(error));
                }
                return false;
            } finally {
                if (!automatic) {
                    manualSaveInProgress = false;
                    ExecuteCmd(new LoadingNotification(typeof(DocManager), false, "save"));
                }
                if (temp != null) {
                    try { File.Delete(temp); }
                    catch (Exception e) { Log.Warning(e, "Failed to clean up {Temp}", temp); }
                }
            }
            Publish(new SaveProjectNotification(path) { Succeeded = true });
            return ReferenceEquals(project, Project) && !HasOpenUndoGroup && ChangesSaved;
        }
    }
}
