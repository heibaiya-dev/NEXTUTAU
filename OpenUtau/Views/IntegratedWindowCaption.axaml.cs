using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OpenUtau.Core;

namespace OpenUtau.App.Views;

public partial class IntegratedWindowCaption : UserControl {
    private Window? host;

    public IntegratedWindowCaption() => InitializeComponent();

    internal void Attach(Window window, Func<string>? getTitle = null, bool closeOnly = false) {
        if (!OperatingSystem.IsWindows()) return;
        host = window;
        WindowMinimizeButton.IsVisible = WindowMaximizeButton.IsVisible = !closeOnly;

        // Keep the native resize frame; the caption assigns Windows hit-test roles.
        window.WindowDecorations = WindowDecorations.BorderOnly;
        window.ExtendClientAreaToDecorationsHint = true;
        window.ExtendClientAreaTitleBarHeightHint = 34;
        Bitmap? captionIcon = null;
        if (AppReleaseVersion.IsAuroraBuild) {
            using var artwork = AssetLoader.Open(new Uri("avares://NEXTUTAU/Assets/aurora.png"));
            IntegratedWindowIcon.Source = captionIcon = new Bitmap(artwork);
        }

        var stateSubscription = window.GetObservable(Window.WindowStateProperty).Subscribe(state => {
            IsVisible = state != WindowState.FullScreen;
            bool maximized = state == WindowState.Maximized;
            WindowMaximizeGlyph.IsVisible = !maximized;
            WindowRestoreGlyph.IsVisible = maximized;
            WindowMaximizeButton.Classes.Set("maximized", maximized);
        });
        var titleSubscription = window.GetObservable(Window.TitleProperty).Subscribe(title => {
            IntegratedWindowTitle.Text = getTitle?.Invoke() ?? title;
            ToolTip.SetTip(WindowTitleDragArea, title);
        });
        window.Closed += (_, _) => {
            stateSubscription.Dispose();
            titleSubscription.Dispose();
            if (captionIcon != null) {
                IntegratedWindowIcon.Source = null;
                captionIcon.Dispose();
            }
            host = null;
        };
    }

    private void OnCaptionMinimize(object? sender, RoutedEventArgs e) {
        if (host != null) host.WindowState = WindowState.Minimized;
    }

    private void OnCaptionMaximize(object? sender, RoutedEventArgs e) {
        if (host != null) host.WindowState = host.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCaptionClose(object? sender, RoutedEventArgs e) => host?.Close();
}
