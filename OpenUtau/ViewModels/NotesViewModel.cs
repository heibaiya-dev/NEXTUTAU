using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DynamicData;
using DynamicData.Binding;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.ViewModels;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;
using ReactiveUI.SourceGenerators;
using Serilog;
using SharpCompress;

namespace OpenUtau.App.ViewModels {
    public partial class NotesRefreshEvent { }
    public partial class DiffSingerPhonemePanelAutoApplyEvent { }
    public partial class NotesSelectionEvent {
        public readonly NoteSelectionViewModel source;
        public readonly UNote[] selectedNotes;
        public readonly UNote[] tempSelectedNotes;
        public NotesSelectionEvent(NoteSelectionViewModel selection) {
            source = selection;
            selectedNotes = selection.ToArray();
            tempSelectedNotes = selection.TempSelectedNotes.ToArray();
        }
    }
    public partial class NotesViewModel : ViewModelBase, ICmdSubscriber, IDisposable {
        readonly CompositeDisposable subscriptions = new();
        internal bool IsEditorVisible { get; private set; } = true;
        internal event Action? AnimationRequested;
        internal object? Editor { get; set; }
        [Reactive] public partial Rect Bounds { get; set; }
        /// <summary>
        /// The ticks the piano roll can scroll over: the whole track of the open part, from the project
        /// start to the end of its last voice part. Ticks in the piano roll stay relative to the open part.
        /// </summary>
        public int TickCount => Part == null ? 480 * 4 : TrackEnd;
        int TrackEnd => OtherPartsOnTrack.Select(part => part.End).Append(Part!.End).Max();
        /// <summary>The voice parts on the open part's track other than the open part.</summary>
        public IEnumerable<UVoicePart> OtherPartsOnTrack => Part == null
            ? Enumerable.Empty<UVoicePart>()
            : Project.parts.OfType<UVoicePart>().Where(part => part != Part && part.trackNo == Part.trackNo);
        public int TrackCount => ViewConstants.MaxTone;
        [Reactive] public partial double TickWidth { get; set; }
        public double TrackHeightMin => ViewConstants.NoteHeightMin;
        public double TrackHeightMax => ViewConstants.NoteHeightMax;
        [Reactive] public partial double TrackHeight { get; set; }
        [Reactive] public partial int TickOrigin { get; set; }
        [Reactive] public partial double TickOffset { get; set; }
        [Reactive] public partial double TrackOffset { get; set; }
        [Reactive] public partial int SnapDiv { get; set; }
        [Reactive] public partial int Key { get; set; }
        [Reactive] public partial bool KeyIsMajor { get; set; }
        [Reactive] public partial bool ShowKeyScale { get; set; }
        public ObservableCollectionExtended<int> SnapTicks { get; } = new ObservableCollectionExtended<int>();
        [Reactive] public partial double PlayPosX { get; set; }
        [Reactive] public partial double PlayPosHighlightX { get; set; }
        [Reactive] public partial double PlayPosHighlightWidth { get; set; }
        [Reactive] public partial bool PlayPosWaitingRendering { get; set; }
        [Reactive] public partial int PlayPosTick { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteHighlight { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteBounce { get; set; }
        [Reactive] public partial bool UseModernPlayhead { get; set; }
        public bool HasRangeSelection => DocManager.Inst.rangeEndTick > DocManager.Inst.rangeStartTick;
        public bool ShowPlaybackBarHighlight => !PlaybackManager.Inst.PlayingMaster || HasRangeSelection;
        public bool ShowClassicPlayPosMarker => !UseModernPlayhead;
        public bool ShowModernPlayPosMarker => UseModernPlayhead;
        public bool ShowWidePlayPosBar =>
            ShowPlaybackBarHighlight && (HasRangeSelection || !UseModernPlayhead);
        public bool ShowThinPlayPosLine {
            get {
                if (UseModernPlayhead) {
                    return true;
                }
                return PlaybackManager.Inst.PlayingMaster;
            }
        }

        (bool playing, bool range, bool modern)? lastHighlightState;

        public void RefreshPlaybackHighlightVisibility() {
            if (!IsEditorVisible) return;
            var state = (PlaybackManager.Inst.PlayingMaster, HasRangeSelection, UseModernPlayhead);
            if (lastHighlightState == state) return;
            lastHighlightState = state;
            this.RaisePropertyChanged(nameof(ShowPlaybackBarHighlight));
            this.RaisePropertyChanged(nameof(ShowClassicPlayPosMarker));
            this.RaisePropertyChanged(nameof(ShowModernPlayPosMarker));
            this.RaisePropertyChanged(nameof(ShowWidePlayPosBar));
            this.RaisePropertyChanged(nameof(ShowThinPlayPosLine));
        }
        [Reactive] public partial bool ShowTips { get; set; }
        [Reactive] public partial bool PlayTone { get; set; }
        [Reactive] public partial bool KeepPhonemeTiming { get; set; }
        [Reactive] public partial bool LivePitchNormal { get; set; }
        [Reactive] public partial bool LivePitchSuperFast { get; set; }
        bool livePitchSyncing;
        [Reactive] public partial bool SupportsClassicLivePitch { get; private set; }
        bool classicLivePitchEnabled;
        public bool ClassicLivePitchEnabled {
            get => classicLivePitchEnabled;
            set {
                if (!SupportsClassicLivePitch || Part is not { } part || ClassicLivePitch.IsEnabled(part) == value) {
                    return;
                }
                ChangeLivePitch(part, ClassicLivePitch.SetEnabled(part, value));
            }
        }

        internal void ChangeLivePitch(UVoicePart part, UCommand command) {
            var doc = DocManager.Inst;
            if (doc.HasOpenUndoGroup || Part != part || !doc.Project.parts.Contains(part) || !SupportsClassicLivePitch) {
                this.RaisePropertyChanged(nameof(ClassicLivePitchEnabled));
                return;
            }
            doc.StartUndoGroup("command.pitch.edit");
            try {
                doc.ExecuteCmd(command);
            } catch {
                doc.RollBackUndoGroup();
                throw;
            } finally {
                doc.EndUndoGroup();
            }
        }
        [Reactive] public partial bool ShowVibrato { get; set; }
        [Reactive] public partial bool ShowPitch { get; set; }
        [Reactive] public partial bool ShowFinalPitch { get; set; }
        [Reactive] public partial bool ShowWaveform { get; set; }
        [Reactive] public partial bool ShowPitchFollowPath { get; set; }
        [Reactive] public partial bool ShowPhoneme { get; set; }
        [Reactive] public partial bool ShowNoteParams { get; set; }
        [Reactive] public partial double NotePropertiesPanelWidth { get; set; }
        [Reactive] public partial bool ShowExpressions { get; set; }
        [Reactive] public partial bool ShowRealCurves { get; set; }
        [Reactive] public partial bool IsSnapOn { get; set; }
        [Reactive] public partial string SnapDivText { get; set; }
        [Reactive] public partial string KeyText { get; set; }
        [Reactive] public partial Rect ExpBounds { get; set; }
        [Reactive] public partial string PrimaryKey { get; set; }
        [Reactive] public partial bool PrimaryKeyNotSupported { get; set; }
        [Reactive] public partial bool ShowCurveToolbar { get; set; }
        [Reactive] public partial string SecondaryKey { get; set; }
        [Reactive] public partial double ExpTrackHeight { get; set; }
        [Reactive] public partial double ExpShadowOpacity { get; set; }
        [Reactive] public partial double ExpHeightMin { get; set; }
        [Reactive] public partial double ExpHeightMax { get; set; }
        [Reactive] public partial double PhonemePanelHeight { get; set; }
        [Reactive] public partial double PhonemePanelHeightMin { get; set; }
        [Reactive] public partial double PhonemePanelHeightMax { get; set; }
        public bool PhonemePanelResizeEnabled => PhonemePanelDetached;
        public bool PhonemePanelDetached => !trackingShort && ShowPhoneme && Preferences.Default.DiffSingerPhonemePanelMode;
        public bool ShowEmbeddedPhoneme => !trackingShort && ShowPhoneme && !Preferences.Default.DiffSingerPhonemePanelMode;
        public double PhonemeEmbeddedHeight => ViewConstants.PhonemeEmbeddedHeight;
        public double WaveformBottomMargin => ShowEmbeddedPhoneme ? ViewConstants.PhonemeEmbeddedHeight + 4 : 4;
        public double SearchBarBottomMargin => ShowEmbeddedPhoneme ? 70 + ViewConstants.PhonemeEmbeddedHeight : 70;
        public Thickness WaveformBottomMarginThickness => new Thickness(0, 0, 0, WaveformBottomMargin);
        public Thickness SearchBarBottomMarginThickness => new Thickness(12, 12, 12, SearchBarBottomMargin);
        // Tag strip (20px) only in DiffSinger panel mode when lang prefix is shown for the open track.
        public double PhonemePanelTagStripHeight {
            get {
                if (!Preferences.Default.DiffSingerPhonemePanelMode || Part == null) {
                    return 0;
                }
                var track = Part.trackNo >= 0 && Part.trackNo < Project.tracks.Count ? Project.tracks[Part.trackNo] : null;
                if (PhonemeUIRender.ShouldHideLangPrefixForDisplay(track)) {
                    return 0;
                }
                return ViewConstants.PhonemeTagStripHeight;
            }
        }
        public GridLength PhonemeGapGridLength => new GridLength(PhonemePanelDetached ? ViewConstants.PhonemePanelResizeHandleHeight : 0);
        public double PhonemePanelOuterHeight => Math.Min(PhonemePanelHeight + PhonemePanelTagStripHeight, phonemeHeightLimit);
        public GridLength PhonemePanelOuterGridLength => PhonemePanelDetached
            ? new GridLength(PhonemePanelOuterHeight)
            : new GridLength(0);
        public double PhonemePanelOuterMinHeight => PhonemePanelDetached
            ? PhonemePanelHeightMin + PhonemePanelTagStripHeight
            : 0;
        public bool ExpPanelVisible => ShowExpressions && !trackingShort && !compactHeight;
        public GridLength ExpGapGridLength => ExpPanelVisible ? new GridLength(8) : new GridLength(0);
        public GridLength ExpPanelGridLength => ExpPanelVisible ? new GridLength(ViewConstants.ExpPanelHeightDefault) : new GridLength(0);
        public GridLength PhonemePanelHeightGridLength => new GridLength(PhonemePanelHeight + PhonemePanelTagStripHeight);
        public GridLength NotePropsGapGridLength => !NotePropsHidden ? new GridLength(8) : new GridLength(0);
        public GridLength NotePropsColumnWidth => !NotePropsHidden
            ? new GridLength(NotePropsPanelMetrics.ClampWidth(NotePropertiesPanelWidth))
            : new GridLength(0);
        public bool NotePropsHidden => !ShowNoteParams || trackingNarrow || compactWidth;

        double editorHeight = double.PositiveInfinity;
        double phonemeHeightLimit = double.PositiveInfinity;
        bool compactWidth, compactHeight;

        // Use the actual editor size, not the last window size: the same roll can move between hosts.
        internal void SetEditorSize(Size size) {
            if (size.Width <= 0 || size.Height <= 0) return;
            bool narrow = size.Width < NotePropsPanelMetrics.MinWidth + 256;
            if (compactWidth != narrow) {
                compactWidth = narrow;
                this.RaisePropertyChanged(nameof(NotePropsGapGridLength));
                this.RaisePropertyChanged(nameof(NotePropsColumnWidth));
                this.RaisePropertyChanged(nameof(NotePropsHidden));
            }
            if (editorHeight == size.Height) return;
            editorHeight = size.Height;
            UpdatePanelLimits();
        }

        // Auto-tiling must not write global panel preferences. Keep each tile's effective
        // visibility independent and only invalidate the grid when a threshold is crossed.
        bool trackingNarrow, trackingShort;
        internal void SetTrackingSize(bool tracked, Size size) {
            bool narrow = tracked && size.Width < NotePropertiesPanelWidth + 540;
            bool shortRoll = tracked && size.Height < 445;
            if (trackingNarrow != narrow) {
                trackingNarrow = narrow;
                this.RaisePropertyChanged(nameof(NotePropsGapGridLength));
                this.RaisePropertyChanged(nameof(NotePropsColumnWidth));
                this.RaisePropertyChanged(nameof(NotePropsHidden));
            }
            if (trackingShort != shortRoll) {
                trackingShort = shortRoll;
                RaisePhonemePanelLayoutChanged();
                RaiseExpressionLayoutChanged();
            }
        }

        // Reserve the toolbar, timeline, scroll lane and two rows of notes before sizing the lower panels.
        // Limit the displayed heights without replacing the user's requested sizes on a resize.
        void UpdatePanelLimits() {
            const double chrome = 48 + 24 + 14;
            double available = editorHeight - chrome - 2 * ViewConstants.NoteHeightDefault
                - (ShowEmbeddedPhoneme ? PhonemeEmbeddedHeight : 0) - PhonemeGapGridLength.Value;
            bool wasCompact = compactHeight;
            double expSpace = available - PhonemePanelOuterMinHeight - 8;
            compactHeight = expSpace < 24 + 2 * ViewConstants.NoteHeightDefault;
            double expMin = ExpPanelVisible ? Math.Min(ViewConstants.ExpHeightMin, expSpace) : 0;
            double budget = available - ExpGapGridLength.Value;
            double oldHeight = PhonemePanelOuterHeight;
            phonemeHeightLimit = PhonemePanelDetached ? Math.Max(PhonemePanelOuterMinHeight, budget - expMin) : double.PositiveInfinity;
            if (oldHeight != PhonemePanelOuterHeight) {
                this.RaisePropertyChanged(nameof(PhonemePanelOuterHeight));
                this.RaisePropertyChanged(nameof(PhonemePanelOuterGridLength));
            }
            double remaining = budget - (PhonemePanelDetached ? PhonemePanelOuterHeight : 0);
            ExpHeightMin = expMin;
            ExpHeightMax = ExpPanelVisible ? Math.Clamp(remaining, expMin, ViewConstants.ExpHeightMax) : 0;
            if (wasCompact != compactHeight) RaiseExpressionLayoutChanged();
        }

        void RaiseExpressionLayoutChanged() {
            this.RaisePropertyChanged(nameof(ExpPanelVisible));
            this.RaisePropertyChanged(nameof(ExpGapGridLength));
            this.RaisePropertyChanged(nameof(ExpPanelGridLength));
        }
        [Reactive] public partial UVoicePart? Part { get; set; }
        [Reactive] public partial Bitmap? Avatar { get; set; }
        [Reactive] public partial Bitmap? Portrait { get; set; }
        [Reactive] public partial IBrush? PortraitMask { get; set; }
        [Reactive] public partial string WindowTitle { get; set; } = "Piano Roll";
        [Reactive] public partial string PartDisplayName { get; set; } = string.Empty;
        [Reactive] public partial SolidColorBrush TrackAccentColor { get; set; } = ThemeManager.GetTrackColor("Blue").AccentColor;
        [Reactive] public partial SolidColorBrush TrackNoteColor { get; set; } = ThemeManager.GetTrackColor("Blue").NoteColor;
        public double ViewportTicks => viewportTicks.Value;
        public double ViewportTracks => viewportTracks.Value;
        public double SmallChangeX => smallChangeX.Value;
        public double SmallChangeY => smallChangeY.Value;
        /// <summary>The project start, relative to the open part.</summary>
        public double HScrollBarMin => -(Part?.position ?? 0);
        public double HScrollBarMax => Math.Max(HScrollBarMin, TickCount - (Part?.position ?? 0) - ViewportTicks);
        /// <summary>Limits a tick offset to where the piano roll can scroll.</summary>
        public double ClampTickOffset(double tickOffset) => Math.Clamp(tickOffset, HScrollBarMin, HScrollBarMax);
        public double VScrollBarMax => Math.Max(0, TrackCount - ViewportTracks);
        public UProject Project => DocManager.Inst.Project;
        [Reactive] public partial List<MenuItemViewModel> SnapDivs { get; set; }
        [Reactive] public partial List<MenuItemViewModel> Keys { get; set; }

        public ReactiveCommand<int, RxVoid> SetSnapUnitCommand { get; set; }
        public ReactiveCommand<int, RxVoid> SetKeyCommand { get; set; }

        // See the comments on TracksViewModel.playPosXToTickOffset
        private double playPosXToTickOffset => Bounds.Width != 0 ? ViewportTicks / Bounds.Width : 0;

        // Smooth scroll for Stationary Cursor (PlaybackAutoScroll == 1): exponential ease toward target.
        private const double SmoothScrollSnapThreshold = 0.05;
        /// <summary>Target TickOffset for smooth stationary-cursor scroll; null when not in use.</summary>
        private double? smoothScrollTargetTickOffset;
        /// <summary>True after playback-driven smooth scroll was active; used to discard stale targets on pause/EOF.</summary>
        private bool stationaryCursorFollowedPlayback;
        /// <summary>True while SmoothScrollStep is updating TickOffset, so we don't treat that as user scroll.</summary>
        private bool _inSmoothScrollStep;

        private readonly PlaybackPitchFollowPath pitchFollowPath = new PlaybackPitchFollowPath();
        private readonly List<PitchFollowPathSamplePoint> pitchFollowPathSamples = new();
        public IReadOnlyList<PitchFollowPathSamplePoint> PitchFollowPathSamples => pitchFollowPathSamples;
        public bool PitchFollowPathIsBuilt => pitchFollowPath.IsBuilt;
        private bool _inPitchFollowScrollStep;
        private bool pitchFollowUserOverride;
        private bool pitchFollowWasPlaying;
        private DateTime pitchFollowLastStepUtc;
        private bool pitchFollowRenderingActive;

        private readonly ObservableAsPropertyHelper<double> viewportTicks;
        private readonly ObservableAsPropertyHelper<double> viewportTracks;
        private readonly ObservableAsPropertyHelper<double> smallChangeX;
        private readonly ObservableAsPropertyHelper<double> smallChangeY;

        public readonly NoteSelectionViewModel Selection = new NoteSelectionViewModel();
        private bool deferredNoteRefresh, deferredCanvasRefresh;
        private List<UNote>? deferredRestoredNotes;
        public UNote? SelectableNote;

        internal NotesViewModelHitTest HitTest;
        private int _lastNoteLength = 480;
        private PlaybackNote[]? playbackNotes = Array.Empty<PlaybackNote>();
        private byte[]? avatarSource;
        private (USinger singer, string path, int height)? portraitSource;
        private int portraitGeneration;
        private readonly object portraitLock = new object();
        private Bitmap? portraitFull;
        private int portraitRasterHeight;
        private int userSnapDiv = -2;
        private int userKey => Project.key;

        public NotesViewModel() {
            SnapDivs = new List<MenuItemViewModel>();
            SetSnapUnitCommand = ReactiveCommand.Create<int>(div => {
                userSnapDiv = div;
                UpdateSnapDiv();
            });

            Keys = new List<MenuItemViewModel>();
            SetKeyCommand = ReactiveCommand.Create<int>(encoded => {
                var key = KeySignatureHelper.Decode(encoded);
                DocManager.Inst.StartUndoGroup("command.project.key");
                DocManager.Inst.ExecuteCmd(new KeyCommand(Project, key.Tonic, key.IsMajor));
                DocManager.Inst.EndUndoGroup();
                UpdateKey();
            });

            viewportTicks = this.WhenAnyValue(x => x.Bounds, x => x.TickWidth)
                .Select(v => v.Item1.Width / Math.Max(v.Item2, ViewConstants.TickWidthMin))
                .ToProperty(this, x => x.ViewportTicks);
            viewportTracks = this.WhenAnyValue(x => x.Bounds, x => x.TrackHeight)
                .Select(v => v.Item1.Height / v.Item2)
                .ToProperty(this, x => x.ViewportTracks);
            smallChangeX = this.WhenAnyValue(x => x.ViewportTicks)
                .Select(w => w / 8)
                .ToProperty(this, x => x.SmallChangeX);
            smallChangeY = this.WhenAnyValue(x => x.ViewportTracks)
                .Select(h => h / 8)
                .ToProperty(this, x => x.SmallChangeY);
            this.WhenAnyValue(x => x.Bounds)
                .Subscribe(_ => {
                    OnXZoomed(new Point(), 0);
                    OnYZoomed(new Point(), 0);
                });

            this.WhenAnyValue(x => x.TickWidth)
                .Subscribe(tickWidth => {
                    UpdateSnapDiv();
                    SetPlayPos(DocManager.Inst.playPosTick, false);
                });
            this.WhenAnyValue(x => x.TickOffset)
                .Subscribe(tickOffset => {
                    SetPlayPos(DocManager.Inst.playPosTick, false);
                });
            this.WhenAnyValue(x => x.ExpBounds, x => x.PrimaryKey)
                .Subscribe(t => {
                    UExpressionDescriptor? descriptor = null;
                    if (t.Item2 != null) {
                        UExpressionDescriptor trackDesc = default!;
                        bool hasTrackDesc = Part != null && Project.tracks[Part.trackNo]
                            .TryGetExpDescriptor(Project, t.Item2, out trackDesc);
                        if (hasTrackDesc) {
                            descriptor = trackDesc;
                        } else if (Project.expressions.TryGetValue(t.Item2, out var projDesc)) {
                            descriptor = projDesc;
                        }
                    }
                    if (descriptor != null) {
                        if (descriptor.type == UExpressionType.Options) {
                            int numOptions = Math.Max(descriptor.options.Length, 1);
                            ExpTrackHeight = t.Item1.Height / numOptions;
                            ExpShadowOpacity = 0;
                        } else {
                            ExpTrackHeight = 0;
                        }
                        ShowCurveToolbar = descriptor.type == UExpressionType.Curve;
                    } else {
                        ExpTrackHeight = 0;
                        ExpShadowOpacity = 0.3;
                        ShowCurveToolbar = false;
                    }
                });
            this.WhenAnyValue(x => x.Project)
                .Subscribe(project => {
                    if (project == null) {
                        return;
                    }
                    SnapDivs.Clear();
                    SnapDivs.Add(new MenuItemViewModel {
                        Header = ThemeManager.GetString("pianoroll.toggle.snap.auto"),
                        Command = SetSnapUnitCommand,
                        CommandParameter = -2,
                    });
                    SnapDivs.Add(new MenuItemViewModel {
                        Header = ThemeManager.GetString("pianoroll.toggle.snap.autotriplet"),
                        Command = SetSnapUnitCommand,
                        CommandParameter = -3,
                    });
                    SnapDivs.AddRange(MusicMath.GetSnapDivs(project.resolution)
                        .Select(div => new MenuItemViewModel {
                            Header = $"1/{div}",
                            Command = SetSnapUnitCommand,
                            CommandParameter = div,
                        }));
                    Keys.Clear();
                    Keys.AddRange(KeySignatureHelper.AllKeys()
                        .Select(key => new MenuItemViewModel {
                            Header = KeySignatureHelper.FormatKey(key),
                            Command = SetKeyCommand,
                            CommandParameter = KeySignatureHelper.Encode(key),
                        }));
                });

            ShowTips = Preferences.Default.ShowTips;
            ShowKeyScale = Preferences.Default.ShowKeyScaleOnPianoRoll;
            this.WhenAnyValue(x => x.ShowKeyScale)
                .Skip(1)
                .Subscribe(showKeyScale => {
                    Preferences.Default.ShowKeyScaleOnPianoRoll = showKeyScale;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("KeyScale"));
                });
            IsSnapOn = true;
            SnapDivText = string.Empty;
            KeyText = string.Empty;

            PlayTone = Preferences.Default.PlayTone;
            this.WhenAnyValue(x => x.PlayTone)
                .Skip(1)
                .Subscribe(playTone => {
                 Preferences.Default.PlayTone = playTone;
                 Preferences.Save();
             });
            ApplyLivePitchModeFromPreferences();
            this.WhenAnyValue(x => x.LivePitchNormal)
                .Skip(1)
                .Subscribe(checkedNormal => {
                    if (livePitchSyncing) {
                        return;
                    }
                    if (checkedNormal) {
                        SetLivePitchMode(LivePitchMode.Normal);
                    } else if (Preferences.Default.RealTimePitchMode == (int)LivePitchMode.Normal) {
                        SetLivePitchMode(LivePitchMode.Off);
                    }
                });
            this.WhenAnyValue(x => x.LivePitchSuperFast)
                .Skip(1)
                .Subscribe(checkedFast => {
                    if (livePitchSyncing) {
                        return;
                    }
                    if (checkedFast) {
                        SetLivePitchMode(LivePitchMode.SuperFast);
                    } else if (Preferences.Default.RealTimePitchMode == (int)LivePitchMode.SuperFast) {
                        SetLivePitchMode(LivePitchMode.Off);
                    }
                });
            ShowVibrato = Preferences.Default.ShowVibrato;
            this.WhenAnyValue(x => x.ShowVibrato).Skip(1)
            .Subscribe(showVibrato => {
                Preferences.Default.ShowVibrato = showVibrato;
                Preferences.Save();
            });
            ShowPitch = Preferences.Default.ShowPitch;
            this.WhenAnyValue(x => x.ShowPitch).Skip(1)
            .Subscribe(showPitch => {
                Preferences.Default.ShowPitch = showPitch;
                Preferences.Save();
            });
            ShowFinalPitch = Preferences.Default.ShowFinalPitch;
            this.WhenAnyValue(x => x.ShowFinalPitch).Skip(1)
            .Subscribe(showFinalPitch => {
                Preferences.Default.ShowFinalPitch = showFinalPitch;
                Preferences.Save();
            });
            ShowWaveform = Preferences.Default.ShowWaveform;
            this.WhenAnyValue(x => x.ShowWaveform).Skip(1)
            .Subscribe(showWaveform => {
                Preferences.Default.ShowWaveform = showWaveform;
                Preferences.Save();
            });
            ShowPitchFollowPath = IsPitchFollowPathPreviewVisible();
            this.WhenAnyValue(x => x.ShowPitchFollowPath).Skip(1)
            .Subscribe(showPath => {
                if (!Preferences.Default.PlaybackPitchFollowEnabled) {
                    return;
                }
                Preferences.Default.PlaybackPitchFollowShowPath = showPath;
                Preferences.Save();
                RefreshPitchFollowPathPreview();
            });
            ShowPhoneme = Preferences.Default.ShowPhoneme;
            UpdatePhonemePanelLayoutConstraints();
            this.WhenAnyValue(x => x.PhonemePanelHeight)
                .Subscribe(_ => {
                    UpdatePanelLimits();
                    this.RaisePropertyChanged(nameof(PhonemePanelOuterHeight));
                    this.RaisePropertyChanged(nameof(PhonemePanelOuterGridLength));
                    this.RaisePropertyChanged(nameof(PhonemePanelHeightGridLength));
                });
            subscriptions.Add(MessageBus.Current.Listen<NotesRefreshEvent>()
                .Subscribe(_ => {
                    if (!IsEditorVisible) return;
                    if (lastDiffSingerPhonemePanelMode == Preferences.Default.DiffSingerPhonemePanelMode
                            && lastTagStripHeight == PhonemePanelTagStripHeight) return;
                    UpdatePhonemePanelLayoutConstraints();
                    RaisePhonemePanelLayoutChanged();
                }));
            this.WhenAnyValue(x => x.ShowPhoneme)
            .Subscribe(showPhoneme => {
                Preferences.Default.ShowPhoneme = showPhoneme;
                Preferences.Save();
                RaisePhonemePanelLayoutChanged();
            });
            ShowExpressions = Preferences.Default.ShowExpressions;
            this.WhenAnyValue(x => x.ShowExpressions)
            .Subscribe(showExpressions => {
                Preferences.Default.ShowExpressions = showExpressions;
                Preferences.Save();
                UpdatePanelLimits();
                RaiseExpressionLayoutChanged();
            });
            ShowRealCurves = Preferences.Default.ShowRealCurves;
            this.WhenAnyValue(x => x.ShowRealCurves).Skip(1)
            .Subscribe(showRealCurves => {
                Preferences.Default.ShowRealCurves = showRealCurves;
                Preferences.Save();
            });
            ShowNoteParams = Preferences.Default.ShowNoteParams;
            ShowPlaybackNoteHighlight = Preferences.Default.ShowPlaybackNoteHighlight;
            ShowPlaybackNoteBounce = Preferences.Default.ShowPlaybackNoteBounce;
            NotePropertiesPanelWidth = NotePropsPanelMetrics.ClampWidth(Preferences.Default.NotePropertiesPanelWidth);
            this.WhenAnyValue(x => x.ShowNoteParams)
            .Subscribe(showNoteParams => {
                Preferences.Default.ShowNoteParams = showNoteParams;
                Preferences.Save();
                this.RaisePropertyChanged(nameof(NotePropsGapGridLength));
                this.RaisePropertyChanged(nameof(NotePropsColumnWidth));
                this.RaisePropertyChanged(nameof(NotePropsHidden));
            });
            KeepPhonemeTiming = Preferences.Default.KeepPhonemeTiming;
            this.WhenAnyValue(x => x.KeepPhonemeTiming).Skip(1)
            .Subscribe(keepPhonemeTiming => {
                Preferences.Default.KeepPhonemeTiming = keepPhonemeTiming;
                Preferences.Save();
            });
            this.WhenAnyValue(x => x.NotePropertiesPanelWidth)
            .Subscribe(width => {
                var clamped = NotePropsPanelMetrics.ClampWidth(width);
                if (System.Math.Abs(clamped - width) > 0.01) {
                    NotePropertiesPanelWidth = clamped;
                    return;
                }
                Preferences.Default.NotePropertiesPanelWidth = clamped;
                Preferences.Save();
                this.RaisePropertyChanged(nameof(NotePropsColumnWidth));
            });
            UseModernPlayhead = Preferences.Default.UseModernPlayhead;
            subscriptions.Add(MessageBus.Current.Listen<PlayheadModeChangedEvent>()
                .Subscribe(e => {
                    UseModernPlayhead = e.UseModernPlayhead;
                    RefreshPlaybackHighlightVisibility();
                    if (Part != null) {
                        SetPlayPos(DocManager.Inst.playPosTick, false);
                    }
                }));
            // Manual navigation supersedes any outstanding stationary-cursor scroll.
            this.WhenAnyValue(x => x.TickOffset)
                .Skip(1)
                .Subscribe(_ => {
                    if (!_inSmoothScrollStep && Preferences.Default.PlaybackAutoScroll == 1) {
                        smoothScrollTargetTickOffset = null;
                    }
                });
            this.WhenAnyValue(x => x.Part)
                .Subscribe(_ => {
                    smoothScrollTargetTickOffset = null;
                    stationaryCursorFollowedPlayback = false;
                    RefreshClassicLivePitchSupport();
                });

            this.WhenAnyValue(x => x.ViewportTracks)
                .Subscribe(_ => RebuildPitchFollowPath());
            this.WhenAnyValue(x => x.TrackOffset)
                .Skip(1)
                .Subscribe(_ => {
                    if (!_inPitchFollowScrollStep && Preferences.Default.PlaybackPitchFollowEnabled) {
                        pitchFollowUserOverride = true;
                    }
                });
            subscriptions.Add(MessageBus.Current.Listen<PlaybackPitchFollowSettingsChangedEvent>()
                .Subscribe(_ => {
                    RebuildPitchFollowPath();
                    ShowPitchFollowPath = IsPitchFollowPathPreviewVisible();
                }));

            TickWidth = ViewConstants.PianoRollTickWidthDefault;
            TrackHeight = ViewConstants.NoteHeightDefault;
            TrackOffset = 4 * 12 + 6;
            if (Preferences.Default.ShowTips) {
                Preferences.Default.ShowTips = false;
                Preferences.Save();
            }
            PrimaryKey = Core.Format.Ustx.VEL;
            SecondaryKey = Core.Format.Ustx.VOL;

            HitTest = new NotesViewModelHitTest(this);
            DocManager.Inst.AddSubscriber(this);

            this.WhenAnyValue(x => x.Part)
                .WhereNotNull()
                .Subscribe(p => {
                    MessageBus.Current.SendMessage(new PianoRollOpenPartChangedEvent(p));
                    PublishPianoRollViewport();
                });

            this.WhenAnyValue(x => x.TickOffset, x => x.ViewportTicks, x => x.Bounds)
                .Subscribe(_ => PublishPianoRollViewport());

            subscriptions.Add(MessageBus.Current.Listen<PianorollRefreshEvent>()
                .Subscribe(e => {
                    switch (e.refreshItem) {
                        case "Part":
                            if (Part == null || Project == null) {
                                UnloadPart();
                            } else {
                                LoadPart(Part, Project);
                            }
                            break;
                        case "Portrait":
                            LoadPortrait(Part, Project);
                            break;
                        case "TrackColor":
                            LoadTrackColor(Part, Project);
                            break;
                        case "PlaybackNoteHighlight":
                            ShowPlaybackNoteHighlight = Preferences.Default.ShowPlaybackNoteHighlight;
                            break;
                        case "PlaybackNoteBounce":
                            ShowPlaybackNoteBounce = Preferences.Default.ShowPlaybackNoteBounce;
                            break;
                    }
                }));
            subscriptions.Add(MessageBus.Current.Listen<CurveSelectionEvent>()
                .Subscribe(e => {
                    if (!ReferenceEquals(e.Editor, Editor)) return;
                    // Only a non-empty curve selection displaces note selection.
                    // Clearing the curve (empty event) must not wipe selected notes —
                    // otherwise Ctrl+R / batch edits that briefly touch curves leave
                    // the user unable to press the shortcut again without re-selecting.
                    if (!e.selection.HasValue()) {
                        return;
                    }
                    if (Selection.SelectNone()) {
                        MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                    }
                }));
            subscriptions.Add(MessageBus.Current.Listen<CurveCopyEvent>()
                .Subscribe(e => {
                    DocManager.Inst.NotesClipboard?.Clear();
                }));
            subscriptions.Add(MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => RefreshTrackColorBrushes(Part, Project)));
        }

