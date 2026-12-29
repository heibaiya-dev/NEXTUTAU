using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Interactivity;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views {
    public partial class SmartPitchDialog : Window {
        private readonly UProject project;
        private readonly UVoicePart part;
        private readonly IReadOnlyCollection<UNote> notes;
        private CancellationTokenSource? active;
        private SmartPitch.Job? previewJob;
        private CancellationTokenSource? previewCancel;
        private readonly bool tension;
        private SmartTension? tensionJob;
        private int previewIndex;
        private bool changingPreset;
        private readonly IReadOnlyList<PitchTakeInfo> versions;

        private readonly bool live;
        internal SmartPitchSettings? LiveSettings { get; private set; }

        public SmartPitchDialog(UProject project, UVoicePart part, IReadOnlyCollection<UNote> notes, bool tension = false, bool live = false) {
            this.project = project;
            this.part = part;
            this.notes = notes;
            this.tension = tension;
            this.live = live;
            versions = tension || live ? [] : PitchTakes.List(part);
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
            var defaults = SmartPitch.DefaultsFor(part);
            if (!live) Seed.Text = defaults.Seed?.ToString(CultureInfo.InvariantCulture);
            ScopeLabel.Text = string.Format(ThemeManager.GetString(notes.Count == part.notes.Count
                ? "smartpitch.scope.all" : "smartpitch.scope"), part.name, notes.Count);
            ModelMix.Value = defaults.ModelMix;
            foreach (var slider in new[] { Strength, Vibrato1, Vibrato2, TransitionStrength, VibratoStart, VibratoPeriod, ModelMix })
                slider.ValueChanged += (_, _) => RefreshPreview();
            Seed.TextChanged += (_, _) => RefreshPreview();
            Correction.IsCheckedChanged += (_, _) => RefreshPreview();
            ReplaceExisting.IsCheckedChanged += (_, _) => { previewIndex = 0; RefreshPreview(); };
            if (live) {
                Title = ThemeManager.GetString("livepitch.settings");
                GenerateButton.Content = ThemeManager.GetString("button.apply");
                LiveHint.IsVisible = true;
                SeedControls.IsVisible = ReplaceExisting.IsVisible = false;
                try {
                    previewJob = ClassicLivePitch.PreparePreview(project, part);
                } catch (ArgumentException error) {
                    LiveHint.Text = error.Message;
                }
                SetPreset(ClassicLivePitch.GetSettings(part));
            } else if (tension) {
                PitchControls.IsVisible = false;
                TensionControls.IsVisible = true;
                PreviewPlot.IsTension = true;
                Title = ThemeManager.GetString("smarttension.title");
                ReplaceExisting.Content = ThemeManager.GetString("smarttension.replace");
                ReplaceHint.Text = ThemeManager.GetString("smarttension.replace.hint");
                NextNote.Content = ThemeManager.GetString("smarttension.next");
                GeneratingLabel.Text = ThemeManager.GetString("smarttension.generating");
                AutomationProperties.SetName(PitchProgress, GeneratingLabel.Text);
                AutomationProperties.SetName(PreviewPlot, Title);
                foreach (var slider in new[] { TensionStrength, TensionBias, TensionAttack, TensionRelease })
                    slider.ValueChanged += (_, _) => RefreshPreview();
                SetTension(SmartTensionSettings.Natural);
            } else {
                bool subset = notes.Count < part.notes.Count;
                GenerateButton.Content = ThemeManager.GetString(subset ? "smartpitch.take.retake" : "smartpitch.take.new");
                if (versions.Count > 1) {
                    bool zh = Core.Util.Preferences.Default.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
                    VersionPanel.IsVisible = true;
                    VersionBox.ItemsSource = versions.Select(v => v.Label(zh) + (v.Active ? "  ✓" : "")).ToArray();
                    VersionBox.SelectionChanged += (_, _) => {
                        int i = VersionBox.SelectedIndex;
                        bool valid = (uint)i < (uint)versions.Count;
                        DeleteVersion.IsEnabled = valid && versions[i].Id != 0;
                        UseVersion.IsEnabled = UseSelection.IsEnabled = valid && !versions[i].Active;
                    };
                    UseSelection.IsVisible = subset;
                    if (!subset) Grid.SetColumnSpan(UseVersion, 2);
                    VersionBox.SelectedIndex = versions.Select((v, i) => v.Active ? i : -1).FirstOrDefault(i => i >= 0);
                }
                if (ClassicLivePitch.IsEnabled(part)) {
                    LiveHint.Text = ThemeManager.GetString("smartpitch.live.hint");
                    LiveHint.IsVisible = true;
                }
                SetPreset(defaults);
            }
            Opened += (_, _) => {
                var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
                if (screen != null) {
                    MaxHeight = Math.Min(MaxHeight, Math.Max(1, screen.WorkingArea.Height / screen.Scaling - 32));
                }
            };
            Closing += (_, _) => {
                previewCancel?.Cancel();
                active?.Cancel();
            };
        }

        private void OnVersion(object? sender, RoutedEventArgs e) {
            if (active != null || (uint)VersionBox.SelectedIndex >= (uint)versions.Count) return;
            if (!versions.SequenceEqual(PitchTakes.List(part))) {
                ShowStatus(ThemeManager.GetString("smartpitch.take.stale"));
                return;
            }
            int id = versions[VersionBox.SelectedIndex].Id;
            var result = sender == DeleteVersion ? PitchTakes.Delete(part, id)
                : sender == UseSelection ? PitchTakes.ApplyToSelection(part, id, notes)
                : PitchTakes.Select(part, id);
            if (!result.Ok || versions.SequenceEqual(PitchTakes.List(part))) ShowStatus(result.Summary);
            else Close(true);
        }

        private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

        private void OnShuffle(object? sender, RoutedEventArgs e) =>
            Seed.Text = SmartPitch.NewSeed().ToString(CultureInfo.InvariantCulture);

        private void OnNextPreview(object? sender, RoutedEventArgs e) {
            if (active != null) return;
            previewIndex++;
            RefreshPreview();
        }

        private void OnPreset(object? sender, RoutedEventArgs e) {
            if (tension) SetTension(sender == GentleButton ? SmartTensionSettings.Gentle :
                sender == StrongButton ? SmartTensionSettings.Strong : SmartTensionSettings.Natural);
            else SetPreset(sender == GentleButton ? SmartPitchSettings.Gentle :
                sender == StrongButton ? SmartPitchSettings.Strong : SmartPitchSettings.Natural);
        }

        private void SetTension(SmartTensionSettings preset) {
            changingPreset = true;
            TensionStrength.Value = preset.Strength;
            TensionBias.Value = preset.Bias;
            TensionAttack.Value = preset.Attack;
            TensionRelease.Value = preset.Release;
            changingPreset = false;
            RefreshPreview();
        }

        private SmartTensionSettings ReadTension() => new((int)TensionStrength.Value, (int)TensionBias.Value,
            (int)TensionAttack.Value, (int)TensionRelease.Value, ReplaceExisting.IsChecked == true);

        private void RefreshTension() {
            var settings = ReadTension();
            var preset = settings with { ReplaceExisting = false };
            GentleButton.Classes.Set("current", preset == SmartTensionSettings.Gentle);
            NaturalButton.Classes.Set("current", preset == SmartTensionSettings.Natural);
            StrongButton.Classes.Set("current", preset == SmartTensionSettings.Strong);
            Status.IsVisible = false;
            try {
                tensionJob ??= new SmartTension(project, part, notes);
                int count = tensionJob.PreviewCount(settings.ReplaceExisting);
                if (previewIndex >= count) previewIndex = 0;
                var preview = tensionJob.Preview(settings, previewIndex);
                PlaybackHint.IsVisible = tensionJob.DrivenByGraph;
                PlaybackHint.Text = ThemeManager.GetString("smarttension.graph");
                PreviewLabel.Text = preview == null ? ThemeManager.GetString(tensionJob.PreviewCount(true) > 0
                        ? "smarttension.protected" : "smartpitch.preview.empty")
                    : string.Format(ThemeManager.GetString("smarttension.preview"), preview.First + 1, preview.Last + 1)
                        + (preview.Plot.Excerpt ? " …" : "");
                PeakLabel.Text = preview == null ? "" : $"TENC  {preview.Low} – {preview.High}";
                PreviewPlot.Preview = preview?.Plot;
                PreviewPlot.IsVisible = preview != null;
                NextNote.IsVisible = count > 1;
                GenerateButton.IsEnabled = count > 0 && settings.Strength > 0;
            } catch (ArgumentException error) {
                PreviewLabel.Text = error.Message;
                PreviewPlot.IsVisible = NextNote.IsVisible = GenerateButton.IsEnabled = false;
                PlaybackHint.IsVisible = false;
                PeakLabel.Text = "";
            }
        }

        private void SetPreset(SmartPitchSettings preset) {
            changingPreset = true;
            Strength.Value = preset.Expression;
            Vibrato1.Value = preset.Vibrato1;
            Vibrato2.Value = preset.Vibrato2;
            TransitionStrength.Value = preset.Transition;
            Correction.IsChecked = preset.PitchCorrection;
            VibratoStart.Value = preset.VibratoStart;
            VibratoPeriod.Value = preset.VibratoPeriod;
            changingPreset = false;
            RefreshPreview();
        }

        private SmartPitchSettings? ReadSettings() {
            var settings = new SmartPitchSettings((int)Strength.Value, (int)Vibrato1.Value, (int)Vibrato2.Value,
                (int)TransitionStrength.Value, PitchCorrection: Correction.IsChecked == true) {
                VibratoStart = (int)VibratoStart.Value, VibratoPeriod = (int)VibratoPeriod.Value, ModelMix = (int)ModelMix.Value,
            };
            if (live) return settings;
            if (!int.TryParse(Seed.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seed)) return null;
            return settings with { Seed = seed, ReplaceExisting = ReplaceExisting.IsChecked == true };
        }

        private async void RefreshPreview() {
            if (changingPreset || active != null) return;
            if (tension) { RefreshTension(); return; }
            previewCancel?.Cancel();
            var options = ReadSettings();
            var voice = options == null ? null : options with {
                Seed = null, ReplaceExisting = false, ModelMix = SmartPitchSettings.Natural.ModelMix,
            };
            bool Matches(SmartPitchSettings p) => voice == p;
            GentleButton.Classes.Set("current", Matches(SmartPitchSettings.Gentle));
            NaturalButton.Classes.Set("current", Matches(SmartPitchSettings.Natural));
            StrongButton.Classes.Set("current", Matches(SmartPitchSettings.Strong));
            SmartPitchPreview? preview = null;
            int count = 0;
            string label;
            if (options == null) {
                label = ThemeManager.GetString("smartpitch.seed.invalid");
            } else {
                Status.IsVisible = false;
                try {
                    if (live) {
                        // 这里只是预测自动层的偏移；手绘音高不会阻止 Live，也不会被写入。
                        options = options with { ReplaceExisting = true };
                    } else {
                        previewJob ??= SmartPitch.Prepare(project, part, notes, options);
                    }
                    PlaybackHint.Text = previewJob?.PlaybackHint switch {
                        PitchPlaybackHint.Disconnected => ThemeManager.GetString("smartpitch.graph.disconnected"),
                        PitchPlaybackHint.Override => ThemeManager.GetString("smartpitch.graph.override"),
                        _ => "",
                    };
                    PlaybackHint.IsVisible = !string.IsNullOrEmpty(PlaybackHint.Text);
                    count = previewJob?.PreviewCount(options.ReplaceExisting) ?? 0;
                    if (previewIndex >= count) previewIndex = 0;
                    ModelControls.IsVisible = previewJob?.ModelName != null;
                    LocalHint.IsVisible = !ModelControls.IsVisible && previewJob != null && (uint)part.trackNo < (uint)project.tracks.Count
                        && ClassicLivePitch.IsSupported(project, project.tracks[part.trackNo]);
                    if (ModelControls.IsVisible)
                        ModelHint.Text = string.Format(ThemeManager.GetString("smartpitch.model.hint"), previewJob!.ModelName);
                    if (previewJob is { ModelName: not null } job && count > 0 && options.ModelMix > 0 && options.Expression > 0) {
                        LocalHint.IsVisible = false;
                        using var cancel = new CancellationTokenSource();
                        previewCancel = cancel;
                        int index = previewIndex;
                        PreviewLabel.Text = ThemeManager.GetString("smartpitch.model.wait");
                        try {
                            await Task.Delay(85, cancel.Token);
                            preview = await Task.Run(() => job.Preview(options, index, cancel.Token), cancel.Token);
                            if (cancel.IsCancellationRequested) return;
                            if (preview is { UsedDiffSinger: false }) ModelHint.Text = ThemeManager.GetString("smartpitch.model.local");
                        } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
                            return;
                        } catch (Exception error) {
                            if (!cancel.IsCancellationRequested) ShowStatus(error.Message);
                            return;
                        } finally {
                            if (previewCancel == cancel) previewCancel = null;
                        }
                    } else {
                        preview = previewJob?.Preview(options, previewIndex);
                    }
                    label = preview == null ? ThemeManager.GetString(live ? "livepitch.preview.empty" : previewJob?.PreviewCount(true) > 0
                            ? "smartpitch.preview.protected" : "smartpitch.preview.empty")
                        : string.Format(ThemeManager.GetString(live ? "livepitch.preview.note" :
                            preview.Excerpt ? "smartpitch.preview.excerpt" : "smartpitch.preview.note"), preview.NoteIndex + 1)
                            + (live && preview.Excerpt ? " …" : "");
                } catch (ArgumentException error) {
                    label = error.Message;
                }
            }
            PreviewLabel.Text = label;
            NextNote.IsVisible = count > 1;
            PeakLabel.Text = preview == null ? "" : string.Format(ThemeManager.GetString("smartpitch.preview.peak"), preview.PeakCents);
            PreviewPlot.Preview = preview;
            PreviewPlot.IsVisible = preview != null;
        }

        private async void OnGenerate(object? sender, RoutedEventArgs e) {
            if (active != null) return;
            var settings = tension ? null : ReadSettings();
            if (live) {
                LiveSettings = settings;
                Close(true);
                return;
            }
            if (!tension && settings == null) {
                ShowStatus(ThemeManager.GetString("smartpitch.seed.invalid"));
                Seed.Focus();
                return;
            }
            previewCancel?.Cancel();
            using var cancel = new CancellationTokenSource();
            active = cancel;
            Status.IsVisible = false;
            VersionPanel.IsEnabled = NextNote.IsEnabled = PitchSettings.IsEnabled = GenerateButton.IsEnabled = false;
            PitchProgress.Value = 0;
            GenerationProgress.IsVisible = true;
            try {
                var progress = new Progress<int>(value => { if (!cancel.IsCancellationRequested && ReferenceEquals(active, cancel)) PitchProgress.Value = value; });
                Core.Assistant.AssistantToolResult result;
                int generated;
                if (tension) {
                    var job = tensionJob ?? new SmartTension(project, part, notes);
                    var options = ReadTension();
                    var curve = await Task.Run(() => job.Generate(options, cancel.Token, progress), cancel.Token);
                    cancel.Token.ThrowIfCancellationRequested();
                    result = curve.Apply();
                    generated = curve.GeneratedNotes;
                } else {
                    var job = previewJob?.WithSettings(settings!) ?? SmartPitch.Prepare(project, part, notes, settings!);
                    var pitch = await Task.Run(() => job.Generate(cancel.Token, progress), cancel.Token);
                    cancel.Token.ThrowIfCancellationRequested();
                    result = pitch.Apply();
                    generated = pitch.GeneratedNotes;
                }
                if (result.Ok && generated > 0) { Close(true); return; }
                if (!result.Ok) {
                    previewJob = null;
                    tensionJob = null;
                    active = null;
                    RefreshPreview();
                }
                ShowStatus(result.Summary);
            } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            } catch (Exception error) {
                if (!cancel.IsCancellationRequested) ShowStatus(error.Message);
            } finally {
                active = null;
                if (IsVisible) {
                    GenerationProgress.IsVisible = false;
                    VersionPanel.IsEnabled = NextNote.IsEnabled = PitchSettings.IsEnabled = true;
                    GenerateButton.IsEnabled = !tension || PreviewPlot.IsVisible && TensionStrength.Value > 0;
                }
            }
        }

        private void ShowStatus(string message) {
            Status.Text = message;
            Status.IsVisible = true;
            Status.BringIntoView();
        }
    }
}
