using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using DynamicData.Binding;
using OpenUtau.App;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class PartsContextMenuArgs {
        public UPart? Part { get; set; }
        public bool IsVoicePart => Part is UVoicePart;
        public bool IsWavePart => Part is UWavePart;
        public bool CanCreateDoubleVocal { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartDeleteCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartRenameCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartGotoFileCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartReplaceAudioCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartRemoveVocalsCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartRemoveAccompanimentCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartTranscribeCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartMergeCommand { get; set; }
        public ReactiveCommand<UPart, RxVoid>? PartSplitCommand { get; set; }
        public IEnumerable<MenuItemViewModel> PartApplyPitchMenuItems { get; set; } = new List<MenuItemViewModel>();
        public IEnumerable<MenuItemViewModel> PartPitchTargetMenuItems { get; set; } = [];
    }

    public partial class RecentFileInfo {
        public string Name { get; }
        public string PathName { get; }
        public string Directory { get; }
        public DateTime LastWriteTime { get; }
        public string LastWriteTimeStr { get; }

        public RecentFileInfo(string path) {
            PathName = path;
            Name = Path.GetFileName(path);
            Directory = Path.GetDirectoryName(path) ?? string.Empty;
            LastWriteTimeStr = string.Empty;
            try {
                var info = new FileInfo(path);
                if (info.Exists) {
                    LastWriteTime = info.LastWriteTime;
                    LastWriteTimeStr = LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                }
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
                // A stale entry must still be selectable even if its metadata is unavailable.
            }
        }
    }

    public class WarningItem {
        public string Key { get; }
        public string Title { get; }
        public string? Detail { get; }

        public WarningItem(WarningNotification warning) {
            Key = warning.Key;
            Title = string.Format(ThemeManager.GetString(warning.TitleKey), warning.Args);
            Detail = warning.DetailKey == null
                ? null
                : string.Format(ThemeManager.GetString(warning.DetailKey), warning.Args);
        }
    }

    public partial class MainWindowViewModel : ViewModelBase, ICmdSubscriber, IDisposable {
        ProgressBarNotification? pendingProgress;
        DispatcherTimer? progressTextClearTimer;
        DispatcherTimer? progressSmoothTimer;
        double progressTarget;
        (string? path, bool changesSaved)? lastTitleState;

        internal bool CompactTitle { get; set; }
        public string Title => !ProjectSaved
            ? AppVersion
            : $"{(DocManager.Inst.ChangesSaved ? "" : "*")}{AppVersion} [{(CompactTitle ? Path.GetFileName(DocManager.Inst.Project.FilePath) : DocManager.Inst.Project.FilePath)}]";
        public double Width => Preferences.Default.MainWindowSize.Width;
        public double Height => Preferences.Default.MainWindowSize.Height;

        /// <summary>
        ///0: welcome page, 1: tracks page
        /// </summary>
        [Reactive] public partial int Page { get; set; } = 0;
        // Public for welcome-page bindings (upstream #2410).
        public ObservableCollectionExtended<RecentFileInfo> RecentFiles { get; } = new ObservableCollectionExtended<RecentFileInfo>();
        public ObservableCollectionExtended<RecentFileInfo> TemplateFiles { get; } = new ObservableCollectionExtended<RecentFileInfo>();
        [Reactive] public partial bool HasRecovery { get; set; } = false;
        [Reactive] public partial string RecoveryPath { get; set; } = String.Empty;
        [Reactive] public partial string RecoveryString { get; set; } = String.Empty;

        [Reactive] public partial PlaybackViewModel PlaybackViewModel { get; set; }
        [Reactive] public partial TracksViewModel TracksViewModel { get; set; }
        [Reactive] public partial ReactiveCommand<string, RxVoid>? OpenRecentCommand { get; private set; }
        [Reactive] public partial ReactiveCommand<string, RxVoid>? OpenTemplateCommand { get; private set; }
        public ObservableCollectionExtended<MenuItemViewModel> OpenRecentMenuItems => openRecentMenuItems;
        public ObservableCollectionExtended<MenuItemViewModel> OpenTemplatesMenuItems => openTemplatesMenuItems;
        public ObservableCollectionExtended<MenuItemViewModel> TimelineContextMenuItems { get; }
            = new ObservableCollectionExtended<MenuItemViewModel>();
        public ObservableCollectionExtended<WarningItem> Warnings { get; }
            = new ObservableCollectionExtended<WarningItem>();
        [Reactive] public partial bool HasWarnings { get; set; }

        [Reactive] public partial string ClearCacheHeader { get; set; }
        public bool ProjectSaved => !string.IsNullOrEmpty(DocManager.Inst.Project.FilePath) && DocManager.Inst.Project.Saved;
        public string AppVersion => $"NEXTUTAU v{AppReleaseVersion.Label}";
        [Reactive] public partial double Progress { get; set; }
        [Reactive] public partial string ProgressText { get; set; }
        [Reactive] public partial bool ShowPianoRoll { get; set; }
        [Reactive] public partial bool PianoRollFullscreen { get; set; }
        [Reactive] public partial double PianoRollMaxHeight { get; set; }
        [Reactive] public partial double PianoRollMinHeight { get; set; }
        public bool ShowTracksArea => !PianoRollFullscreen;
        public double TracksRowMinHeight => PianoRollFullscreen ? 0 : ViewConstants.TracksPanelMinHeight;
        public bool ShowPianoRollSplitter => ShowPianoRoll && !PianoRollFullscreen;
        [Reactive] public partial double TracksPanelHeightPx { get; set; }
        double savedTracksPanelHeightPx;
        public GridLength PianoRollSplitterRowHeight =>
            ShowPianoRoll && !PianoRollFullscreen ? new GridLength(8) : new GridLength(0);
        public ReactiveCommand<UPart, RxVoid> PartDeleteCommand { get; set; }
        public ReactiveCommand<int, RxVoid>? AddTempoChangeCmd { get; set; }
        public ReactiveCommand<int, RxVoid>? DelTempoChangeCmd { get; set; }
        public ReactiveCommand<int, RxVoid>? AddTimeSigChangeCmd { get; set; }
        public ReactiveCommand<int, RxVoid>? DelTimeSigChangeCmd { get; set; }
        [Reactive] public partial bool CanUndo { get; set; } = false;
        [Reactive] public partial bool CanRedo { get; set; } = false;
        [Reactive] public partial string UndoText { get; set; } = ThemeManager.GetString("menu.edit.undo");
        [Reactive] public partial string RedoText { get; set; } = ThemeManager.GetString("menu.edit.redo");

        private ObservableCollectionExtended<MenuItemViewModel> openRecentMenuItems
            = new ObservableCollectionExtended<MenuItemViewModel>();
        private ObservableCollectionExtended<MenuItemViewModel> openTemplatesMenuItems
            = new ObservableCollectionExtended<MenuItemViewModel>();

        // view will set this to the real AskIfSaveAndContinue implementation
        public Func<Task<bool>>? AskIfSaveAndContinue { get; set; }
        internal Func<Core.Format.ProjectVersionTooNewException, Task<bool>>? ConfirmOpenNewer { get; set; }
        internal Func<string, Task<(bool Remove, string? Replacement)>>? ResolveMissingRecent { get; set; }
        internal int OpenRequest { get; private set; }
        string? openingPath;
        bool saving;
        internal bool IsOpeningProject => openingPath != null;

        public MainWindowViewModel() {
            PlaybackViewModel = new PlaybackViewModel();
            TracksViewModel = new TracksViewModel();
            ClearCacheHeader = string.Empty;
            ProgressText = string.Empty;
            ShowPianoRoll = false;
            OpenRecentCommand = ReactiveCommand.CreateFromTask<string>(OpenRecent);
            RefreshRecentFiles();
            TemplateFiles.Clear();
            Directory.CreateDirectory(PathManager.Inst.TemplatesPath);
            TemplateFiles.AddRange(Directory.GetFiles(PathManager.Inst.TemplatesPath, "*.ustx")
                .Select(file => new RecentFileInfo(file)));

            OpenTemplateCommand = ReactiveCommand.CreateFromTask<string>(async file => {
                if (!DocManager.Inst.ChangesSaved && AskIfSaveAndContinue != null) {
                    if (!await AskIfSaveAndContinue()) return;
                }
                await OpenTemplate(file);
            });

            PartDeleteCommand = ReactiveCommand.Create<UPart>(part => {
                TracksViewModel.DeleteSelectedParts();
            });
            // Warnings raised before the window existed, e.g. by the startup singer search.
            RefreshWarnings();
            DocManager.Inst.AddSubscriber(this);

            this.WhenAnyValue(vm => vm.ShowPianoRoll)
                .Subscribe(x => {
                    PianoRollMaxHeight = x ? double.PositiveInfinity : 0.01;
                    PianoRollMinHeight = x ? ViewConstants.PianoRollMinHeight : 0.01;
                    if (!x && PianoRollFullscreen) {
                        PianoRollFullscreen = false;
                    }
                    this.RaisePropertyChanged(nameof(ShowPianoRollSplitter));
                    this.RaisePropertyChanged(nameof(PianoRollSplitterRowHeight));
                });
            this.WhenAnyValue(vm => vm.PianoRollFullscreen)
                .Subscribe(fullscreen => {
                    if (fullscreen) {
                        savedTracksPanelHeightPx = TracksPanelHeightPx;
                        TracksPanelHeightPx = 0;
                    } else {
                        TracksPanelHeightPx = savedTracksPanelHeightPx;
                    }
                    this.RaisePropertyChanged(nameof(ShowTracksArea));
                    this.RaisePropertyChanged(nameof(ShowPianoRollSplitter));
                    this.RaisePropertyChanged(nameof(PianoRollSplitterRowHeight));
                    this.RaisePropertyChanged(nameof(TracksRowMinHeight));
                });
        }

        public void Dispose() {
            pendingProgress = null;
            progressSmoothTimer?.Stop();
            progressTextClearTimer?.Stop();
            OpenRequest++;
            openingPath = null;
            ConfirmOpenNewer = null;
            ResolveMissingRecent = null;
            AskIfSaveAndContinue = null;
            DocManager.Inst.RemoveSubscriber(this);
            DocManager.Inst.RemoveSubscriber(PlaybackViewModel);
            TracksViewModel.Dispose();
        }

        public void ClampWorkspaceRowHeights(double workspaceHeight) {
            if (PianoRollFullscreen || !ShowPianoRoll) {
                return;
            }
            const double fixedRows = 8 + 24;
            double available = workspaceHeight - fixedRows;
            if (available <= 0) {
                return;
            }
            double tracksMin = TracksRowMinHeight;
            double pianoMin = PianoRollMinHeight;
            double maxTracks = Math.Max(tracksMin, available - pianoMin);
            double clamped = Math.Clamp(TracksPanelHeightPx, tracksMin, maxTracks);
            if (Math.Abs(clamped - TracksPanelHeightPx) > 0.5) {
                TracksPanelHeightPx = clamped;
            }
        }

        public void Undo() {
            DocManager.Inst.Undo();
        }
        public void Redo() {
            DocManager.Inst.Redo();
        }
        private void SetUndoState() {
            CanUndo = DocManager.Inst.GetUndoState(out string? undoNameKey);
            if (!string.IsNullOrWhiteSpace(undoNameKey)) {
                UndoText = $"{ThemeManager.GetString("menu.edit.undo")}: {ThemeManager.GetString(undoNameKey)}";
            } else {
                UndoText = ThemeManager.GetString("menu.edit.undo");
            }
            CanRedo = DocManager.Inst.GetRedoState(out string? redoNameKey);
            if (!string.IsNullOrWhiteSpace(redoNameKey)) {
                RedoText = $"{ThemeManager.GetString("menu.edit.redo")}:  {ThemeManager.GetString(redoNameKey)}";
            } else {
                RedoText = ThemeManager.GetString("menu.edit.redo");
            }
        }

        // Only pre-read native documents. Recovery wins over an argument, and
        // other importers may need a visible owner or access to editor state.
        internal static Task<Func<UProject>?>? PrepareStartupProject(string[] args, string? recovery) {
            if (args.Length != 2 || !string.IsNullOrWhiteSpace(recovery)
                    || !args[1].EndsWith(".ustx", StringComparison.OrdinalIgnoreCase)) return null;
            string path = args[1];
            return Task.Run<Func<UProject>?>(() =>
                File.Exists(path) && Core.Format.Formats.DetectProjectFormat(path) == Core.Format.ProjectFormats.Ustx
                    ? Core.Format.Ustx.PrepareLoad(path) : null);
        }

        public void InitProject(MainWindow window) => InitProject(window, null);

        internal void InitProject(MainWindow window, Task<Func<UProject>?>? pending) {
            var recPath = Preferences.Default.RecoveryPath;
            if (!string.IsNullOrWhiteSpace(recPath) && File.Exists(recPath)) {
                /*
                var result = await MessageBox.Show(
                    window,
                    $"{ThemeManager.GetString("dialogs.recovery")}\n{recPath}",
                    ThemeManager.GetString("dialogs.recovery.caption"),
                    MessageBox.MessageBoxButtons.YesNo);
                if (result == MessageBox.MessageBoxResult.Yes) {
                    DocManager.Inst.ExecuteCmd(new LoadingNotification(typeof(MainWindow), true, "project"));
                    try {
                        Core.Format.Formats.RecoveryProject(new string[] { recPath });
                        Page = 1;
                        DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
                        DocManager.Inst.Recovered = true;
                        this.RaisePropertyChanged(nameof(Title));
                    } finally {
                        DocManager.Inst.ExecuteCmd(new LoadingNotification(typeof(MainWindow), false, "project"));
                    }
                    return;
                }
                */
                RecoveryPath = recPath;
                RecoveryString = ThemeManager.GetString("dialogs.recovery") + "\n" + recPath;
                HasRecovery = true;
                return;
            }
          
            var args = Environment.GetCommandLineArgs();
            if (args.Length == 2) {
                try {
                    // This job has no dispatcher dependencies. Join before accepting edits,
                    // keeping all singer resolution, validation and notifications on the UI thread.
                    var complete = pending?.GetAwaiter().GetResult();
                    if (complete != null) {
                        DocManager.Inst.ExecuteCmd(new LoadProjectNotification(complete()));
                    } else if (File.Exists(args[1])) {
                        Core.Format.Formats.LoadProject(new string[] { args[1] });
                    } else {
                        return;
                    }
                    Page = 1;
                    DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException($"Failed to open file {args[1]}", $"<translate:errors.failed.openfile>: {args[1]}", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
                return;
            }
        }

        public async Task<bool> NewProject() {
            if (saving) return false;
            var defaultTemplate = Path.Combine(PathManager.Inst.TemplatesPath, "default.ustx");
            if (File.Exists(defaultTemplate)) {
                try {
                    if (!await OpenProject(new[] { defaultTemplate })) return false;
                    DocManager.Inst.Project.Saved = false;
                    DocManager.Inst.Project.FilePath = string.Empty;
                    this.RaisePropertyChanged(nameof(Title));
                    return true;
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to load default template", "<translate:errors.failed.load>: default template", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            }
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
            DocManager.Inst.Recovered = false;
            return true;
        }

        public async Task<bool> OpenProject(string[] files, Core.Format.ProjectImportOptions? importOptions = null,
                bool forceOpenNewer = false, string? recentFile = null) {
            var doc = DocManager.Inst;
            if (files == null || files.Length == 0 || doc.HasOpenUndoGroup || saving) return false;
            int request = ++OpenRequest;
            openingPath = files[0];
            string originalPath = doc.Project.FilePath;
            bool Current() => request == OpenRequest && !doc.HasOpenUndoGroup && originalPath == doc.Project.FilePath;
            doc.ExecuteCmd(new LoadingNotification(typeof(MainWindow), true, "project"));
            try {
                if (files.Any(DocManager.IsAutoSaveFile)) {
                    var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
                    if (lifetime?.MainWindow != null) {
                        await MessageBox.Show(
                            lifetime.MainWindow,
                            ThemeManager.GetString("dialogs.autosave.warning.message"),
                            ThemeManager.GetString("dialogs.autosave.warning.caption"),
                            MessageBox.MessageBoxButtons.Ok);
                        if (!Current()) return false;
                    }
                }

                UProject? project;
                while (true) {
                    try {
                        // Only parse an independent native document off-thread. Singer
                        // lookup, upgrades, validation and publication stay on the UI.
                        Func<UProject>? finish = null;
                        string path = files[0];
                        if (files.Length == 1 && path.EndsWith(".ustx", StringComparison.OrdinalIgnoreCase)) {
                            finish = await Task.Run(() =>
                                Core.Format.Formats.DetectProjectFormat(path) == Core.Format.ProjectFormats.Ustx
                                    ? Core.Format.Ustx.PrepareLoad(path, forceOpenNewer) : null);
                            if (!Current()) return false;
                        }
                        project = finish != null ? finish() : Core.Format.Formats.ReadProject(files, importOptions, forceOpenNewer);
                        break;
                    } catch (Core.Format.ProjectVersionTooNewException e) when (!forceOpenNewer && ConfirmOpenNewer != null) {
                        if (!Current() || !await ConfirmOpenNewer(e) || !Current()) return false;
                        forceOpenNewer = true;
                    } catch (Exception) when (!Current()) {
                        return false;
                    }
                }

                if (project == null || !Current()) return false;
                if (recentFile != null) {
                    if (!File.Exists(files[0])) throw new FileNotFoundException(null, files[0]);
                    // The load notification inserts the new path. Free the old slot only
                    // after a successful read, before the 16-entry limit is applied.
                    if (recentFile != files[0] && Preferences.CanRememberRecentFile(project.FilePath)) {
                        Preferences.Default.RecentFiles.RemoveAll(f => f == recentFile);
                    }
                }
                doc.ExecuteCmd(new LoadProjectNotification(project));
                doc.Recovered = false;
                doc.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
                this.RaisePropertyChanged(nameof(Title));
                return true;
            } finally {
                if (request == OpenRequest) openingPath = null;
                doc.ExecuteCmd(new LoadingNotification(typeof(MainWindow), false, "project"));
            }
        }

        public async Task OpenRecent(string file) {
            if (string.IsNullOrWhiteSpace(file)) return;
            var doc = DocManager.Inst;
            string path = file;
            bool saveConfirmed = false;
            bool relocating = false;
            try {
                while (true) {
                    // Probing a disconnected share can take time. A later open or edit wins.
                    int request = ++OpenRequest;
                    openingPath = null;
                    bool available = await Task.Run(() => File.Exists(path));
                    if (request != OpenRequest) return;
                    if (available) {
                        if (!saveConfirmed && !doc.ChangesSaved && AskIfSaveAndContinue != null
                                && !await AskIfSaveAndContinue()) return;
                        saveConfirmed = true;
                        try {
                            if (await OpenProject([path], recentFile: file)) {
                                Page = 1;
                                if (relocating) RefreshRecentFiles();
                            }
                            return;
                        } catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && !File.Exists(path)) {
                            // The project itself disappeared during the prompt or read.
                            // Missing dependencies of an existing project are different errors.
                        }
                    }

                    // A failed replacement isn't the recent entry. Never offer to remove it.
                    if (relocating || ResolveMissingRecent == null) {
                        doc.ExecuteCmd(new ToastNotification("MainWindow", $"Project unavailable: {path}",
                            "dialogs.recent.retry") { title = path });
                        return;
                    }
                    request = OpenRequest;
                    var choice = await ResolveMissingRecent(path);
                    if (request != OpenRequest) return;
                    if (choice.Remove) {
                        Preferences.Default.RecentFiles.RemoveAll(f => f == file);
                        Preferences.Save();
                        RefreshRecentFiles();
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(choice.Replacement)) return;
                    path = choice.Replacement;
                    relocating = true;
                }
            } catch (Exception e) {
                var customEx = new MessageCustomizableException($"Failed to open {path}",
                    "<translate:errors.failed.openfile>: {0}", e, replaces: [path]);
                doc.ExecuteCmd(new ErrorMessageNotification(customEx));
            }
        }

        public async Task OpenTemplate(string file) {
            try {
                if (!await OpenProject(new[] { file })) return;
                Page = 1;
                DocManager.Inst.Project.Saved = false;
                DocManager.Inst.Project.FilePath = string.Empty;
                this.RaisePropertyChanged(nameof(Title));
            } catch (Exception e) {
                var customEx = new MessageCustomizableException("Failed to open template", "<translate:errors.failed.openfile>: project template", e);
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
            }
        }

        public bool SaveProject(string file = "") {
            if (file == null) {
                return false;
            }
            var save = new SaveProjectNotification(file);
            DocManager.Inst.ExecuteCmd(save);
            this.RaisePropertyChanged(nameof(Title));
            return save.Succeeded;
        }

        public void ImportTracks(UProject[] loadedProjects, bool importTempo){
            if (loadedProjects == null || loadedProjects.Length < 1) {
                return;
            }
            Core.Format.Formats.ImportTracks(DocManager.Inst.Project, loadedProjects, importTempo);
        }

        public void ImportTracks(string[] files, bool importTempo) {
            if (files == null) {
                return;
            }
            Core.Format.Formats.ImportTracks(DocManager.Inst.Project, files, importTempo);
        }

        public void ImportAudio(string file) {
            if (file == null) {
                return;
            }
            var project = DocManager.Inst.Project;
            UWavePart part = new UWavePart() {
                FilePath = file,
            };
            part.Load(project);
            if (part == null) {
                return;
            }
            int trackNo = project.tracks.Count;
            part.trackNo = trackNo;
            DocManager.Inst.StartUndoGroup("command.import.audio");
            DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, new UTrack(project) { TrackNo = trackNo }));
            DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
            DocManager.Inst.EndUndoGroup();
        }

        public void ImportMidi(string file) {
            if (file == null) {
                return;
            }
            var project = DocManager.Inst.Project;
            var parts = Core.Format.MidiWriter.Load(file, project);
            DocManager.Inst.StartUndoGroup("command.import.track");
            foreach (var part in parts) {
                var track = new UTrack(project);
                track.TrackNo = project.tracks.Count;
                part.trackNo = track.TrackNo;
                if(part.name != "New Part"){
                    track.TrackName = part.name;
                }
                part.AfterLoad(project, track);
                DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, track));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
            }
            DocManager.Inst.EndUndoGroup();
        }

        static IEnumerable<string> RecentPaths => Preferences.Default.RecentFiles.Where(f => !string.IsNullOrWhiteSpace(f));

        void RefreshRecentFiles() {
            RecentFiles.Clear();
            RecentFiles.AddRange(RecentPaths.Select(file => new RecentFileInfo(file))
                .OrderByDescending(f => f.LastWriteTime));
            RefreshOpenRecent();
        }

        public void RefreshOpenRecent() {
            openRecentMenuItems.Clear();
            openRecentMenuItems.AddRange(RecentPaths.Select(file => new MenuItemViewModel() {
                Header = file,
                Command = OpenRecentCommand,
                CommandParameter = file,
            }));
        }

        public void RefreshTemplates() {
            Directory.CreateDirectory(PathManager.Inst.TemplatesPath);
            var templates = Directory.GetFiles(PathManager.Inst.TemplatesPath, "*.ustx");
            openTemplatesMenuItems.Clear();
            openTemplatesMenuItems.AddRange(templates.Select(file => new MenuItemViewModel() {
                Header = Path.GetRelativePath(PathManager.Inst.TemplatesPath, file),
                Command = OpenTemplateCommand,
                CommandParameter = file,
            }));
        }

        public void RefreshCacheSize() {
            string header = ThemeManager.GetString("menu.tools.clearcache") ?? "";
            ClearCacheHeader = header;
            Task.Run(async () => {
                var cacheSize = PathManager.Inst.GetCacheSize();
                await Dispatcher.UIThread.InvokeAsync(() => {
                    ClearCacheHeader = $"{header} ({cacheSize})";
                });
            });
        }

        public void RefreshTimelineContextMenu(int tick) {
            TimelineContextMenuItems.Clear();
            var project = TracksViewModel.Project;
            var timeAxis = project.timeAxis;
            timeAxis.TickPosToBarBeat(tick, out int bar, out int beat, out int _);
            var timeSig = timeAxis.TimeSignatureAtBar(bar);
            if (bar == 0) {
                // Do nothing
            } else if (timeSig.barPosition != bar) {
                TimelineContextMenuItems.Add(new MenuItemViewModel {
                    Header = ThemeManager.GetString("context.timeline.addtimesig"),
                    Command = AddTimeSigChangeCmd,
                    CommandParameter = bar,
                });
            } else {
                TimelineContextMenuItems.Add(new MenuItemViewModel {
                    Header = ThemeManager.GetString("context.timeline.deltimesig"),
                    Command = DelTimeSigChangeCmd,
                    CommandParameter = bar,
                });
            }
            var tempo = project.tempos.LastOrDefault(t => t.position < tick);
            if (tempo != null && tempo.position > 0 && (tick - tempo.position) * TracksViewModel.TickWidth < 40) {
                string template = ThemeManager.GetString("context.timeline.deltempo");
                TimelineContextMenuItems.Add(new MenuItemViewModel {
                    Header = string.Format(template, tempo.position),
                    Command = DelTempoChangeCmd,
                    CommandParameter = tempo.position,
                });
            }
            TracksViewModel.TickToLineTick(tick, out int left, out int right);
            if (tempo == null || tempo.position != left) {
                string template = ThemeManager.GetString("context.timeline.addtempo");
                TimelineContextMenuItems.Add(new MenuItemViewModel {
                    Header = string.Format(template, left),
                    Command = AddTempoChangeCmd,
                    CommandParameter = left,
                });
            }
        }

        /// <summary>
        /// Remap a tick position from the old time axis to the new time axis without changing its absolute position (in ms).
        /// Note that this can only be used on positions, not durations.
        /// </summary>
        private int RemapTickPos(int tickPos, TimeAxis oldTimeAxis, TimeAxis newTimeAxis){
            double msPos = oldTimeAxis.TickPosToMsPos(tickPos);
            return newTimeAxis.MsPosToTickPos(msPos);
        }

        /// <summary>
        /// Remap the starting and ending positions of all the notes and parts in the whole project 
        /// from the old time axis to the new time axis, without changing their absolute positions in ms.
        /// </summary>
        public void RemapTimeAxis(TimeAxis oldTimeAxis, TimeAxis newTimeAxis){
            var project = DocManager.Inst.Project;
            foreach(var part in project.parts){
                var partOldStartTick = part.position;
                var partNewStartTick = RemapTickPos(part.position, oldTimeAxis, newTimeAxis);
                if(partNewStartTick != partOldStartTick){
                    DocManager.Inst.ExecuteCmd(new MovePartCommand(
                        project, part, partNewStartTick, part.trackNo));
                }
                if(part is UVoicePart voicePart){
                    var partOldDuration = voicePart.Duration;
                    var partNewDuration = RemapTickPos(partOldStartTick + voicePart.duration, oldTimeAxis, newTimeAxis) - partNewStartTick;
                    if(partNewDuration != partOldDuration) {
                        DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(
                            project, voicePart, partNewDuration - partOldDuration, false));
                    }
                    var noteCommands = new List<UCommand>();
                    foreach(var note in voicePart.notes){
                        var noteOldStartTick = note.position + partOldStartTick;
                        var noteOldEndTick = note.End + partOldStartTick;
                        var noteOldDuration = note.duration;
                        var noteNewStartTick = RemapTickPos(noteOldStartTick, oldTimeAxis, newTimeAxis);
                        var noteNewEndTick = RemapTickPos(noteOldEndTick, oldTimeAxis, newTimeAxis);
                        var deltaPosTickInPart = (noteNewStartTick - partNewStartTick) - (noteOldStartTick - partOldStartTick);
                        if(deltaPosTickInPart != 0){
                            noteCommands.Add(new MoveNoteCommand(voicePart, note, deltaPosTickInPart, 0));
                        }
                        var noteNewDuration = noteNewEndTick - noteNewStartTick;
                        var deltaDur = noteNewDuration - noteOldDuration;
                        if(deltaDur != 0){
                            noteCommands.Add(new ResizeNoteCommand(voicePart, note, deltaDur));
                        }
                        //TODO: expression curve remapping, phoneme timing remapping
                    }
                    foreach(var command in noteCommands){
                        DocManager.Inst.ExecuteCmd(command);
                    }
                }
            }
        }

        #region ICmdSubscriber

        public void OnNext(UCommand cmd, bool isUndo) {
            // A late read must not replace a document the user has since edited,
            // saved, undone or replaced. Background phonemization is not an edit.
            bool saveStarted = false;
            if (cmd is LoadingNotification { loadObject: "save" } savingProject && savingProject.window == typeof(DocManager)) {
                saving = savingProject.startLoading;
                saveStarted = saving;
            }
            if (cmd is not UNotification || cmd is LoadProjectNotification || saveStarted ||
                    (cmd is SaveProjectNotification && string.Equals(openingPath, DocManager.Inst.Project.FilePath,
                        StringComparison.OrdinalIgnoreCase))) {
                OpenRequest++;
                openingPath = null;
            }
            if (cmd is ProgressBarNotification progress) {
                if (pendingProgress == null) {
                    Dispatcher.UIThread.Post(() => {
                        var latest = pendingProgress;
                        pendingProgress = null;
                        if (latest != null) ApplyProgressNotification(latest);
                    }, DispatcherPriority.Background);
                }
                pendingProgress = progress;
            }
            if (cmd is UNotification { IsRenderUpdate: true }) return;
            if (cmd is WarningNotification || cmd is ClearWarningsNotification) {
                RefreshWarnings();
            } else if (cmd is PackagesChangedNotification) {
                App.ReloadPackages();
            } else if (cmd is LoadProjectNotification loadProject) {
                Preferences.AddRecentFileIfEnabled(loadProject.project.FilePath);
            } else if (cmd is SaveProjectNotification saveProject) {
                Preferences.AddRecentFileIfEnabled(saveProject.Path);
            } else if (cmd is PackagesChangedNotification) {
                App.ReloadPackages();
            }
            // Clock ticks do not change undo history. Still observe save completion
            // between ticks, including background autosaves that change the title.
            var titleState = (ProjectSaved ? DocManager.Inst.Project.FilePath : null, DocManager.Inst.ChangesSaved);
            if (cmd is SetPlayPosTickNotification) {
                if (lastTitleState == titleState) return;
            } else {
                SetUndoState();
            }
            lastTitleState = titleState;
            this.RaisePropertyChanged(nameof(Title));
        }

        public void ClearWarnings(string? key = null) {
            DocManager.Inst.ExecuteCmd(new ClearWarningsNotification(key));
        }

        private void RefreshWarnings() {
            Warnings.Clear();
            Warnings.AddRange(DocManager.Inst.Warnings.Select(w => new WarningItem(w)));
            HasWarnings = Warnings.Count > 0;
        }

        #endregion

        void ApplyProgressNotification(ProgressBarNotification progressBarNotification) {
            ProgressText = ThemeManager.ExpandTranslateTags(progressBarNotification.Info);
            progressTextClearTimer?.Stop();
            progressTextClearTimer = null;
            if (progressBarNotification.AutoClearSeconds > 0) {
                progressTextClearTimer = new DispatcherTimer {
                    Interval = TimeSpan.FromSeconds(progressBarNotification.AutoClearSeconds),
                };
                progressTextClearTimer.Tick += (_, _) => {
                    ProgressText = string.Empty;
                    progressTextClearTimer?.Stop();
                    progressTextClearTimer = null;
                };
                progressTextClearTimer.Start();
            }
            if (progressBarNotification.Progress <= 0 && string.IsNullOrEmpty(progressBarNotification.Info)) {
                progressTarget = 0;
                Progress = 0;
                progressSmoothTimer?.Stop();
                return;
            }
            AnimateProgressTo(progressBarNotification.Progress);
        }

        void AnimateProgressTo(double target) {
            progressTarget = Math.Clamp(target, 0, 100);
            if (Progress <= 0.01 && progressTarget > 0) {
                Progress = Math.Max(1.0, progressTarget * 0.04);
            }
            if (progressSmoothTimer == null) {
                progressSmoothTimer = new DispatcherTimer {
                    Interval = TimeSpan.FromMilliseconds(16),
                };
                progressSmoothTimer.Tick += (_, _) => {
                    double delta = progressTarget - Progress;
                    if (Math.Abs(delta) < 0.4) {
                        Progress = progressTarget;
                        progressSmoothTimer?.Stop();
                        return;
                    }
                    Progress += delta * 0.22;
                };
            }
            if (!progressSmoothTimer.IsEnabled) {
                progressSmoothTimer.Start();
            }
        }
    }
}
