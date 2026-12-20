using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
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
        private int previewIndex;
        private bool changingPreset;

        public SmartPitchDialog(UProject project, UVoicePart part, IReadOnlyCollection<UNote> notes) {
            this.project = project;
            this.part = part;
            this.notes = notes;
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
            Seed.Text = SmartPitch.NewSeed().ToString(CultureInfo.InvariantCulture);
            ScopeLabel.Text = string.Format(ThemeManager.GetString(notes.Count == part.notes.Count
                ? "smartpitch.scope.all" : "smartpitch.scope"), part.name, notes.Count);
            foreach (var slider in new[] { Strength, Vibrato1, Vibrato2, TransitionStrength })
                slider.ValueChanged += (_, _) => RefreshPreview();
            Seed.TextChanged += (_, _) => RefreshPreview();
            Correction.IsCheckedChanged += (_, _) => RefreshPreview();
            ReplaceExisting.IsCheckedChanged += (_, _) => { previewIndex = 0; RefreshPreview(); };
            SetPreset(SmartPitchSettings.Natural);
            Opened += (_, _) => {
                var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
                if (screen != null) {
                    MaxHeight = Math.Min(MaxHeight, Math.Max(1, screen.WorkingArea.Height / screen.Scaling - 32));
                }
            };
            Closing += (_, _) => active?.Cancel();
        }

        private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

        private void OnShuffle(object? sender, RoutedEventArgs e) =>
            Seed.Text = SmartPitch.NewSeed().ToString(CultureInfo.InvariantCulture);

        private void OnNextPreview(object? sender, RoutedEventArgs e) {
            if (active != null) return;
            previewIndex++;
            RefreshPreview();
        }

        private void OnPreset(object? sender, RoutedEventArgs e) => SetPreset(
            sender == GentleButton ? SmartPitchSettings.Gentle :
            sender == StrongButton ? SmartPitchSettings.Strong : SmartPitchSettings.Natural);

        private void SetPreset(SmartPitchSettings preset) {
            changingPreset = true;
            Strength.Value = preset.Expression;
            Vibrato1.Value = preset.Vibrato1;
            Vibrato2.Value = preset.Vibrato2;
            TransitionStrength.Value = preset.Transition;
            changingPreset = false;
            RefreshPreview();
        }

        private SmartPitchSettings? ReadSettings() {
            if (!int.TryParse(Seed.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seed)) return null;
            return new SmartPitchSettings((int)Strength.Value, (int)Vibrato1.Value, (int)Vibrato2.Value,
                (int)TransitionStrength.Value, seed, Correction.IsChecked == true, ReplaceExisting.IsChecked == true);
        }

        private void RefreshPreview() {
            if (changingPreset || active != null) return;
            bool Matches(SmartPitchSettings p) => Strength.Value == p.Expression && Vibrato1.Value == p.Vibrato1
                && Vibrato2.Value == p.Vibrato2 && TransitionStrength.Value == p.Transition;
            GentleButton.Classes.Set("current", Matches(SmartPitchSettings.Gentle));
            NaturalButton.Classes.Set("current", Matches(SmartPitchSettings.Natural));
            StrongButton.Classes.Set("current", Matches(SmartPitchSettings.Strong));
            SmartPitchPreview? preview = null;
            int count = 0;
            var options = ReadSettings();
            string label;
            if (options == null) {
                label = ThemeManager.GetString("smartpitch.seed.invalid");
            } else {
                Status.IsVisible = false;
                try {
                    previewJob ??= SmartPitch.Prepare(project, part, notes, options);
                    PlaybackHint.Text = previewJob.PlaybackHint switch {
                        PitchPlaybackHint.Disconnected => ThemeManager.GetString("smartpitch.graph.disconnected"),
                        PitchPlaybackHint.Override => ThemeManager.GetString("smartpitch.graph.override"),
                        _ => "",
                    };
                    PlaybackHint.IsVisible = !string.IsNullOrEmpty(PlaybackHint.Text);
                    count = previewJob.PreviewCount(options.ReplaceExisting);
                    if (previewIndex >= count) previewIndex = 0;
                    preview = previewJob.Preview(options, previewIndex);
                    label = preview == null ? ThemeManager.GetString(previewJob.PreviewCount(true) > 0
                            ? "smartpitch.preview.protected" : "smartpitch.preview.empty")
                        : string.Format(ThemeManager.GetString(preview.Excerpt ? "smartpitch.preview.excerpt" : "smartpitch.preview.note"),
                            preview.NoteIndex + 1);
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
            var settings = ReadSettings();
            if (settings == null) {
                ShowStatus(ThemeManager.GetString("smartpitch.seed.invalid"));
                Seed.Focus();
                return;
            }
            using var cancel = new CancellationTokenSource();
            active = cancel;
            Status.IsVisible = false;
            NextNote.IsEnabled = PitchSettings.IsEnabled = GenerateButton.IsEnabled = false;
            PitchProgress.Value = 0;
            GenerationProgress.IsVisible = true;
            try {
                var job = previewJob?.WithSettings(settings) ?? SmartPitch.Prepare(project, part, notes, settings);
                var progress = new Progress<int>(value => { if (!cancel.IsCancellationRequested && ReferenceEquals(active, cancel)) PitchProgress.Value = value; });
                var pitch = await Task.Run(() => job.Generate(cancel.Token, progress), cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                var result = pitch.Apply();
                if (result.Ok && pitch.GeneratedNotes > 0) { Close(true); return; }
                if (!result.Ok) {
                    previewJob = null;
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
                    NextNote.IsEnabled = PitchSettings.IsEnabled = GenerateButton.IsEnabled = true;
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