        public void Dispose() {
            if (subscriptions.IsDisposed) return;
            DocManager.Inst.RemoveSubscriber(this);
            subscriptions.Dispose();
            AnimationRequested = null;
            Editor = null;
            SetEditorVisible(false);
            Selection.SelectNone();
            SelectableNote = null;
            Part = null;
            playbackNotes = Array.Empty<PlaybackNote>();
            pitchFollowPathSamples.Clear();
            viewportTicks.Dispose();
            viewportTracks.Dispose();
            smallChangeX.Dispose();
            smallChangeY.Dispose();
        }

        internal void SetEditorVisible(bool visible) {
            if (IsEditorVisible == visible) return;
            IsEditorVisible = visible;
            if (!visible) {
                pitchFollowRenderingActive = false;
                pitchFollowWasPlaying = false;
                stationaryCursorFollowedPlayback = false;
                smoothScrollTargetTickOffset = null;
                playbackNotes = Array.Empty<PlaybackNote>();
                LoadPortrait(null, null);
                return;
            }
            UpdatePhonemePanelLayoutConstraints();
            RaisePhonemePanelLayoutChanged();
            if (Part != null) {
                InvalidatePlaybackNoteIndex();
                RebuildPitchFollowPath();
                LoadPortrait(Part, Project);
                SetPlayPos(DocManager.Inst.playPosTick, false);
            }
        }

