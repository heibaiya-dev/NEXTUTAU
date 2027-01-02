using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    /// <summary>以轨道对象而非序号定位，重排或同名轨道不会改变写入目标。</summary>
    public sealed record PitchTrackOption(UTrack Track, string Label) {
        public override string ToString() => Label;

        public static PitchTrackOption[] ForProject(UProject project, UWavePart? source = null) {
            var tracks = project.parts.OfType<UVoicePart>()
                .Where(part => part.notes.Count > 0 && (source == null || Overlaps(part, source)))
                .Select(part => part.trackNo).ToHashSet();
            return project.tracks.Select((track, index) => (track, index))
                .Where(item => tracks.Contains(item.index))
                .Select(item => new PitchTrackOption(item.track, $"{item.index + 1}. {item.track.TrackName}"))
                .ToArray();
        }

        internal static bool Overlaps(UVoicePart part, UWavePart source) =>
            part.position < source.End && part.End > source.position && part.notes.Any(note =>
                part.position + note.position < source.End && part.position + note.End > source.position);
    }

    public enum TranscribeAlgorithm {
        SOME,
        GAME,
    }

    public partial class TranscribeViewModel : ViewModelBase {
        // --- Availability ---
        public bool SomeAvailable { get; private set; }
        public bool GameAvailable { get; private set; }
        public bool RmvpeAvailable { get; private set; }

        internal bool RefreshRmvpeAvailability() {
            RmvpeAvailable = RmvpeTranscriber.IsInstalled();
            this.RaisePropertyChanged(nameof(RmvpeAvailable));
            this.RaisePropertyChanged(nameof(RmvpeNotFoundTip));
            return RmvpeAvailable;
        }

        // --- Algorithm selection ---
        [Reactive] public partial TranscribeAlgorithm SelectedAlgorithm { get; set; }

        // Convenience bool bindings for RadioButtons
        public bool UseSome {
            get => SelectedAlgorithm == TranscribeAlgorithm.SOME;
            set { if (value) SelectedAlgorithm = TranscribeAlgorithm.SOME; }
        }
        public bool UseGame {
            get => SelectedAlgorithm == TranscribeAlgorithm.GAME;
            set { if (value) SelectedAlgorithm = TranscribeAlgorithm.GAME; }
        }

        public string GameDownload => "↓ GAME  ·  " + ModelResourcePrompt.Size(Core.ModelCatalog.Get("game").Bytes);
        public string SomeDownload => "↓ SOME  ·  " + ModelResourcePrompt.Size(Core.ModelCatalog.Get("some").Bytes);
        public string? RmvpeNotFoundTip => RmvpeAvailable ? null : ThemeManager.GetString("dialogs.transcribe.rmvpe.notfound");

        // Whether to show the GAME options box
        public bool GameOptionsVisible => SelectedAlgorithm == TranscribeAlgorithm.GAME && GameAvailable;

        // Whether the run button can be clicked
        public bool CanRun =>
            (SelectedAlgorithm == TranscribeAlgorithm.SOME && SomeAvailable) ||
            (SelectedAlgorithm == TranscribeAlgorithm.GAME && GameAvailable);

        [Reactive] public partial bool PredictPitd { get; set; } = false;

        // --- GAME options ---
        public List<int> SamplingStepsOptions { get; } = new List<int> { 1, 2, 4, 8, 16 };

        [Reactive] public partial int SamplingStepsIndex { get; set; } = 3;

        public int SamplingSteps => SamplingStepsIndex >= 0 && SamplingStepsIndex < SamplingStepsOptions.Count
            ? SamplingStepsOptions[SamplingStepsIndex]
            : 1;

        [Reactive] public partial float BoundaryThreshold { get; set; } = 0.2f;
        [Reactive] public partial int BoundaryRadius { get; set; } = 2;
        [Reactive] public partial float ScoreThreshold { get; set; } = 0.2f;

        // --- GAME batch inference ---
        /// <summary>Maximum number of audio chunks per batch. 1 = no batching.</summary>
        [Reactive] public partial int BatchSize { get; set; } = 1;

        /// <summary>Maximum total padded audio duration per batch in seconds (0 = unlimited).</summary>
        [Reactive] public partial float MaxBatchDuration { get; set; } = 60f;

        // Internal language code list (null = Auto); parallel to LanguageDisplayOptions
        private readonly List<string?> languageCodes = new();

        /// <summary>Display strings shown in the language ComboBox ("Auto", "en", "zh", …).</summary>
        public List<string> LanguageDisplayOptions { get; private set; } = new();

        public bool GameHasLanguages { get; private set; }

        [Reactive] public partial int LanguageDisplayIndex { get; set; } = 0;

        /// <summary>The selected language code (null = Auto/universal).</summary>
        public string? LanguageCode => LanguageDisplayIndex >= 1 && LanguageDisplayIndex < languageCodes.Count
            ? languageCodes[LanguageDisplayIndex]
            : null;

        public TranscribeViewModel() {
            RmvpeAvailable = RmvpeTranscriber.IsInstalled();
            RefreshAlgorithms();
            SelectedAlgorithm = SomeAvailable && !GameAvailable ? TranscribeAlgorithm.SOME : TranscribeAlgorithm.GAME;
            this.WhenAnyValue(vm => vm.SelectedAlgorithm).Subscribe(_ => NotifySelection());
        }

        internal void RefreshAlgorithms() {
            SomeAvailable = Core.ModelAssets.IsReady("some");
            GameAvailable = Core.ModelAssets.IsReady("game");
            // Load config from the backend that will actually run (no model sessions).
            // In particular, GGML-only installs must not probe the ONNX package.
            GameConfig? gameConfig = null;
            if (GameAvailable) {
                try {
                    gameConfig = GameBackendFactory.LoadResolvedConfig();
                } catch {
                    GameAvailable = false;
                }
            }

            GameHasLanguages = (gameConfig?.Languages?.Count ?? 0) > 0;

            // Build parallel language code + display lists
            languageCodes.Clear();
            languageCodes.Add(null); // index 0 = Auto
            LanguageDisplayIndex = 0;
            LanguageDisplayOptions = new List<string> {
                ThemeManager.GetString("dialogs.transcribe.game.language.universal")
            };
            if (gameConfig?.Languages != null) {
                foreach (var key in gameConfig.Languages.Keys.OrderBy(k => k)) {
                    languageCodes.Add(key);
                    LanguageDisplayOptions.Add(key);
                }
            }

            this.RaisePropertyChanged(nameof(SomeAvailable));
            this.RaisePropertyChanged(nameof(GameAvailable));
            this.RaisePropertyChanged(nameof(LanguageDisplayOptions));
            this.RaisePropertyChanged(nameof(GameHasLanguages));
            NotifySelection();
        }

        void NotifySelection() {
            this.RaisePropertyChanged(nameof(UseSome));
            this.RaisePropertyChanged(nameof(UseGame));
            this.RaisePropertyChanged(nameof(GameOptionsVisible));
            this.RaisePropertyChanged(nameof(CanRun));
        }

        /// <summary>Build a GameOptions instance from the current ViewModel state.</summary>
        public GameOptions BuildGameOptions() {
            return new GameOptions {
                SamplingSteps = SamplingSteps,
                BoundaryThreshold = BoundaryThreshold,
                BoundaryRadius = BoundaryRadius,
                ScoreThreshold = ScoreThreshold,
                LanguageCode = LanguageCode,
            };
        }

        /// <summary>
        /// Returns a batching strategy based on the current BatchSize and MaxBatchDuration.
        /// BatchSize=1 effectively disables batching.
        /// </summary>
        public MidiExtractor<GameOptions>.BatchingStrategy? BuildBatchingStrategy() {
            return new MidiExtractor<GameOptions>.BatchingStrategy {
                max_batch_size = BatchSize,
                max_batch_duration = MaxBatchDuration,
            };
        }
    }
}
