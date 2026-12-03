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

        public SmartPitchDialog(UProject project, UVoicePart part, IReadOnlyCollection<UNote> notes) {
            this.project = project;
            this.part = part;
            this.notes = notes;
            InitializeComponent();
            if (AppReleaseVersion.IsAuroraBuild) Icon = SplashWindow.LoadAuroraIcon();
            DialogCaption.Attach(this, closeOnly: true);
            Seed.Text = SmartPitch.NewSeed().ToString(CultureInfo.InvariantCulture);
            ScopeLabel.Text = string.Format(ThemeManager.GetString("smartpitch.scope"), part.name, notes.Count);
            Opened += (_, _) => {
                var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
                if (screen != null) {
                    MaxHeight = Math.Min(MaxHeight, Math.Max(1, screen.WorkingArea.Height / screen.Scaling - 32));
                }
            };
            Closing += (_, _) => active?.Cancel();
        }

        private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

        private async void OnGenerate(object? sender, RoutedEventArgs e) {
            if (active != null) return;
            if (!int.TryParse(Seed.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seed)) {
                ShowStatus(ThemeManager.GetString("smartpitch.seed.invalid"));
                Seed.Focus();
                return;
            }
            var settings = new SmartPitchSettings((int)Strength.Value, (int)Vibrato1.Value, (int)Vibrato2.Value,
                (int)TransitionStrength.Value, seed, Correction.IsChecked == true, ReplaceExisting.IsChecked == true);
            using var cancel = new CancellationTokenSource();
            active = cancel;
            Status.IsVisible = false;
            PitchSettings.IsEnabled = GenerateButton.IsEnabled = false;
            PitchProgress.Value = 0;
            GenerationProgress.IsVisible = true;
            try {
                var job = SmartPitch.Prepare(project, part, notes, settings);
                var progress = new Progress<int>(value => { if (!cancel.IsCancellationRequested && ReferenceEquals(active, cancel)) PitchProgress.Value = value; });
                var pitch = await Task.Run(() => job.Generate(cancel.Token, progress), cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                var result = pitch.Apply();
                if (result.Ok && pitch.GeneratedNotes > 0) { Close(true); return; }
                ShowStatus(result.Summary);
            } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            } catch (Exception error) {
                if (!cancel.IsCancellationRequested) ShowStatus(error.Message);
            } finally {
                active = null;
                if (IsVisible) {
                    GenerationProgress.IsVisible = false;
                    PitchSettings.IsEnabled = GenerateButton.IsEnabled = true;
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