        private void UpdateSnapDiv() {
            if (userSnapDiv > 0) {
                SnapDiv = userSnapDiv;
                SnapDivText = $"1/{userSnapDiv}";
                return;
            }
            MusicMath.GetSnapUnit(
                Project.resolution,
                ViewConstants.PianoRollMinTicklineWidth / TickWidth,
                userSnapDiv % 3 == 0,
                out int ticks,
                out int div);
            SnapDiv = div;
            SnapDivText = $"(1/{div})";
        }

        private void UpdateKey() {
            Key = userKey;
            KeyIsMajor = Project.keyIsMajor;
            KeyText = KeySignatureHelper.FormatProjectKey(Project, shortName: true);
        }

        public void OnXZoomed(Point position, double delta) {
            bool recenter = true;
            if (TickOffset == HScrollBarMin && position.X < 0.1) {
                recenter = false;
            }
            double center = TickOffset + position.X * ViewportTicks;
            double tickWidth = TickWidth * (1.0 + delta * 2);
            tickWidth = Math.Clamp(tickWidth, ViewConstants.PianoRollTickWidthMin, ViewConstants.PianoRollTickWidthMax);
            tickWidth = Math.Max(tickWidth, Bounds.Width / TickCount);
            TickWidth = tickWidth;
            double tickOffset = recenter
                    ? center - position.X * ViewportTicks
                    : TickOffset;
            TickOffset = ClampTickOffset(tickOffset);
            Notify();
        }

