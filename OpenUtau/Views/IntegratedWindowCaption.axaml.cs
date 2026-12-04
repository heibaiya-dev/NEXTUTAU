using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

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
