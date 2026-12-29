using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenUtau.App.Views {
    public partial class SponsorThanksDialog : Window {
        public SponsorThanksDialog() => InitializeComponent();

        internal void FitToScreen(double width, double height) {
            Height = Math.Clamp(height - 40, 1, Height);
            Width = Math.Clamp(Math.Max(360, Height - 192), 1, Math.Max(1, width - 40));
            PortraitFrame.MaxHeight = Math.Max(140, Height - 232);
        }

        void MoveWindow(object? sender, PointerPressedEventArgs e) {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        }

        void Dismiss(object? sender, RoutedEventArgs e) => Close();
    }
}