        public void OnYZoomed(Point position, double delta) {
            double center = TrackOffset + position.Y * ViewportTracks;
            double trackHeight = TrackHeight * (1.0 + delta * 2);
            trackHeight = Math.Clamp(trackHeight, ViewConstants.NoteHeightMin, ViewConstants.NoteHeightMax);
            trackHeight = Math.Max(trackHeight, Bounds.Height / TrackCount);
            TrackHeight = trackHeight;
            double trackOffset = center - position.Y * ViewportTracks;
            TrackOffset = Math.Clamp(trackOffset, 0, VScrollBarMax);
            Notify();
        }

        private void Notify() {
            this.RaisePropertyChanged(nameof(TickCount));
            this.RaisePropertyChanged(nameof(HScrollBarMin));
            this.RaisePropertyChanged(nameof(HScrollBarMax));
            this.RaisePropertyChanged(nameof(ViewportTicks));
            this.RaisePropertyChanged(nameof(TrackCount));
            this.RaisePropertyChanged(nameof(VScrollBarMax));
            this.RaisePropertyChanged(nameof(ViewportTracks));
            PublishPianoRollViewport();
        }

        void PublishPianoRollViewport() {
            if (Part == null || ViewportTicks <= 0) {
                MessageBus.Current.SendMessage(new PianoRollViewportChangedEvent(0, 0));
                return;
            }
            MessageBus.Current.SendMessage(new PianoRollViewportChangedEvent(TickOffset, ViewportTicks));
        }

        /// <summary>
        /// Convert mouse position in piano roll window to tick in part
        /// </summary>
        /// <param name="point">Mouse position</param>
        /// <returns>Tick position related to the beginning of the part</returns>
        public int PointToTick(Point point) {
            return (int)(point.X / TickWidth + TickOffset);
        }

        public void TickToLineTick(int tick, out int left, out int right) {
            if (SnapTicks.Count == 0) {
                left = 0;
                right = Project.resolution;
                return;
            }
            int index = SnapTicks.BinarySearch(tick + TickOrigin);
            if (index < 0) {
                index = ~index - 1;
            }
            if (0 >= SnapTicks.Count - 2) {
                left = right = tick;
                return;
            }
            index = Math.Clamp(index, 0, SnapTicks.Count - 2);
            left = SnapTicks[index] - TickOrigin;
            right = SnapTicks[index + 1] - TickOrigin;
        }

        public void PointToLineTick(Point point, out int left, out int right) {
            int tick = PointToTick(point);
            TickToLineTick(tick, out left, out right);
        }

        public int PointToTone(Point point) {
            return ViewConstants.MaxTone - 1 - (int)(point.Y / TrackHeight + TrackOffset);
        }
        public double PointToToneDouble(Point point) {
            return ViewConstants.MaxTone - 1 - (point.Y / TrackHeight + TrackOffset) + 0.5;
        }
        public Point TickToneToPoint(double tick, double tone) {
            return new Point(
                (tick - TickOffset) * TickWidth,
                (ViewConstants.MaxTone - 1 - tone - TrackOffset) * TrackHeight);
        }
        public Point TickToneToPoint(Vector2 tickTone) {
            return TickToneToPoint(tickTone.X, tickTone.Y);
        }
        public Size TickToneToSize(double ticks, double tone) {
            return new Size(ticks * TickWidth, tone * TrackHeight);
        }

        public UNote? MaybeAddNote(Point point, bool useLastLength) {
            if (Part == null) {
                return null;
            }
            var project = DocManager.Inst.Project;
            int tone = PointToTone(point);
            if (tone >= ViewConstants.MaxTone || tone < 0) {
                return null;
            }
            int snapUnit = project.resolution * 4 / SnapDiv;
            int tick = PointToTick(point);
            // The piano roll also shows the track before the open part, where its notes can't go.
            if (tick < 0) {
                return null;
            }
            int snappedTick = (int)Math.Floor((double)tick / snapUnit) * snapUnit;
            UNote note = project.CreateNote(tone, snappedTick,
                useLastLength ? _lastNoteLength : IsSnapOn ? snapUnit : 15);
            DocManager.Inst.ExecuteCmd(new AddNoteCommand(Part, note));
            return note;
        }

        private void LoadPart(UPart part, UProject project) {
            if (!(part is UVoicePart)) {
                return;
            }
            UnloadPart();
            Part = part as UVoicePart;
            UpdatePhonemePanelLayoutConstraints();
            OnPartModified();
            LoadPortrait(part, project);
            LoadWindowTitle(part, project);
            LoadTrackColor(part, project);
            UpdateKey();
            pitchFollowUserOverride = false;
            AnimationRequested?.Invoke();
        }

        //If PortraitHeight is 0, keep the source image at full resolution.
        //If PortraitHeight isn't 0, downscale to the specified height when the source is taller.
        private static Bitmap ScalePortraitToHeight(Bitmap source, int portraitHeight) {
            if (portraitHeight <= 0 || source.PixelSize.Height <= portraitHeight) {
                return source;
            }
            int targetWidth = Math.Max(1, (int)Math.Round(
                portraitHeight * source.PixelSize.Width / (double)source.PixelSize.Height));
            return source.CreateScaledBitmap(
                new PixelSize(targetWidth, portraitHeight),
                BitmapInterpolationMode.HighQuality);
        }

        void DisposePortraitBitmaps() {
            if (!ReferenceEquals(Portrait, portraitFull)) {
                Portrait?.Dispose();
            }
            Portrait = null;
            portraitFull?.Dispose();
            portraitFull = null;
            portraitRasterHeight = 0;
        }

        public void EnsurePortraitForDisplayHeight(double displayHeight, double renderScale = 1.0) {
            lock (portraitLock) {
                if (portraitFull == null) {
                    return;
                }
                int targetH = (int)Math.Ceiling(displayHeight * renderScale);
                targetH = Math.Clamp(targetH, 1, portraitFull.PixelSize.Height);
                if (Portrait != null && portraitRasterHeight == targetH) {
                    return;
                }
                Bitmap next;
                if (targetH >= portraitFull.PixelSize.Height) {
                    next = portraitFull;
                } else {
                    int targetW = Math.Max(1, (int)Math.Round(
                        targetH * portraitFull.PixelSize.Width / (double)portraitFull.PixelSize.Height));
                    next = portraitFull.CreateScaledBitmap(
                        new PixelSize(targetW, targetH),
                        BitmapInterpolationMode.HighQuality);
                }
                if (!ReferenceEquals(Portrait, portraitFull) && Portrait != null) {
                    Portrait.Dispose();
                }
                Portrait = next;
                portraitRasterHeight = targetH;
            }
        }

        private void LoadPortrait(UPart? part, UProject? project) {
            if (!IsEditorVisible || part == null || project == null || part.trackNo < 0 || part.trackNo >= project.tracks.Count) {
                portraitGeneration++;
                lock (portraitLock) {
                    Avatar?.Dispose();
                    Avatar = null;
                    avatarSource = null;
                    DisposePortraitBitmaps();
                    portraitSource = null;
                }
                return;
            }
            var singer = project.tracks[part.trackNo].Singer;
            var avatar = Preferences.Default.ShowIcon ? singer?.AvatarData : null;
            if (!ReferenceEquals(avatar, avatarSource)) {
                Avatar?.Dispose();
                Avatar = null;
                avatarSource = avatar;
                if (avatar != null) {
                    try {
                        using (var stream = new MemoryStream(avatar)) {
                            Avatar = new Bitmap(stream);
                        }
                    } catch (Exception e) {
                        Avatar?.Dispose();
                        Avatar = null;
                        Log.Error(e, $"Failed to load Avatar {singer?.Avatar}");
                    }
                }
            }
            if (singer == null || string.IsNullOrEmpty(singer.Portrait) || !Preferences.Default.ShowPortrait) {
                portraitGeneration++;
                lock (portraitLock) {
                    DisposePortraitBitmaps();
                    portraitSource = null;
                }
                return;
            }
            var portraitKey = singer.Portrait;
            var portraitOpacity = singer.PortraitOpacity;
            var portraitHeight = singer.PortraitHeight;
            // Include an in-flight decode in the cache so repeated validation cannot queue copies.
            var source = (singer, portraitKey, portraitHeight);
            if (portraitSource == source) return;
            portraitSource = source;
            int generation = ++portraitGeneration;
            PortraitMask = new SolidColorBrush(Avalonia.Media.Colors.White, portraitOpacity);
            Task.Run(() => {
                Bitmap? loaded = null;
                try {
                    var data = singer.LoadPortrait();
                    if (data != null) {
                        using var stream = new MemoryStream(data);
                        loaded = new Bitmap(stream);
                        if (portraitHeight > 0) {
                            var scaled = ScalePortraitToHeight(loaded, portraitHeight);
                            if (!ReferenceEquals(scaled, loaded)) {
                                loaded.Dispose();
                                loaded = scaled;
                            }
                        }
                    }
                } catch (Exception e) {
                    loaded?.Dispose();
                    loaded = null;
                    Log.Error(e, $"Failed to load Portrait {portraitKey}");
                }
                var bitmap = loaded;
                Dispatcher.UIThread.Post(() => {
                    // Hide, part replacement or a newer singer request can win the race with decoding.
                    if (generation != portraitGeneration) {
                        bitmap?.Dispose();
                        return;
                    }
                    lock (portraitLock) {
                        DisposePortraitBitmaps();
                        portraitFull = bitmap;
                        Portrait = bitmap;
                        portraitRasterHeight = bitmap?.PixelSize.Height ?? 0;
                        if (bitmap == null) portraitSource = null;
                    }
                    // Portrait itself notifies the view. Broadcasting a reload here would also
                    // restart this request on a failed decode, and refresh every other editor.
                });
            });
        }
        private void LoadWindowTitle(UPart? part, UProject? project) {
            if (part == null || project == null) {
                WindowTitle = "Piano Roll";
                PartDisplayName = string.Empty;
                return;
            }
            WindowTitle = project.tracks[part.trackNo].TrackName + " - " + part.DisplayName;
            PartDisplayName = part.DisplayName;
        }

        private void LoadTrackColor(UPart? part, UProject? project) {
            RefreshTrackColorBrushes(part, project);
            string name = part == null || project == null
                ? "Blue"
                : Preferences.Default.UseTrackColor
                    ? project.tracks[part.trackNo].TrackColor
                    : "Blue";
            ThemeManager.ChangePianorollColor(name);
        }

