using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OpenUtau.App.Views {
    public partial class AudioSeparationDialog : Window {
        public AudioSeparationDialog() {
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
        }

        internal void Report((string File, double Fraction) value) {
            if (!IsVisible) return;
            SourceFile.Text = value.File;
            Percent.Text = value.Fraction.ToString("P0");
            Progress.Value = value.Fraction;
        }

        void OnCancel(object? sender, RoutedEventArgs args) => Close();
    }
}
