using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.Performance;
using OpenUtau.Core.DiffSinger;
using Serilog;

namespace OpenUtau.App.Views {
    /// <summary>
    /// Hosts the shared picker with the title, explanation and commit actions that the
    /// control intentionally does not own.
    /// </summary>
    public partial class PerformancePickerDialog : Window {
        readonly bool dismissOnCancel;
        bool dismissed;

        public bool Applied { get; private set; }

        public PerformancePickerDialog() : this(false) { }

        public PerformancePickerDialog(bool onboarding) {
            dismissOnCancel = onboarding;
            InitializeComponent();
            Title = PerformanceUiText.DialogTitle;
            TitleText.Text = PerformanceUiText.DialogTitle;
            HintText.Text = PerformanceUiText.DialogHint;
            ApplyButton.Content = PerformanceUiText.Apply;
            CancelButton.Content = PerformanceUiText.Cancel;
            SkipButton.Content = PerformanceUiText.Skip;
            SkipButton.IsVisible = onboarding;
            CancelButton.IsVisible = !onboarding;
            Picker.Level = PerformanceProfile.Level;
            Opened += (_, _) => {
                var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
                if (screen != null) MaxHeight = Math.Max(MinHeight, screen.WorkingArea.Height / screen.Scaling - 32);
            };
        }

        void OnApply(object? sender, RoutedEventArgs e) {
            try {
                PerformancePickerCoordinator.Apply(Picker);
                Applied = true;
                Close();
            } catch (Exception error) {
                Log.Warning(error, "Could not apply the selected performance profile.");
            }
        }

        void OnSkip(object? sender, RoutedEventArgs e) {
            DismissAndClose();
        }

        void OnCancel(object? sender, RoutedEventArgs e) {
            DismissAndClose();
        }

        void DismissAndClose() {
            if (dismissOnCancel) {
                DismissProfile();
            }
            Close();
        }

        void DismissProfile() {
            if (dismissed) {
                return;
            }
            dismissed = true;
            try {
                PerformanceProfile.Dismiss();
            } catch (Exception error) {
                Log.Warning(error, "Could not dismiss the performance profile prompt.");
            }
        }

        protected override void OnClosed(EventArgs e) {
            if (!Applied && dismissOnCancel) {
                DismissProfile();
            }
            base.OnClosed(e);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.Key == Key.Escape) {
                DismissAndClose();
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }
    }
}