        private void RefreshTrackColorBrushes(UPart? part, UProject? project) {
            if (!Preferences.Default.UseTrackColor) {
                var noteBrush = ThemeManager.AccentBrush1Note as SolidColorBrush
                    ?? ThemeManager.GetTrackColor("Blue").NoteColor;
                var accentBrush = ThemeManager.AccentBrush2 as SolidColorBrush
                    ?? ThemeManager.GetTrackColor("Blue").AccentColor;
                TrackAccentColor = accentBrush;
                TrackNoteColor = new SolidColorBrush(noteBrush.Color) {
                    Opacity = Preferences.Default.NoteOpacity * 0.5
                };
                return;
            }
            if (part == null || project == null) {
                TrackAccentColor = ThemeManager.GetTrackColor("Blue").AccentColor;
                TrackNoteColor = CreateTrackNoteChromeBrush(ThemeManager.GetTrackColor("Blue"));
                return;
            }
            var trackColor = ThemeManager.GetTrackColor(project.tracks[part.trackNo].TrackColor);
            TrackAccentColor = trackColor.AccentColor;
            TrackNoteColor = CreateTrackNoteChromeBrush(trackColor);
        }

        static SolidColorBrush CreateTrackNoteChromeBrush(TrackColor trackColor) {
            // Piano-roll chrome used Opacity=0.5 on top of the old baked ~0.44 note alpha.
            return new SolidColorBrush(trackColor.NoteColor.Color) {
                Opacity = Preferences.Default.NoteOpacity * 0.5
            };
        }

        private void UnloadPart() {
            deferredNoteRefresh = deferredCanvasRefresh = false;
            deferredRestoredNotes = null;
            DeselectNotes();
            SelectableNote = null;
            Part = null;
            playbackNotes = Array.Empty<PlaybackNote>();
            pitchFollowPath.Build(null, 0, 0, 0, 0, Project.resolution);
            pitchFollowPathSamples.Clear();
            LoadPortrait(null, null);
            LoadWindowTitle(null, null);
        }

        private void OnPartModified() {
            if (Part == null) {
                return;
            }
            TickOrigin = Part.position;
            RaisePhonemePanelLayoutChanged();
            RebuildPitchFollowPath();
            Notify();
            // The other parts' notes are indexed relative to the open part.
            InvalidatePlaybackNoteIndex();
        }

        bool? lastDiffSingerPhonemePanelMode;
        double lastTagStripHeight;

        void UpdatePhonemePanelLayoutConstraints() {
            bool mode = Preferences.Default.DiffSingerPhonemePanelMode;
            if (mode) {
                PhonemePanelHeightMin = ViewConstants.PhonemePanelHeightMin;
                PhonemePanelHeightMax = ViewConstants.PhonemePanelHeightMax;
                if (lastDiffSingerPhonemePanelMode != true || PhonemePanelHeight < PhonemePanelHeightMin) {
                    PhonemePanelHeight = ViewConstants.PhonemePanelHeightMin;
                }
            } else {
                PhonemePanelHeightMin = ViewConstants.PhonemeEmbeddedHeight;
                PhonemePanelHeightMax = ViewConstants.PhonemeEmbeddedHeight;
                PhonemePanelHeight = ViewConstants.PhonemeEmbeddedHeight;
            }
            lastDiffSingerPhonemePanelMode = mode;
        }

        void RaisePhonemePanelLayoutChanged() {
            lastTagStripHeight = PhonemePanelTagStripHeight;
            UpdatePanelLimits();
            this.RaisePropertyChanged(nameof(PhonemePanelResizeEnabled));
            this.RaisePropertyChanged(nameof(PhonemePanelTagStripHeight));
            this.RaisePropertyChanged(nameof(PhonemePanelDetached));
            this.RaisePropertyChanged(nameof(ShowEmbeddedPhoneme));
            this.RaisePropertyChanged(nameof(PhonemeEmbeddedHeight));
            this.RaisePropertyChanged(nameof(WaveformBottomMargin));
            this.RaisePropertyChanged(nameof(SearchBarBottomMargin));
            this.RaisePropertyChanged(nameof(WaveformBottomMarginThickness));
            this.RaisePropertyChanged(nameof(SearchBarBottomMarginThickness));
            this.RaisePropertyChanged(nameof(PhonemeGapGridLength));
            this.RaisePropertyChanged(nameof(PhonemePanelOuterHeight));
            this.RaisePropertyChanged(nameof(PhonemePanelOuterGridLength));
            this.RaisePropertyChanged(nameof(PhonemePanelOuterMinHeight));
            this.RaisePropertyChanged(nameof(PhonemePanelHeightGridLength));
        }

        private void DeselectNote(UNote note) {
            if (Selection.Remove(note)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }

        public void DeselectNotes() {
            Selection.SelectNone();
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        public void ToggleSelectNote(UNote note) {
            /// <summary>
            /// Change the selection state of a note without affecting the selection state of the other notes.
            /// Add it to selection if it isn't selected, or deselect it if it is already selected.
            /// </summary>
            if (Part == null) {
                return;
            }
            if (Selection.Contains(note)) {
                DeselectNote(note);
            } else {
                SelectNote(note, false);
            }
        }

        public void SelectNote(UNote note) {
            /// <summary>
            /// Select a note and deselect all the other notes.
            /// </summary>
            SelectNote(note, true);
        }
        public void SelectNote(UNote note, bool deselectExisting) {
            if (Part == null) {
                return;
            }
            if (deselectExisting ? Selection.Select(note) : Selection.Add(note)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }
        public void MoveSelection(int delta) {
            if (Selection.Move(delta)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                ScrollIntoView(Selection.Head!);
            }
        }
        public void ExtendSelection(int delta) {
            if (Selection.Resize(delta)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                ScrollIntoView(Selection.Head!);
            }
        }
        // Named ExtendSelectionTo (not ExtendSelection overload): Avalonia MethodToCommandConverter
        // cannot bind uniquely when both ExtendSelection(int) and ExtendSelection(UNote) exist.
        public void ExtendSelectionTo(UNote note) {
            if (Selection.SelectTo(note)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }

        public void MoveCursor(int delta) {
            if (!Selection.IsEmpty) {
                MoveSelection(delta);
                return;
            }
            var target = Part!.notes.FirstOrDefault();
            if (target == null) {
                return;
            }
            var centerTick = TickOffset + ViewportTicks * 0.5;
            // get closest note to center, without going over
            while (target.Next != null && (target!.position < TickOffset || target!.Next.position < centerTick)) {
                target = target.Next;
            }
            SelectNote(target);
            ScrollIntoView(target);
        }

        public void SelectAllNotes() {
            if (Part == null) {
                return;
            }
            Selection.Select(Part);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        public void SelectNotesUntil(UNote note) {
            if (Part == null) {
                return;
            }
            if (Selection.IsEmpty) {
                SelectNote(note);
                return;
            }

            // Use the part's current order, including its tie-break for simultaneous notes.
            // A selection can also contain notes that have left the part.
            var single = Selection.Count == 1 ? Selection.FirstOrDefault() : null;
            HashSet<UNote>? selected = null;
            if (single == null) {
                selected = new HashSet<UNote>(Selection.Count, ReferenceEqualityComparer.Instance);
                selected.UnionWith(Selection);
            }
            bool IsSelected(UNote item) => selected?.Contains(item) ?? ReferenceEquals(single, item);

            int first = Part.notes.Count, last = -1, index = 0, selectedInPart = 0;
            bool foundTarget = false;
            foreach (var item in Part.notes) {
                bool isTarget = ReferenceEquals(item, note);
                bool isSelected = IsSelected(item);
                if (isTarget || isSelected) {
                    first = Math.Min(first, index);
                    last = index;
                    foundTarget |= isTarget;
                    if (isSelected) selectedInPart++;
                }
                index++;
            }
            if (selectedInPart == 0) {
                SelectNote(note);
                return;
            }
            int length = last - first + 1;
            if (!foundTarget || selectedInPart == length) return;
            // Fill gaps as well as extending either end. Leave temporary box selection alone.
            var missing = Part.notes.Skip(first).Take(length).Where(item => !IsSelected(item));
            if (Selection.Add(missing)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }

        public void TempSelectNotes(int x0, int x1, int y0, int y1) {
            if (Part == null) {
                return;
            }
            var tempNotes = new List<UNote>();
            foreach (var note in NoteRangeIndex.For(Part).Candidates(x0, x1)) {
                if (note.End > x0 && note.position < x1 && note.tone > y0 && note.tone <= y1) {
                    tempNotes.Add(note);
                }
            }

            Selection.SetTemporarySelection(tempNotes);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        public void CommitTempSelectNotes() {
            Selection.CommitTemporarySelection();
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        private void RefreshEditedNotes(IEnumerable<UNote>? restored = null) {
            int selected = Selection.Count;
            if (restored != null) Selection.Select(restored);
            CleanupSelectedNotes();
            RebuildPitchFollowPath();
            InvalidatePlaybackNoteIndex();
            // A hidden editor still owns its selection, but its canvases repaint on show.
            if (IsEditorVisible) MessageBus.Current.SendMessage(new NotesRefreshEvent());
            if (restored != null || selected != Selection.Count) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }

        private void FlushBatchRefresh(bool refreshCanvas) {
            refreshCanvas |= deferredCanvasRefresh;
            deferredCanvasRefresh = false;
            if (deferredNoteRefresh) {
                deferredNoteRefresh = false;
                var restored = deferredRestoredNotes;
                deferredRestoredNotes = null;
                RefreshEditedNotes(restored);
            } else if (refreshCanvas && IsEditorVisible && Part != null) {
                MessageBus.Current.SendMessage(new NotesRefreshEvent());
            }
        }

        public void CleanupSelectedNotes() {
            if (Part == null || Selection.IsEmpty) {
                return;
            }
            // 通常只在拖动少数音符，不为整个分片建立临时哈希表。
            if (Selection.Count > Part.notes.Count / 8) {
                Selection.Remove(Selection.Except(Part.notes).ToList());
                return;
            }
            List<UNote>? removed = null;
            foreach (var note in Selection) {
                if (!Part.notes.TryGetValue(note, out var existing) || !ReferenceEquals(existing, note)) {
                    (removed ??= []).Add(note);
                }
            }
            if (removed != null) Selection.Remove(removed);
        }

        public void InsertNote() {
            if (Part == null) {
                return;
            }

            var project = DocManager.Inst.Project;
            int snapUnit = project.resolution * 4 / SnapDiv;

            var fromNote = Selection.LastOrDefault();
            int DEFAULT_TONE = 12 * 5; // C4
            int tone = fromNote?.tone ?? DEFAULT_TONE;
            int tick = fromNote?.RightBound ?? (int)TickOffset;
            int dur = fromNote?.duration ?? snapUnit;
            DocManager.Inst.StartUndoGroup("command.note.add");
            var pin = PinPhonemes();
            UNote note = DocManager.Inst.Project.CreateNote(tone, tick, dur);
            DocManager.Inst.ExecuteCmd(new AddNoteCommand(Part, note));
            SelectNote(note);
            DocManager.Inst.EndUndoGroup();
            pin?.Release();
        }

        public void TransposeSelection(int deltaNoteNum) {
            if (Part == null || Selection.IsEmpty) {
                return;
            }
            var selectedNotes = Selection.ToList();
            if (selectedNotes.Any(note => note.tone + deltaNoteNum <= 0 || note.tone + deltaNoteNum >= ViewConstants.MaxTone)) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.note.move");
            var pin = PinPhonemes();
            DocManager.Inst.ExecuteCmd(new MoveNoteCommand(Part, selectedNotes, 0, deltaNoteNum));
            DocManager.Inst.EndUndoGroup();
            pin?.Release();
        }
        public void MoveSelectedNotes(int deltaTicks) {
            if (Part == null || Selection.IsEmpty) {
                return;
            }
            var selectedNotes = Selection.ToList();
            // TODO REVIEW should the end be clamped to end of part? or allow to go over?
            //var delta = Math.Clamp(deltaTicks, -1 * selectedNotes.First().position, Part.End - selectedNotes.Last().position);
            var delta = Math.Max(deltaTicks, -1 * selectedNotes.First().position);

            DocManager.Inst.StartUndoGroup("command.note.move");
            var pin = PinPhonemes();
            DocManager.Inst.ExecuteCmd(new MoveNoteCommand(Part, selectedNotes, delta, 0));
            // The moved notes take their phonemes along.
            pin?.Shift(selectedNotes, delta);
            DocManager.Inst.EndUndoGroup();
            pin?.Release();
        }

        public void ResizeSelectedNotes(int deltaTicks) {
            if (Part == null || Selection.IsEmpty) {
                return;
            }

            var selectedNotes = Selection.ToList();

            // ignore if change would make a note smaller than minimal size
            if (deltaTicks < 0) {
                int smallestDuration = selectedNotes.Select(n => n.duration).Min();

                var project = DocManager.Inst.Project;
                int snapUnit = project.resolution * 4 / SnapDiv;
                int minNoteTicks = IsSnapOn ? snapUnit : 15;

                if (smallestDuration + deltaTicks < minNoteTicks) {
                    return;
                }
            }
            DocManager.Inst.StartUndoGroup("command.note.edit");
            DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(Part, selectedNotes, deltaTicks));
            DocManager.Inst.EndUndoGroup();
        }

        public void MergeSelectedNotes() {
            if (Part == null || Selection.IsEmpty || Selection.Count <= 1) {
                return;
            }
            var notes = Selection.ToList();
            notes.Sort((a, b) => a.position.CompareTo(b.position));
            //Ignore slur lyrics
            var mergedLyrics = String.Join("", notes.Select(x => x.lyric).Where(l => !l.StartsWith("+")));
            if (mergedLyrics == "") { //If all notes are slur, the merged note is single slur note
                mergedLyrics = notes[0].lyric;
            }
            DocManager.Inst.StartUndoGroup("command.note.edit");
            var pin = PinPhonemes();
            DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(Part, notes[0], mergedLyrics));
            DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(Part, notes[0], notes.Last().End - notes[0].End));
            notes.RemoveAt(0);
            DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(Part, notes));
            DocManager.Inst.EndUndoGroup();
            pin?.Release();
        }

        internal void DeleteSelectedNotes() {
            if (Part == null || Selection.IsEmpty) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.note.delete");
            var pin = PinPhonemes();
            DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(Part, Selection.ToList()));
            DocManager.Inst.EndUndoGroup();
            pin?.Release();
        }

        /// <summary>
        /// With <see cref="KeepPhonemeTiming"/> on, holds the phonemes of the open part where they are
        /// during the note edit that follows, in the open undo group. Release the returned command
        /// when the edit is over.
        /// </summary>
        public PinPhonemesCommand? PinPhonemes() {
            if (Part == null || !KeepPhonemeTiming) {
                return null;
            }
            var pin = new PinPhonemesCommand(Part, Part.notes);
            DocManager.Inst.ExecuteCmd(pin);
            return pin;
        }

        public void CopyNotes() {
            if (Part != null && !Selection.IsEmpty) {
                var selectedNotes = Selection.ToList();
                DocManager.Inst.NotesClipboard = selectedNotes.Select(note => note.Clone()).ToList();
            }
        }

        public void CutNotes() {
            if (Part != null && !Selection.IsEmpty) {
                var selectedNotes = Selection.ToList();
                DocManager.Inst.NotesClipboard = selectedNotes.Select(note => note.Clone()).ToList();
                DocManager.Inst.StartUndoGroup("command.note.delete");
                var pin = PinPhonemes();
                DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(Part, selectedNotes));
                DocManager.Inst.EndUndoGroup();
                pin?.Release();
            }
        }

        public void PasteNotes() {
            if (Part != null && DocManager.Inst.NotesClipboard != null && DocManager.Inst.NotesClipboard.Count > 0) {
                int snapUnit = DocManager.Inst.Project.resolution * 4 / SnapDiv;
                int left = (DocManager.Inst.playPosTick / snapUnit) * snapUnit;
                int minPosition = DocManager.Inst.NotesClipboard.Select(note => note.position).Min();
                //If PlayPos is before the beginning of the part, don't paste.
                if (left < Part.position) {
                    return;
                }
                int offset = left - minPosition - Part.position;
                var notes = DocManager.Inst.NotesClipboard.Select(note => note.Clone()).ToList();
                notes.ForEach(note => note.position += offset);
                DocManager.Inst.StartUndoGroup("command.note.paste");
                var pin = PinPhonemes();
                DocManager.Inst.ExecuteCmd(new AddNoteCommand(Part, notes));
                int minDurTick = Part.GetMinDurTick(Project);
                if (Part.Duration < minDurTick) {
                    DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(Project, Part, minDurTick - Part.Duration, false));
                }
                DocManager.Inst.EndUndoGroup();
                pin?.Release();
                Selection.Select(notes);
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));

                var note = notes.First();
                if (left < TickOffset || TickOffset + ViewportTicks < note.position + note.duration + Part.position) {
                    TickOffset = ClampTickOffset(note.position + note.duration * 0.5 - ViewportTicks * 0.5);
                }
            }
        }

