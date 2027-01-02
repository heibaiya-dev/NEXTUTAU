using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Classic;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Lib;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public struct ValidateOptions {
        public bool SkipTiming;
        public UPart Part;
        public bool SkipPhonemizer;
        public bool SkipPhoneme;
    }

    public partial class DocManager : SingletonBase<DocManager> {
        DocManager() {
            Project = new UProject();
        }

        private Thread mainThread;
        private TaskScheduler mainScheduler;

        public int playPosTick = 0;
        public int rangeStartTick = 0;
        public int rangeEndTick = 0;

        private readonly List<WarningNotification> warnings = new List<WarningNotification>();
        public IReadOnlyList<WarningNotification> Warnings => warnings;

        public TaskScheduler MainScheduler => mainScheduler;
        public Action<Action> PostOnUIThread { get; set; }

        /// <summary>
        /// Monotonic revision of the mutable document; bumped by every
        /// committed write on the UI thread.
        /// </summary>
        public Pipeline.DocRevision Revision { get; private set; } = new Pipeline.DocRevision(0);
        private void BumpRevision() {
            Revision = new Pipeline.DocRevision(Revision.Value + 1);
            Pipeline.DocumentSnapshotStore.Inst.SetRevision(Revision);
        }

        /// <summary>
        /// Test seam: when set, commands are routed here instead of the normal
        /// main-thread post/execute path.
        /// </summary>
        internal Action<UCommand> CommandSink { get; set; }

        /// <summary>
        /// Test seam: installs a project without the load notification; returns the
        /// previous one for restoration.
        /// </summary>
        internal UProject TakeProjectForTest(UProject project) {
            var previous = Project;
            Project = project;
            return previous;
        }

        public Plugin[] Plugins { get; private set; }
        public PhonemizerFactory[] PhonemizerFactories { get; private set; }
        public UProject Project { get; private set; }
        public bool HasOpenUndoGroup => undoGroup != null;
        public List<UPart>? PartsClipboard { get; set; }
        public List<UNote>? NotesClipboard { get; set; }
        public CurveSelection? CurvesClipboard { get; set; }
        internal PhonemizerRunner? PhonemizerRunner { get; private set; }
        private Pipeline.PhraseSourceBuilder? phraseSourceBuilder;
        private int shutdown;
        public bool IsInitialized { get; private set; }

        /// <summary>
        /// Test seam: installs a phonemizer runner for the duration of a test.
        /// </summary>
        internal void SetPhonemizerRunnerForTest(PhonemizerRunner runner) {
            PhonemizerRunner = runner;
        }

        public List<Type> ExternalBatchEditTypes { get; private set; } = new List<Type>();

        public void Initialize(Thread mainThread, TaskScheduler mainScheduler) {
            SearchAllPlugins();
            SearchAllLegacyPlugins();
            this.mainThread = mainThread;
            this.mainScheduler = mainScheduler;
            ThreadGuard.SetUiThread(mainThread);
            PhonemizerRunner = new PhonemizerRunner(mainScheduler);
            // The phrase source builder installs itself as the current worker;
            // without one, parts build their phrases inline.
            phraseSourceBuilder = new Pipeline.PhraseSourceBuilder(mainScheduler);
            RealTimePitchGenerationService.Inst.Initialize();
            IsInitialized = true;
        }

        /// <summary>Stops document workers and subscriptions before the desktop lifetime exits.</summary>
        public void Shutdown() {
            if (Interlocked.Exchange(ref shutdown, 1) != 0) {
                return;
            }
            DiffSingerRealCurveScheduler.CancelAll();
            RealTimePitchGenerationService.Inst.Dispose();
            phraseSourceBuilder?.Dispose();
            phraseSourceBuilder = null;
            PhonemizerRunner?.Dispose();
            PhonemizerRunner = null;
        }

        public void SearchAllLegacyPlugins() {
            try {
                var stopWatch = Stopwatch.StartNew();
                Plugins = PluginLoader.LoadAll(PathManager.Inst.PluginsPath);
                stopWatch.Stop();
                Log.Information($"Search all legacy plugins: {stopWatch.Elapsed}");
            } catch (Exception e) {
                Log.Error(e, "Failed to search legacy plugins.");
                Plugins = new Plugin[0];
            }
        }

        public void SearchAllPlugins() {
            const string kBuiltin = "OpenUtau.Plugin.Builtin.dll";
            var stopWatch = Stopwatch.StartNew();
            LogPhonemizerApiSurface();
            var files = new List<string>();
            try {
                // AppContext.BaseDirectory already ends with a separator; do not GetDirectoryName
                // (that can climb to the parent folder when the trailing slash is missing).
                string builtinPath = Path.Combine(AppContext.BaseDirectory, kBuiltin);
                if (File.Exists(builtinPath)) {
                    files.Add(builtinPath);
                }
                Directory.CreateDirectory(PathManager.Inst.PluginsPath);
                string oldBuiltin = Path.Combine(PathManager.Inst.PluginsPath, kBuiltin);
                if (File.Exists(oldBuiltin)) {
                    File.Delete(oldBuiltin);
                }
                // App-bundled plugins shipped next to the executable (Lunai language packs).
                string bundledPlugins = Path.Combine(AppContext.BaseDirectory, "Plugins");
                if (Directory.Exists(bundledPlugins)) {
                    SearchPluginInternal(bundledPlugins, files);
                }
                SearchPluginInternal(PathManager.Inst.PluginsPath, files);
            } catch (Exception e) {
                Log.Error(e, "Failed to search plugins.");
            }
            foreach (var file in files) {
                Assembly assembly;
                try {
                    if (IsHostOrShadowAssembly(file)) {
                        Log.Information($"Skipping host/shadow assembly {file}");
                        continue;
                    }
                    if (!LibraryLoader.IsManagedAssembly(file)) {
                        Log.Information($"Skipping {file}");
                        continue;
                    }
                    var host = SingerManager.Inst.PluginHost;
                    bool singerPlugin = host?.IsSingerPlugin(file) == true;
                    assembly = PluginLoadContext.LoadPlugin(file);
                    if (singerPlugin) host!.Register(assembly);
                    foreach (var type in assembly.GetExportedTypes()) {
                        if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                            PhonemizerFactory.Get(type);
                        }
                        if (Path.GetFileName(file) != kBuiltin
                            && typeof(BatchEdit).IsAssignableFrom(type)
                            && !type.IsInterface
                            && !type.IsAbstract
                            && type.GetConstructor(Type.EmptyTypes) != null) {
                            ExternalBatchEditTypes.Add(type);
                        }
                    }
                } catch (Exception e) {
                    Log.Warning(e, $"Failed to load {file}.");
                    continue;
                }
            }
            foreach (var type in GetType().Assembly.GetExportedTypes()) {
                if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                    if (type == typeof(DiffSinger.DiffSingerPolishPhonemizer) && PhonemizerFactory.Get(type.FullName!) != null) continue;
                    PhonemizerFactory.Get(type);
                }
            }
            try {
                Js.JsPhonemizerFactory.RegisterInstalled();
            } catch (Exception e) {
                Log.Error(e, "Failed to search JavaScript phonemizers.");
            }
            PhonemizerFactory.BuildList();
            stopWatch.Stop();
            Log.Information($"Search all plugins: {stopWatch.Elapsed}");
        }

        static void LogPhonemizerApiSurface() {
            try {
                var coreAsm = typeof(Phonemizer).Assembly;
                var toneShift = typeof(Phonemizer.PhonemeAttributes).GetField("toneShift");
                Log.Information(
                    "Phonemizer API: Core={CoreLocation} toneShift={ToneShiftType}",
                    coreAsm.Location,
                    toneShift?.FieldType.FullName ?? "(missing)");
            } catch (Exception e) {
                Log.Warning(e, "Failed to log phonemizer API surface.");
            }
        }

        static bool IsHostOrShadowAssembly(string file) {
            // Never load a second OpenUtau.Core (or other host assemblies) from Plugins or
            // leftover nested install folders — field layout must match the running host.
            string name = Path.GetFileName(file);
            return name.Equals("OpenUtau.Core.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("OpenUtauMobile.Plugin.Abstractions.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("OpenUtau.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("OpenUtau-Lunai.dll", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Loads the JavaScript phonemizers of the installed packages again, and gives the tracks
        /// using one a new instance, so edits to a script take effect without a restart.
        /// A track whose phonemizer no longer loads keeps its old instance.
        /// </summary>
        private void ReloadJsPhonemizers() {
            try {
                Js.JsPhonemizerFactory.RegisterInstalled();
            } catch (Exception e) {
                Log.Error(e, "Failed to search JavaScript phonemizers.");
            }
            PhonemizerFactory.BuildList();
            foreach (var track in Project.tracks) {
                if (track.Phonemizer is Js.JsPhonemizer && PhonemizerFactory.Get(track.Phonemizer.Id) is PhonemizerFactory factory) {
                    track.Phonemizer = factory.Create();
                }
            }
            foreach (var part in Project.parts.OfType<UVoicePart>()) {
                part.ResetOverridePhonemizers();
            }
        }

        private void SearchPluginInternal(string path, List<string> result) {
            if (Directory.EnumerateFiles(path, "plugin.txt", SearchOption.TopDirectoryOnly).Any()) {
                return;
            }
            foreach (var file in Directory.EnumerateFiles(path, "*.dll", SearchOption.TopDirectoryOnly)) {
                if (IsHostOrShadowAssembly(file)
                    || Path.GetFileName(file).Equals("OpenUtau.Plugin.Builtin.dll", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                result.Add(file);
            }
            var directories = Directory.EnumerateDirectories(path, "*", SearchOption.TopDirectoryOnly);
            foreach (var directory in directories) {
                SearchPluginInternal(directory, result);
            }
        }

        #region Command Queue

        readonly Deque<UCommandGroup> undoQueue = new Deque<UCommandGroup>();
        readonly Deque<UCommandGroup> redoQueue = new Deque<UCommandGroup>();
        UCommandGroup? undoGroup = null;
        UCommandGroup? savedPoint = null;
        UCommandGroup? autosavedPoint = null;
        bool autosavedPointValid = true;
        public bool Recovered { get; set; } = false; // Flag to not overwrite backup file

        public bool ChangesSaved {
            get {
                return !manualSaveInProgress && (Project.Saved || (Project.tracks.Count <= 1 && Project.parts.Count == 0)) &&
                    (undoQueue.Count > 0 && savedPoint == undoQueue.Last() || undoQueue.Count == 0 && savedPoint == null) &&
                    !Recovered;
            }
        }


        // Every validate path: rebuild derived data, release unused singers,
        // mark the render projections stale.
        private void ValidateAndRefresh() {
            Project.ValidateFull();
            SingerManager.Inst.ReleaseSingersNotInUse(Project);
            RenderView.Inst.InvalidateAll();
        }

        private static readonly string[] RecoverySuffixes = ["-autosave", "-backup"];

        private string GetAutosavePath() {
            if (string.IsNullOrEmpty(Project.FilePath)) {
                Directory.CreateDirectory(PathManager.Inst.BackupsPath);
                return Path.Join(PathManager.Inst.BackupsPath, "Untitled-autosave.ustx");
            }
            string dir = Path.GetDirectoryName(Project.FilePath) ?? string.Empty;
            string filename = Path.GetFileNameWithoutExtension(Project.FilePath);
            // Editing an autosave/backup itself: write back to that file rather than nesting suffixes.
            return RecoverySuffixes.Any(suffix => filename.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                ? Project.FilePath
                : Path.Join(dir, filename + "-autosave.ustx");
        }

        public static bool IsAutoSaveFile(string filePath) {
            if (string.IsNullOrEmpty(filePath)) {
                return false;
            }
            string fileName = Path.GetFileName(filePath);
            return RecoverySuffixes.Any(suffix => fileName.EndsWith(suffix + ".ustx", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Deletes the sidecar autosave for <paramref name="filePath"/>. Returns false if that path is itself the autosave.</summary>
        public bool DeleteAutoSave(string filePath) {
            autosaveCommit = AutosaveCommit.Discard;
            try {
                string backup = GetAutosavePath();
                if (filePath.Equals(backup, StringComparison.OrdinalIgnoreCase)) {
                    return false;
                }
                if (!File.Exists(backup)) {
                    return true;
                }
                Log.Information($"Deleting autosave {backup}.");
                File.Delete(backup);
                Log.Information($"Deleted autosave {backup}.");
            } catch (Exception e) {
                Log.Error(e, "Autosave could not be deleted.");
            }
            return true;
        }

        volatile int autosaveInFlight;

        // A single backup can be pending. Final rename and bookkeeping run on
        // the UI thread, in order with manual saves and project switches.
        enum AutosaveCommit { Current, SidecarOnly, Discard }
        AutosaveCommit autosaveCommit;

        // Keep a separate recovery copy when appropriate, but never allow a
        // delayed autosave to overwrite an explicit save or reopen recovery.
        public void PreservePendingSidecarOnly(UProject project) {
            if (ReferenceEquals(project, Project) && autosaveCommit == AutosaveCommit.Current) {
                autosaveCommit = AutosaveCommit.SidecarOnly;
            }
        }

        public bool? AutoSave() => AutoSave(null);

        /// <summary>The UI callback reports completion unless another save or load superseded it.</summary>
        /// <returns>True if scheduled, false if scheduling failed, null if skipped.</returns>
        public bool? AutoSave(Action<bool>? onComplete, Action<Action>? postOnUIThread = null) {
            postOnUIThread ??= PostOnUIThread;
            if (Project == null) {
                return null;
            }
            if (!Preferences.Default.AutosaveEnabled || HasOpenUndoGroup || PendingSave != null) {
                return null;
            }
            if (autosavedPointValid && undoQueue.LastOrDefault() == autosavedPoint) {
                Log.Information("Autosave skipped.");
                return null;
            }
            if (Interlocked.CompareExchange(ref autosaveInFlight, 1, 0) != 0) {
                return null;
            }
            try {
                string backup = GetAutosavePath();
                var project = Project;
                var undoPoint = undoQueue.LastOrDefault();
                var revision = Revision;
                Log.Information("Autosave {Backup}.", backup);
                string originalPath = project.FilePath;
                string tempPath = Path.Join(Path.GetDirectoryName(backup), $"{Guid.NewGuid():N}.tmp");
                // Capture the requested undo point while still on the UI thread.
                // The worker never locks or reads the live document.
                var snapshot = project.CaptureForSave(backup);
                autosaveCommit = AutosaveCommit.Current;

                void Commit(bool written) {
                    bool success = false;
                    try {
                        if (!ReferenceEquals(project, Project) || autosaveCommit == AutosaveCommit.Discard) return;
                        bool inPlace = backup == originalPath;
                        bool sidecarOnly = autosaveCommit == AutosaveCommit.SidecarOnly;
                        bool sameRevision = Revision == revision && !HasOpenUndoGroup;
                        // A stale sidecar can still help recovery, but must never
                        // replace the main file or mark subsequent edits as saved.
                        if (inPlace && (sidecarOnly || !sameRevision)) return;
                        if (sidecarOnly && originalPath != project.FilePath) return;
                        if (written) {
                            File.Move(tempPath, backup, true);
                            success = true;
                            // An older copy was replaced. Undoing to its former point
                            // must schedule another backup, even if that point was null.
                            autosavedPointValid = sameRevision;
                            if (sameRevision) autosavedPoint = undoPoint;
                            if (sidecarOnly) return;
                            if (inPlace) {
                                savedPoint = undoPoint;
                                project.Saved = true;
                            } else {
                                Preferences.Default.RecoveryPath = backup;
                                Preferences.Save();
                            }
                            Log.Information("Autosaved {Backup}.", backup);
                        }
                    } catch (Exception e) {
                        Log.Error(e, "Autosave failed.");
                    } finally {
                        try {
                            if (!success) File.Delete(tempPath);
                        } catch (Exception e) {
                            Log.Warning(e, "Failed to clean up {TempPath}.", tempPath);
                        }
                        Interlocked.Exchange(ref autosaveInFlight, 0);
                    }
                    if (autosaveCommit == AutosaveCommit.Current) onComplete?.Invoke(success);
                }

                Task.Run(() => {
                    bool written = false;
                    try {
                        using (var writer = new StreamWriter(tempPath, false, System.Text.Encoding.UTF8)) {
                            Yaml.DefaultSerializer.Serialize(writer, snapshot);
                        }
                        written = true;
                    } catch (Exception e) {
                        Log.Error(e, "Autosave failed.");
                    }
                    if (postOnUIThread != null) {
                        postOnUIThread(() => Commit(written));
                    } else {
                        Commit(written);
                    }
                });
                return true;
            } catch (Exception e) {
                Interlocked.Exchange(ref autosaveInFlight, 0);
                Log.Error(e, "Autosave failed.");
                return false;
            }
        }

        /// <summary>Draw one sample of a freehand pitch deviation stroke in the open part.</summary>
        public void DrawPitchDeviation(UVoicePart part, int x, int y, int lastX, int lastY) {
            double y0 = y, y1 = lastY;
            if (!part.ClipToPart(ref x, ref y0, ref lastX, ref y1)) return;
            y = (int)Math.Round(y0);
            lastY = (int)Math.Round(y1);
            // A rollback clears Commands. The next sample must take a fresh snapshot, as
            // must the first sample after a different edit or a switch to another part.
            if (undoGroup?.DeferValidate == true &&
                undoGroup.Commands.LastOrDefault() is SetCurveCommand.PitchStroke previous &&
                previous.Part == part) {
                ExecuteCmd(new SetCurveCommand.PitchStroke(previous, x, y, lastX, lastY));
            } else {
                ExecuteCmd(new SetCurveCommand.PitchStroke(Project, part, x, y, lastX, lastY));
            }
        }

        public void ExecuteCmd(UCommand cmd) => ExecuteCmd(cmd, null);

        internal void ExecuteCmd(UCommand cmd, MixPlanner.RenderTicket? ticket) {
            // A render can be evicted or replaced while its curves / cached
            // block snapshot are queued for delivery to the editor.
            if (ticket is { IsCurrent: false }) return;
            if (CommandSink != null) {
                CommandSink(cmd);
                return;
            }
            if (mainThread != Thread.CurrentThread) {
                if (cmd is not UNotification { IsRenderUpdate: true }) {
                    Log.Warning($"{cmd} not on main thread");
                }
                PostOnUIThread(() => ExecuteCmd(cmd, ticket));
                return;
            }
            ThreadGuard.AssertUi();
            if (cmd is UNotification) {
                if (cmd is SaveProjectNotification saveProjectNotif) {
                    string path = string.IsNullOrEmpty(saveProjectNotif.Path) ? Project.FilePath : saveProjectNotif.Path;
                    saveProjectNotif.Succeeded = Format.Ustx.TrySave(path, Project);
                    if (!saveProjectNotif.Succeeded) {
                        return; // No save notification for recent files or DAW listeners.
                    }
                    savedPoint = undoQueue.LastOrDefault();
                } else if (cmd is LoadProjectNotification notification) {
                    saveGeneration++;
                    if (Preferences.Default.DeleteAutoSaveOnClose) {
                        string previousPath = Project?.FilePath ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(previousPath)) {
                            if (!DeleteAutoSave(previousPath)) {
                                Log.Warning("Project edited is autosaved file, preserving.");
                            }
                        } else {
                            Log.Warning("Project filepath is empty, preserving autosave file.");
                        }
                    }
                    PhraseWaveformCache.Clear();
                    undoQueue.Clear();
                    redoQueue.Clear();
                    undoGroup = null;
                    savedPoint = null;
                    autosavedPoint = null;
                    autosavedPointValid = true;
                    autosaveCommit = AutosaveCommit.Discard;
                    Project = notification.project;
                    playPosTick = 0;
                    rangeStartTick = 0;
                    rangeEndTick = 0;
                    SingerManager.Inst.ReleaseSingersNotInUse(Project);
                    RenderView.Inst.ForgetAll();
                    Pipeline.DocumentSnapshotStore.Inst.ForgetAll();
                    BumpRevision();
                    DiffSingerRealCurveScheduler.CancelAll();
                } else if (cmd is PhonemizedNotification) {
                    // Phonemized output is document content (UPhoneme list);
                    // stamp a new revision for the snapshots taken from it.
                    BumpRevision();
                } else if (cmd is SetPlayPosTickNotification setPlayPosTickNotif) {
                    playPosTick = setPlayPosTickNotif.playPosTick;
                } else if (cmd is SetRangeSelectionNotification setRange) {
                    rangeStartTick = setRange.startTick;
                    rangeEndTick = setRange.endTick;
                } else if (cmd is WarningNotification warning) {
                    warnings.RemoveAll(w => w.Key == warning.Key);
                    warnings.Add(warning);
                } else if (cmd is ClearWarningsNotification clearWarnings) {
                    warnings.RemoveAll(w => clearWarnings.key == null || w.Key == clearWarnings.key);
                } else if (cmd is RealCurvesUpdatedNotification realCurvesNotif) {
                    if (realCurvesNotif.part is UVoicePart voicePart) {
                        RealCurveUpdater.Apply(Project, voicePart, realCurvesNotif.updates);
                    }
                } else if (cmd is SingersChangedNotification) {
                    SingerManager.Inst.SearchAllSingers();
                    bool refreshTracks = false;
                    foreach (var track in Project.tracks) {
                        if (track.NuSingerId != null) {
                            track.OnSingerRefreshed();
                            refreshTracks = true;
                        } else if (track.Singer is { } singer &&
                                SingerManager.Inst.PluginHost?.GetRendererIds(singer.SingerType).Length > 0) {
                            track.Singer = SingerManager.Inst.GetSinger(singer.Id) ?? USinger.CreateMissing(singer.Id);
                            track.OnSingerRefreshed();
                            refreshTracks = true;
                        }
                    }
                    if (refreshTracks) ValidateAndRefresh();
                    SingerManager.Inst.ReleaseSingersNotInUse(Project);
                } else if (cmd is PackagesChangedNotification) {
                    ReloadJsPhonemizers();
                    ValidateAndRefresh();
                } else if (cmd is ValidateProjectNotification) {
                    ValidateAndRefresh();
                } else if (cmd is SingersRefreshedNotification || cmd is OtoChangedNotification) {
                    foreach (var track in Project.tracks) {
                        track.OnSingerRefreshed();
                    }
                    ValidateAndRefresh();
                    if (cmd is OtoChangedNotification) {
                        ExecuteCmd(new PreRenderNotification());
                    }
                }
                if (cmd is WaveformReadyNotification) {
                    RenderView.Inst.InvalidateAll();
                    return;
                }
                Publish(cmd);
                if (!cmd.Silent) {
                    Log.Information($"Publish notification {cmd}");
                }
                return;
            }
            if (undoGroup == null) {
                Log.Error($"No active UndoGroup {cmd}");
                return;
            }
            if (cmd is ChangeNoteLyricCommand lyricCommand) {
                HoldPhonemesForLyrics(lyricCommand);
            }
            undoGroup.Commands.Add(cmd);
            lock (Project) {
                cmd.Execute();
            }
            if (!cmd.Silent) {
                Log.Information($"ExecuteCmd {cmd}");
            }
            Publish(cmd);
            if (!undoGroup.DeferValidate) {
                Pipeline.DocumentSnapshotStore.Inst.Invalidate(cmd.Impact);
                Project.Validate(cmd.ValidateOptions);
                ScheduleRealCurveRefresh(cmd);
            }
        }

        // Phoneme pins started for lyric changes in the open undo group, released when it ends.
        readonly List<PinPhonemesCommand> lyricPins = new List<PinPhonemesCommand>();

        /// <summary>
        /// With phoneme timing kept, a lyric change holds the phonemes of the other notes of its
        /// part where they are, in the open undo group: the phonemizer only places the phonemes of
        /// the notes whose lyrics change. Lyric changes come from many places (the lyric box, the
        /// lyrics dialogs, batch edits), so they are caught here rather than at each of them.
        /// </summary>
        void HoldPhonemesForLyrics(ChangeNoteLyricCommand command) {
            if (!Preferences.Default.KeepPhonemeTiming) {
                return;
            }
            // The phonemes of a note and the notes extending it belong to the note.
            var changed = command.ChangedNotes().Select(note => note.Extends ?? note).ToHashSet();
            if (changed.Count == 0) {
                return;
            }
            var part = command.Part;
            if (part.phonemePins is { Released: false, Owner: PinPhonemesCommand holding }) {
                // An edit already holds the phonemes, as merging notes or an earlier lyric change
                // in a batch: let the changed notes' phonemes go.
                holding.Unpin(changed);
                return;
            }
            var pin = new PinPhonemesCommand(part, part.notes.Where(note => !changed.Contains(note)));
            ExecuteCmd(pin);
            lyricPins.Add(pin);
        }

        void InvalidateGroup(IEnumerable<UCommand> commands) {
            foreach (var cmd in commands) {
                Pipeline.DocumentSnapshotStore.Inst.Invalidate(cmd.Impact);
            }
        }

        void ScheduleRealCurveRefresh(UCommand cmd) {
            if (cmd is not ExpCommand expCommand) {
                return;
            }
            var part = expCommand.Part;
            if (!Project.parts.Contains(part) ||
                part.trackNo < 0 ||
                part.trackNo >= Project.tracks.Count) {
                return;
            }
            Project.tracks[part.trackNo].RendererSettings.Renderer
                ?.ScheduleRealCurveRefresh(Project, part, cmd);
        }

        void ScheduleRealCurveRefresh(IEnumerable<UCommand> commands) {
            foreach (var cmd in commands) {
                ScheduleRealCurveRefresh(cmd);
            }
        }

        public void StartUndoGroup(string? nameKey = null, bool deferValidate = false) {
            if (undoGroup != null) {
                Log.Error("undoGroup already started");
                EndUndoGroup();
            }
            undoGroup = new UCommandGroup(nameKey, deferValidate);
            Log.Information("undoGroup started");
        }

        public void EndUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to end.");
                return;
            }
            bool deferred = undoGroup.DeferValidate;
            UPart? deferredPart = null;
            if (deferred && undoGroup.Commands.Count > 0) {
                deferredPart = undoGroup.Commands
                    .OfType<ExpCommand>()
                    .Select(c => (UPart)c.Part)
                    .FirstOrDefault();
            }
            if (undoGroup.Commands.Count > 0) {
                // The group is committed: bump the document revision. Regular
                // groups already invalidated per command before their
                // validates; deferred groups invalidate once below.
                BumpRevision();
                undoQueue.AddToBack(undoGroup);
                redoQueue.Clear();
            }
            while (undoQueue.Count > Util.Preferences.Default.UndoLimit) {
                undoQueue.RemoveFromFront();
            }
            if (undoGroup.DeferValidate) {
                // Deferred groups validated nothing per command: invalidate
                // once, right before the single validate that follows.
                InvalidateGroup(undoGroup.Commands);
                ValidateAndRefresh();
            }
            try {
                undoGroup.Merge();
                ScheduleRealCurveRefresh(undoGroup.Commands);
            } finally {
                // A command that throws while merging must not leave the group open:
                // every later edit would pile into it and fail the same way.
                undoGroup = null;
                foreach (var pin in lyricPins) {
                    pin.Release();
                }
                lyricPins.Clear();
            }
            Log.Information("undoGroup ended");
            if (deferred) {
                // Per-command Exp→NotesRefresh was suppressed while DeferValidate
                // was set; fire one refresh for the piano roll now.
                Publish(new NotesNeedRefreshNotification(deferredPart));
            }
            ExecuteCmd(new PreRenderNotification());
        }

        /// <summary>
        /// True while an undo group with <c>deferValidate: true</c> is open
        /// (batch curve edits). UI may coalesce ExpCommand refreshes.
        /// </summary>
        public bool IsDeferringValidate => undoGroup?.DeferValidate == true;

        // Undo/redo publish every command without opening an undo group. Views can
        // coalesce work until the final PreRenderNotification, without changing validation.
        public bool IsReplayingBatch { get; private set; }

        private void PublishHistory(UCommand cmd, bool isUndo, UCommandGroup group) {
            bool previous = IsReplayingBatch;
            try {
                IsReplayingBatch = group.Commands.Count > 1;
                Publish(cmd, isUndo);
            } finally {
                IsReplayingBatch = previous;
            }
        }

        public void RollBackUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to rollback.");
                return;
            }
            BumpRevision();
            InvalidateGroup(undoGroup.Commands);
            for (int i = undoGroup.Commands.Count - 1; i >= 0; i--) {
                var cmd = undoGroup.Commands[i];
                cmd.Unexecute();
                if (i == 0) {
                    ValidateAndRefresh();
                }
                Publish(cmd, true);
            }
            undoGroup.Commands.Clear();
        }

        // A shortcut must not change the curve underneath an active stroke. Rollback
        // is safe because it undoes the pending commands themselves, in reverse order.
        bool EditingPitchStroke => undoGroup?.Commands.Exists(command =>
            command is MaskedCurveCommand { Key: Format.Ustx.PITO } ||
            command is SetCurveCommand { Key: Format.Ustx.PITD }) == true;

        public void Undo() {
            if (undoQueue.Count == 0 || EditingPitchStroke) {
                return;
            }
            var group = undoQueue.RemoveFromBack();
            BumpRevision();
            InvalidateGroup(group.Commands);
            for (int i = group.Commands.Count - 1; i >= 0; i--) {
                var cmd = group.Commands[i];
                cmd.Unexecute();
                if (i == 0) {
                    ValidateAndRefresh();
                }
                PublishHistory(cmd, true, group);
            }
            redoQueue.AddToBack(group);
            ScheduleRealCurveRefresh(group.Commands);
            ExecuteCmd(new PreRenderNotification());
        }

        public void Redo() {
            if (redoQueue.Count == 0 || EditingPitchStroke) {
                return;
            }
            var group = redoQueue.RemoveFromBack();
            BumpRevision();
            InvalidateGroup(group.Commands);
            for (var i = 0; i < group.Commands.Count; i++) {
                var cmd = group.Commands[i];
                cmd.Execute();
                if (i == group.Commands.Count - 1) {
                    ValidateAndRefresh();
                }
                PublishHistory(cmd, false, group);
            }
            undoQueue.AddToBack(group);
            ScheduleRealCurveRefresh(group.Commands);
            ExecuteCmd(new PreRenderNotification());
        }

        public bool GetUndoState(out string? key) {
            key = null;
            if (undoQueue.Count > 0) {
                key = undoQueue.Last().NameKey;
                return true;
            } else {
                return false;
            }
        }
        public bool GetRedoState(out string? key) {
            key = null;
            if (redoQueue.Count > 0) {
                key = redoQueue.Last().NameKey;
                return true;
            } else {
                return false;
            }
        }

        # endregion

        # region Command Subscribers

        private readonly object lockObj = new object();
        // Subscriptions change when a view opens or closes. Playback and editing can publish
        // hundreds of notifications a second, so share an immutable snapshot between changes.
        private volatile ICmdSubscriber[] subscribers = [];

        public void AddSubscriber(ICmdSubscriber sub) {
            lock (lockObj) {
                if (!subscribers.Contains(sub)) {
                    subscribers = [.. subscribers, sub];
                }
            }
        }

        public void RemoveSubscriber(ICmdSubscriber sub) {
            lock (lockObj) {
                int index = Array.IndexOf(subscribers, sub);
                if (index >= 0) {
                    var next = new ICmdSubscriber[subscribers.Length - 1];
                    Array.Copy(subscribers, next, index);
                    Array.Copy(subscribers, index + 1, next, index, next.Length - index);
                    subscribers = next;
                }
            }
        }

        private void Publish(UCommand cmd, bool isUndo = false) {
            NoteRangeIndex.Invalidate(cmd);
            foreach (var sub in subscribers) {
                sub.OnNext(cmd, isUndo);
            }
        }

        /// <summary>
        /// Apply commands without recording undo. Still notifies subscribers.
        /// </summary>
        public void ApplyTransient(IEnumerable<UCommand> commands, ValidateOptions? validateOptions = null, bool preRender = true) {
            if (mainThread != Thread.CurrentThread) {
                PostOnUIThread(() => ApplyTransient(commands, validateOptions, preRender));
                return;
            }
            var commandList = commands.ToList();
            // These writes cannot be distinguished by the undo point.
            if (commandList.Count > 0) saveGeneration++;
            BumpRevision();
            InvalidateGroup(commandList);
            RealTimePitchGenerationService.SuppressCallbacks = true;
            try {
                foreach (var cmd in commandList) {
                    lock (Project) {
                        cmd.Execute();
                    }
                    Publish(cmd);
                }
                if (validateOptions != null) {
                    Project.Validate(validateOptions.Value);
                    if (preRender) {
                        ExecuteCmd(new PreRenderNotification());
                    }
                }
            } finally {
                RealTimePitchGenerationService.SuppressCallbacks = false;
            }
        }

        #endregion
    }
}