        /// <summary>
        /// Paste notes but only keep tone, relative position, duration and lyric.
        /// </summary>
        public void PastePlainNotes() {
            UNote toPlainNote(UNote note) {
                var plainNote = DocManager.Inst.Project.CreateNote(
                    note.tone,
                    note.position,
                    note.duration);
                plainNote.lyric = note.lyric;
                return plainNote;
            }

            if (Part != null && DocManager.Inst.NotesClipboard != null && DocManager.Inst.NotesClipboard.Count > 0) {
                int snapUnit = DocManager.Inst.Project.resolution * 4 / SnapDiv;
                int left = (DocManager.Inst.playPosTick / snapUnit) * snapUnit;
                int minPosition = DocManager.Inst.NotesClipboard.Select(note => note.position).Min();
                //If PlayPos is before the beginning of the part, don't paste.
                if (left < Part.position) {
                    return;
                }
                int offset = left - minPosition - Part.position;
                var notes = DocManager.Inst.NotesClipboard.Select(note => toPlainNote(note)).ToList();
                notes.ForEach(note => note.position += offset);
                DocManager.Inst.StartUndoGroup("command.note.paste");
                var pin = PinPhonemes();
                DocManager.Inst.ExecuteCmd(new AddNoteCommand(Part, notes));
                int minDurTick = Part.GetMinDurTick(Project);
                if (Part.Duration < minDurTick) {
                    DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(Project, Part, minDurTick - Part.Duration, false));
                }
                DocManager.Inst.EndUndoGroup();
                pin?.Release();
                Selection.Select(notes);
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));

                var note = notes.First();
                if (left < TickOffset || TickOffset + ViewportTicks < note.position + note.duration + Part.position) {
                    TickOffset = ClampTickOffset(note.position + note.duration * 0.5 - ViewportTicks * 0.5);
                }
            }
        }

        public async void PasteSelectedParams(Window window) {
            if (Part is { } part && DocManager.Inst.NotesClipboard is { Count: > 0 }) {
                var selectedNotes = Selection.ToList();
                if (selectedNotes.Count == 0) {
                    return;
                }

                var dialog = new PasteParamDialog();
                var vm = new PasteParamViewModel();
                dialog.DataContext = vm;
                await dialog.ShowDialog(window);

                if (dialog.Apply && Part == part) {
                    vm.Apply(part, selectedNotes);
                }
            }
        }

        public void ToggleVibrato(UNote note) {
            if (Part == null) {
                return;
            }
            var vibrato = note.vibrato;
            DocManager.Inst.StartUndoGroup("command.vibrato.edit");
            DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(Part, note, vibrato.length == 0 ? NotePresets.Default.DefaultVibrato.VibratoLength : 0));
            DocManager.Inst.EndUndoGroup();
        }

        public void ClearPhraseCache() {
            if (Part != null && !Selection.IsEmpty) {
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString("progress.clearingcache")));
                var selected = Selection.Select(note => (Part.position + note.position, note.duration)).ToHashSet();
                var phrases = Part.renderPhrases.Where(phrase =>
                    phrase.notes.Any(note => selected.Contains((phrase.position + note.position, note.duration))));
                foreach (var phrase in phrases) {
                    phrase.DeleteCacheFiles();
                    DocManager.Inst.ExecuteCmd(new PhraseRenderStateNotification(Part, phrase, false));
                }
                // The slot registry's per-part cache and session slots go back to pending.
                PlaybackManager.Inst.MixPlanner.EvictPart(Part);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString("progress.cachecleared")));
            }
        }

        public partial class PlayheadModeChangedEvent {
            public readonly bool UseModernPlayhead;
            public PlayheadModeChangedEvent(bool useModernPlayhead) {
                UseModernPlayhead = useModernPlayhead;
            }
        }

        private void SetPlayPos(int tick, bool waitingRendering) {
            PlayPosWaitingRendering = waitingRendering;
            tick -= Part?.position ?? 0;
            PlayPosTick = tick;
            PlayPosX = TickToneToPoint(tick, 0).X;
            UpdateHighlight();
            RefreshPlaybackHighlightVisibility();
        }

        // 拖动、撤销和批量命令只标记失效。下次实际需要播放高亮时才合并同轨分片。
        private void InvalidatePlaybackNoteIndex() {
            playbackNotes = IsEditorVisible && Part != null ? null : Array.Empty<PlaybackNote>();
        }

        // The notes of the open part and of the other parts on its track, by where they start, with their
        // bounds in the open part's ticks, so playback highlights notes past the open part too.
        private PlaybackNote[] BuildPlaybackNoteIndex() {
            if (!IsEditorVisible || Part == null) {
                return Array.Empty<PlaybackNote>();
            }
            var part = Part;
            return part.notes.Select(note => new PlaybackNote(note.LeftBound, note.RightBound, note, true))
                .Concat(OtherPartsOnTrack.SelectMany(other => other.notes.Select(note => new PlaybackNote(
                    note.LeftBound + other.position - part.position,
                    note.RightBound + other.position - part.position,
                    note, false))))
                .OrderBy(note => note.Left)
                .ToArray();
        }

        record struct PlaybackNote(int Left, int Right, UNote Note, bool InOpenPart);

        /// <summary>
        /// The note at a tick of the open part, in it or in another part on its track, preferring the
        /// open part's where parts overlap.
        /// </summary>
        public UNote? FindVoiceNoteAtTick(int tick) {
            var notes = playbackNotes ??= BuildPlaybackNoteIndex();
            // The last note starting at or before the tick; notes that start earlier may still cover it.
            int low = 0;
            int high = notes.Length - 1;
            while (low <= high) {
                int mid = low + (high - low) / 2;
                if (notes[mid].Left <= tick) {
                    low = mid + 1;
                } else {
                    high = mid - 1;
                }
            }
            UNote? found = null;
            // Notes overlap only a little, by their portamento or where parts overlap, so a few steps
            // back reach the notes covering the tick.
            for (int i = high; i >= 0 && i > high - 8; i--) {
                var candidate = notes[i];
                if (candidate.Left <= tick && tick < candidate.Right) {
                    if (candidate.InOpenPart) {
                        return candidate.Note;
                    }
                    found ??= candidate.Note;
                }
            }
            return found;
        }

        private void UpdateHighlight() {
            if (DocManager.Inst.rangeEndTick > DocManager.Inst.rangeStartTick) {
                int partPos = Part?.position ?? 0;
                int left = DocManager.Inst.rangeStartTick - partPos;
                int right = DocManager.Inst.rangeEndTick - partPos;
                PlayPosHighlightX = TickToneToPoint(left, 0).X;
                PlayPosHighlightWidth = (right - left) * TickWidth;
            } else if (!UseModernPlayhead) {
                TickToLineTick((int)(PlayPosX / TickWidth + TickOffset), out int left, out int right);
                PlayPosHighlightX = TickToneToPoint(left, 0).X;
                PlayPosHighlightWidth = (right - left) * TickWidth;
            } else {
                PlayPosHighlightX = PlayPosX - 1;
                PlayPosHighlightWidth = 0;
            }
        }

        internal void FocusNote(UNote note) {
            TickOffset = ClampTickOffset(note.position + note.duration * 0.5 - ViewportTicks * 0.5);
            TrackOffset = Math.Clamp(ViewConstants.MaxTone - note.tone + 2 - ViewportTracks * 0.5, 0, VScrollBarMax);
        }

        internal void FocusAgentEdits(IReadOnlyList<UNote> notes, int? tick, double preferredWidth, double preferredHeight) {
            if (Part == null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
            smoothScrollTargetTickOffset = null;
            if (notes.Count == 0) {
                if (tick.HasValue) TickOffset = ClampTickOffset(tick.Value - ViewportTicks * .5);
                return;
            }
            double start = notes.Min(n => n.position);
            double end = notes.Max(n => n.End);
            double top = ViewConstants.MaxTone - 1 - notes.Max(n => n.AdjustedTone);
            double bottom = ViewConstants.MaxTone - notes.Min(n => n.AdjustedTone);
            double width = Bounds.Width * .82;
            double height = Math.Max(1, Bounds.Height - (ShowEmbeddedPhoneme ? PhonemeEmbeddedHeight : 0));
            double minTick = Math.Max(ViewConstants.PianoRollTickWidthMin, Bounds.Width / Math.Max(1, TickCount));
            double minRow = Math.Max(ViewConstants.NoteHeightMin, Bounds.Height / Math.Max(1, TrackCount));
            // Fit a batch with context on both sides. If its span is too large even at minimum
            // zoom, show the first real edit instead of centering a gap between distant notes.
            if ((end - start) * minTick > width || (bottom - top) * minRow > height * .8) {
                var first = notes[0];
                start = first.position;
                end = first.End;
                top = ViewConstants.MaxTone - 1 - first.AdjustedTone;
                bottom = top + 1;
            }
            double span = Math.Max(1, end - start);
            double desired = Math.Max(preferredWidth, Math.Min(ViewConstants.PianoRollTickWidthMax, 42 / span));
            TickWidth = Math.Max(minTick, Math.Min(desired, width / span));
            TrackHeight = Math.Max(minRow, Math.Min(Math.Max(16, preferredHeight), height * .8 / (bottom - top)));
            TickOffset = ClampTickOffset((start + end - Bounds.Width / TickWidth) * .5);
            TrackOffset = Math.Clamp((top + bottom - height / TrackHeight) * .5, 0, VScrollBarMax);
        }

        private void ScrollIntoView(UNote note) {
            if (note.position < TickOffset || note.RightBound > TickOffset + ViewportTicks) {
                AutoScroll(TickToneToPoint(note.position, 0).X);
            }
            var toneMargin = 4;
            var noteOffset = ViewConstants.MaxTone - note.tone - 1;
            if (noteOffset < TrackOffset + toneMargin) {
                TrackOffset = Math.Max(noteOffset - toneMargin, 0);
            } else if (noteOffset > TrackOffset + ViewportTracks - toneMargin) {
                TrackOffset = Math.Min(noteOffset + toneMargin - ViewportTracks, VScrollBarMax);
            }
        }

        internal (UNote[], UNote[]) PrepareInsertLyrics() {
            var first = Selection.FirstOrDefault();
            if (Part == null) {
                return (Array.Empty<UNote>(), Array.Empty<UNote>());
            }
            //If no note is selected, InsertLyrics will apply to all notes in the part.
            if (first == null) {
                return (Part.notes.ToArray(), Array.Empty<UNote>());
            }
            List<UNote> notes = new List<UNote>();
            var note = first;
            while (note.Next != null) {
                notes.Add(note);
                note = note.Next;
            }
            notes.Add(note);
            return (notes.ToArray(), Selection.ToArray());
        }

        bool IsExpSupported(string expKey) {
            if (Project == null || Part == null || Project.tracks.Count <= Part.trackNo) {
                return true;
            }
            var track = Project.tracks[Part.trackNo];
            if (track.RendererSettings.Renderer == null) {
                return true;
            }
            if (expKey == Core.Format.Ustx.TENC && Core.Editing.PitchCapabilities.UsesExternalResampler(track))
                return false;
            if (track.TryGetExpDescriptor(Project, expKey, out var descriptor)) {
                // Masked curves are for expression graphs, which read them whatever the renderer.
                return descriptor.type == UExpressionType.MaskedCurve
                    || track.RendererSettings.Renderer.SupportsExpression(descriptor);
            }
            if (expKey == track.VoiceColorExp.abbr) {
                return track.RendererSettings.Renderer.SupportsExpression(track.VoiceColorExp);
            }
            return true;
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is UNotification notif) {
                if (cmd is LoadPartNotification loadPart) {
                    if (!ReferenceEquals(loadPart.Editor, Editor)) return;
                    LoadPart(loadPart.part, loadPart.project);
                    double tickOffset = loadPart.tick - loadPart.part.position - Bounds.Width / TickWidth / 2;
                    // Centred on the tick, but within the part where it can be, so that opening a part
                    // near its start or end puts that edge at the side of the view, as before the view
                    // could scroll past the part.
                    tickOffset = Math.Clamp(tickOffset, 0, Math.Max(0, loadPart.part.Duration - ViewportTicks));
                    TickOffset = ClampTickOffset(tickOffset);
                    PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
                } else if (cmd is LoadProjectNotification) {
                    UnloadPart();
                    PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
                } else if (cmd is SelectExpressionNotification selectExp) {
                    if (!ReferenceEquals(selectExp.Editor, Editor)) return;
                    SecondaryKey = PrimaryKey;
                    PrimaryKey = selectExp.ExpKey;
                    PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
                } else if (cmd is SetPlayPosTickNotification setPlayPosTick) {
                    if (!IsEditorVisible || Part == null) return;
                    SetPlayPos(setPlayPosTick.playPosTick, setPlayPosTick.waitingRendering);
                    if (!setPlayPosTick.pause || Preferences.Default.LockStartTime == 1) {
                        MaybeAutoScroll(PlayPosX);
                    }
                    if (!pitchFollowRenderingActive) AnimationRequested?.Invoke();
                } else if (cmd is SetRangeSelectionNotification) {
                    UpdateHighlight();
                    RefreshPlaybackHighlightVisibility();
                } else if (cmd is FocusNoteNotification focusNote) {
                    if (focusNote.part == Part) {
                        FocusNote(focusNote.note);
                        if (Selection.Count <= 1) {
                            SelectNote(focusNote.note);
                        }
                    }
                } else if (cmd is PreRenderNotification) {
                    if (!DocManager.Inst.IsDeferringValidate) FlushBatchRefresh(false);
                    if (Part != null && !SupportsClassicLivePitch) {
                        // A newly selected singer may only finish loading during validation, after TrackChangeSingerCommand.
                        RefreshClassicLivePitchSupport();
                    }
                } else if (cmd is ValidateProjectNotification || cmd is SingersRefreshedNotification) {
                    if (Part == null) return;
                    RefreshClassicLivePitchSupport();
                    LoadPortrait(Part, Project);
                    OnPartModified();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                } else if (cmd is PhonemizedNotification phonemized && Part != null && phonemized.part.trackNo == Part.trackNo) {
                    OnPartModified();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                } else if (notif is PhrasesUpdatedNotification phrasesUpdated && phrasesUpdated.part == Part) {
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                } else if (notif is NotesNeedRefreshNotification notesNeedRefresh) {
                    FlushBatchRefresh(notesNeedRefresh.part == null || notesNeedRefresh.part.trackNo == Part?.trackNo);
                } else if (notif is RealCurvesUpdatedNotification && notif.part == Part) {
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                }
            } else if (cmd is PartCommand partCommand) {
                if (cmd is ReplacePartCommand replacePart && (isUndo ? replacePart.newPart : replacePart.part) == Part) {
                    if (!isUndo) {
                        LoadPart(replacePart.newPart, replacePart.project);
                    } else {
                        LoadPart(replacePart.part, replacePart.project);
                    }
                    return;
                }
                if (partCommand.part != Part) {
                    // Other parts on the track show in the piano roll, and set how far it scrolls.
                    if (Part != null) {
                        Notify();
                        InvalidatePlaybackNoteIndex();
                        MessageBus.Current.SendMessage(new NotesRefreshEvent());
                    }
                    return;
                }
                if (cmd is RemovePartCommand) {
                    if (!isUndo) {
                        UnloadPart();
                    }
                } else if (cmd is AddPartCommand addPart) {
                    if (isUndo && addPart.part == Part) {
                        UnloadPart();
                    }
                } else if (cmd is ResizeVoicePartCommand) {
                    OnPartModified();
                } else if (cmd is MovePartCommand move) {
                    if (move.oldTrackNo != move.newTrackNo) {
                        RefreshClassicLivePitchSupport();
                        MessageBus.Current.SendMessage(new NotesRefreshEvent());
                    }
                    OnPartModified();
                } else if (cmd is RenamePartCommand) {
                    LoadWindowTitle(Part, Project);
                }
            } else if (cmd is NoteCommand noteCommand) {
                bool batch = DocManager.Inst.IsReplayingBatch || (!isUndo && DocManager.Inst.IsDeferringValidate);
                if (noteCommand.Part == Part) {
                    // Scan the selection and rebuild the follow path once, including on undo/redo.
                    var restored = isUndo && noteCommand is RemoveNoteCommand ? noteCommand.Notes : null;
                    if (batch) {
                        deferredNoteRefresh = true;
                        if (restored != null) (deferredRestoredNotes ??= []).AddRange(restored);
                        return;
                    }
                    RefreshEditedNotes(restored);
                } else if (IsEditorVisible && Part != null && noteCommand.Part.trackNo == Part.trackNo) {
                    // Notes of other parts on the track show in the piano roll too, as after undoing an
                    // edit made while that part was open.
                    InvalidatePlaybackNoteIndex();
                    if (batch) deferredCanvasRefresh = true;
                    else MessageBus.Current.SendMessage(new NotesRefreshEvent());
                }
            } else if (cmd is ExpCommand expCmd) {
                if (expCmd.Part == Part && expCmd.Key == Core.Format.Ustx.PITD) {
                    RefreshClassicLivePitchEnabled();
                }
                // Every editor receives the command. Only a visible roll on the affected
                // track needs a canvas refresh; other tracks don't show its expressions.
                if (!IsEditorVisible || Part == null || expCmd.Part.trackNo != Part.trackNo) return;
                // Keep live curve strokes and phoneme paints immediate while recording.
                if (DocManager.Inst.IsReplayingBatch || (DocManager.Inst.IsDeferringValidate
                        && !expCmd.Silent && expCmd is not SetPhonemeExpressionCommand)) {
                    deferredCanvasRefresh = true;
                } else {
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                }
            } else if (cmd is TrackCommand trackCommand) {
                if (cmd is RenameTrackCommand) {
                    LoadWindowTitle(Part, Project);
                    return;
                } else if (cmd is ChangeTrackColorCommand) {
                    LoadTrackColor(Part, Project);
                    return;
                } else if (cmd is RemoveTrackCommand removeTrack) {
                    if (Part != null && removeTrack.removedParts.Contains(Part)) {
                        UnloadPart();
                    }
                }
                if ((cmd is TrackChangeSingerCommand or TrackChangeRenderSettingCommand) &&
                        Part != null && trackCommand.track.TrackNo == Part.trackNo) {
                    RefreshClassicLivePitchSupport();
                    if (cmd is TrackChangeSingerCommand) {
                        LoadPortrait(Part, Project);
                    }
                }
                MessageBus.Current.SendMessage(new NotesRefreshEvent());
                PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
            } else if (cmd is ConfigureExpressionsCommand) {
                RefreshClassicLivePitchSupport();
                MessageBus.Current.SendMessage(new NotesRefreshEvent());
            } else if (cmd is KeyCommand) {
                UpdateKey();
            }
        }

        private void MaybeAutoScroll(double positionX) {
            if (PlaybackManager.Inst.StartingToPlay || PlayPosWaitingRendering) {
                return;
            }
            var autoScrollPreference = Convert.ToBoolean(Preferences.Default.PlaybackAutoScroll);
            if (autoScrollPreference) {
                AutoScroll(positionX);
            }
        }

        private void AutoScroll(double positionX) {
            double scrollDelta = GetScrollValueDelta(positionX);
            if (Preferences.Default.PlaybackAutoScroll == 1) {
                bool playing = PlaybackManager.Inst.PlayingMaster || PlaybackManager.Inst.StartingToPlay;
                if (!playing) {
                    stationaryCursorFollowedPlayback = false;
                    smoothScrollTargetTickOffset = ClampTickOffset(TickOffset + scrollDelta);
                    AnimationRequested?.Invoke();
                }
            } else {
                smoothScrollTargetTickOffset = null;
                TickOffset = ClampTickOffset(TickOffset + scrollDelta);
            }
        }

        internal bool HasPendingSmoothScroll => Part != null && Preferences.Default.PlaybackAutoScroll == 1
            && Bounds.Width > 0 && TickWidth > 0 && smoothScrollTargetTickOffset is double target && target != TickOffset;

        /// <summary>Smooth stationary-cursor scroll; called from the piano roll render loop or timer fallback.</summary>
        public void SmoothScrollStep(double deltaMs) {
            if (Part == null || Preferences.Default.PlaybackAutoScroll != 1) {
                return;
            }
            double? desiredTickOffset = GetStationaryCursorDesiredTickOffset();
            if (!desiredTickOffset.HasValue) {
                return;
            }
            deltaMs = Math.Clamp(deltaMs, 0.5, 50);
            double target = ClampTickOffset(desiredTickOffset.Value);
            double diff = target - TickOffset;
            _inSmoothScrollStep = true;
            try {
                if (Math.Abs(diff) < SmoothScrollSnapThreshold) {
                    TickOffset = target;
                    smoothScrollTargetTickOffset = null;
                } else {
                    double alpha = 1 - Math.Exp(-deltaMs / PitchFollowScrollMath.SmoothScrollTimeConstantMs);
                    TickOffset = ClampTickOffset(TickOffset + diff * alpha);
                }
            } finally {
                _inSmoothScrollStep = false;
            }
        }

        /// <summary>Fallback when the piano roll is not on a render loop (e.g. minimized).</summary>
        public void SmoothScrollStepFallback() {
            if (!IsEditorVisible || pitchFollowRenderingActive || (!HasPendingSmoothScroll && !PlaybackManager.Inst.PlayingMaster)) {
                return;
            }
            SmoothScrollStep(PitchFollowScrollMath.ReferenceStepMs);
        }

        double? GetStationaryCursorDesiredTickOffset() {
            if (Bounds.Width <= 0 || TickWidth <= 0) {
                return null;
            }
            if (IsLivePlaybackScrollActive()) {
                stationaryCursorFollowedPlayback = true;
                return ComputeStationaryCursorDesiredTickOffset(GetStationaryCursorPlayPosX());
            }
            var playback = PlaybackManager.Inst;
            if (playback.PlayingMaster || playback.StartingToPlay) {
                return null;
            }
            if (stationaryCursorFollowedPlayback) {
                stationaryCursorFollowedPlayback = false;
                smoothScrollTargetTickOffset = null;
                return null;
            }
            if (!smoothScrollTargetTickOffset.HasValue) {
                return null;
            }
            return smoothScrollTargetTickOffset.Value;
        }

        /// <summary>True only while audio is audibly playing — not during pre-playback render or buffer wait.</summary>
        bool IsLivePlaybackScrollActive() {
            var playback = PlaybackManager.Inst;
            return playback.PlayingMaster
                && playback.OutputActive
                && !playback.StartingToPlay
                && !PlayPosWaitingRendering;
        }

        double GetStationaryCursorPlayPosX() {
            if (Part != null && PlaybackManager.Inst.TryGetSmoothPlayTick(out double absTick)) {
                double localTick = absTick - Part.position;
                return (localTick - TickOffset) * TickWidth;
            }
            return PlayPosX;
        }

        double ComputeStationaryCursorDesiredTickOffset(double positionX) {
            double rightMargin = Preferences.Default.PlayPosMarkerMargin * Bounds.Width;
            if (positionX <= rightMargin && positionX >= 0) {
                return TickOffset;
            }
            double localTick = TickOffset + positionX / TickWidth;
            if (positionX > rightMargin) {
                return ClampTickOffset(localTick - rightMargin / TickWidth);
            }
            return ClampTickOffset(localTick);
        }

        void RebuildPitchFollowPath() {
            if (!IsEditorVisible) return;
            var prefs = Preferences.Default;
            if (!prefs.PlaybackPitchFollowEnabled || Part == null) {
                if (pitchFollowPath.IsBuilt) {
                    ClearPitchFollowPath();
                }
                return;
            }
            pitchFollowPath.Build(
                Part,
                ViewportTracks,
                VScrollBarMax,
                prefs.PlaybackPitchFollowSemitoneThreshold,
                prefs.PlaybackPitchFollowVerticalPosition,
                Project.resolution);
            RefreshPitchFollowPathPreview();
        }

        void ClearPitchFollowPath() {
            pitchFollowPath.Build(null, 0, 0, 0, 0, Project.resolution);
            pitchFollowPathSamples.Clear();
            this.RaisePropertyChanged(nameof(PitchFollowPathSamples));
            this.RaisePropertyChanged(nameof(PitchFollowPathIsBuilt));
            MessageBus.Current.SendMessage(new PitchFollowPathPreviewChangedEvent());
        }

        void RefreshPitchFollowPathPreview() {
            pitchFollowPathSamples.Clear();
            if (Preferences.Default.PlaybackPitchFollowEnabled && pitchFollowPath.IsBuilt && Part != null) {
                pitchFollowPath.SampleSmoothedPoints(
                    Preferences.Default.PlaybackPitchFollowFrameSmoothing,
                    Project.resolution,
                    pitchFollowPathSamples);
            }
            this.RaisePropertyChanged(nameof(PitchFollowPathSamples));
            this.RaisePropertyChanged(nameof(PitchFollowPathIsBuilt));
            MessageBus.Current.SendMessage(new PitchFollowPathPreviewChangedEvent());
        }

        /// <summary>Whether the preview overlay is drawn (playback still uses smoothed samples when follow is enabled).</summary>
        static bool IsPitchFollowPathPreviewVisible() {
            var prefs = Preferences.Default;
            return prefs.PlaybackPitchFollowEnabled && prefs.PlaybackPitchFollowShowPath;
        }

        public double EvaluatePitchFollowPath(double localTick) {
            if (pitchFollowPathSamples.Count > 0) {
                return pitchFollowPath.EvaluateSmoothedAtTick(pitchFollowPathSamples, localTick);
            }
            return pitchFollowPath.Evaluate(localTick);
        }

        public double GetPitchFollowCameraOffset(double localTick, bool playing) {
            if (playing && Preferences.Default.PlaybackPitchFollowEnabled
                && !pitchFollowUserOverride && pitchFollowPath.IsBuilt) {
                return TrackOffset;
            }
            return EvaluatePitchFollowPath(localTick);
        }

        public bool PianoRollRenderingActive => pitchFollowRenderingActive;

        public void NotifyPitchFollowRendering(bool active) {
            pitchFollowRenderingActive = active;
        }

        public void PitchFollowAnimationStep(double deltaMs) {
            bool playing = IsLivePlaybackScrollActive();
            if (playing && !pitchFollowWasPlaying) {
                pitchFollowUserOverride = false;
                pitchFollowLastStepUtc = DateTime.UtcNow;
                RebuildPitchFollowPath();
            }
            pitchFollowWasPlaying = playing;

            if (!playing || !Preferences.Default.PlaybackPitchFollowEnabled || Part == null
                || pitchFollowUserOverride || !pitchFollowPath.IsBuilt) {
                return;
            }

            int localTick = DocManager.Inst.playPosTick - Part.position;
            double target = EvaluatePitchFollowPath(localTick);
            _inPitchFollowScrollStep = true;
            try {
                TrackOffset = Math.Clamp(target, 0, VScrollBarMax);
            } finally {
                _inPitchFollowScrollStep = false;
            }
            pitchFollowLastStepUtc = DateTime.UtcNow;
        }

        /// <summary>Fallback when the piano roll is not on a render loop (e.g. minimized).</summary>
        public void PitchFollowAnimationStepFallback() {
            if (!IsEditorVisible || pitchFollowRenderingActive || (!pitchFollowWasPlaying && !PlaybackManager.Inst.PlayingMaster)) {
                return;
            }
            double deltaMs = PitchFollowScrollMath.ReferenceStepMs;
            if (pitchFollowLastStepUtc != default) {
                deltaMs = Math.Clamp((DateTime.UtcNow - pitchFollowLastStepUtc).TotalMilliseconds, 0.5, 40);
            }
            PitchFollowAnimationStep(deltaMs);
        }

        private double GetScrollValueDelta(double positionX) {
            var pageScroll = Preferences.Default.PlaybackAutoScroll == 2;
            if (pageScroll) {
                return GetPageScrollScrollValueDelta(positionX);
            }
            return GetStationaryCursorScrollValueDelta(positionX);
        }

        private double GetStationaryCursorScrollValueDelta(double positionX) {
            double rightMargin = Preferences.Default.PlayPosMarkerMargin * Bounds.Width;
            if (positionX > rightMargin) {
                return (positionX - rightMargin) * playPosXToTickOffset;
            } else if (positionX < 0) {
                return positionX * playPosXToTickOffset;
            }
            return 0;
        }

        private double GetPageScrollScrollValueDelta(double positionX) {
            double leftMargin = (1 - Preferences.Default.PlayPosMarkerMargin) * Bounds.Width;
            if (positionX > Bounds.Width) {
                return (Bounds.Width - leftMargin) * playPosXToTickOffset;
            } else if (positionX < 0) {
                return (positionX - leftMargin) * playPosXToTickOffset;
            }
            return 0;
        }

        void RefreshClassicLivePitchSupport() {
            SupportsClassicLivePitch = Part is { } part && (uint)part.trackNo < (uint)Project.tracks.Count &&
                ClassicLivePitch.IsSupported(Project, Project.tracks[part.trackNo]);
            RefreshClassicLivePitchEnabled();
        }

        // Read back the part on execute, undo and redo. Ordinary PITD strokes must not re-open a hidden pitch line.
        void RefreshClassicLivePitchEnabled() {
            bool enabled = SupportsClassicLivePitch && Part is { } part && ClassicLivePitch.IsEnabled(part);
            if (classicLivePitchEnabled == enabled) return;
            this.RaiseAndSetIfChanged(ref classicLivePitchEnabled, enabled, nameof(ClassicLivePitchEnabled));
            if (enabled) ShowFinalPitch = true;
        }

        void ApplyLivePitchModeFromPreferences() {
            livePitchSyncing = true;
            var mode = (LivePitchMode)Preferences.Default.RealTimePitchMode;
            LivePitchNormal = mode == LivePitchMode.Normal;
            LivePitchSuperFast = mode == LivePitchMode.SuperFast;
            livePitchSyncing = false;
        }

        void SetLivePitchMode(LivePitchMode mode) {
            livePitchSyncing = true;
            LivePitchNormal = mode == LivePitchMode.Normal;
            LivePitchSuperFast = mode == LivePitchMode.SuperFast;
            Preferences.Default.RealTimePitchMode = (int)mode;
            Preferences.Save();
            livePitchSyncing = false;
        }
    }
}
