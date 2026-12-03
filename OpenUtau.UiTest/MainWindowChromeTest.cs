using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class MainWindowChromeTest {
        [Theory]
        [InlineData(1200, 1.0, 0)]
        [InlineData(620, 1.5, 1)]
        public void CaptionDoesNotOverlapToolsAndCanMaximizeRestore(int width, double scale, int transportRow) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var window = new MainWindow { Width = width, Height = 620 };
            window.WindowState = WindowState.Normal;
            window.SetRenderScaling(scale);
            try {
                window.Show();
                window.InitProject();
                var toolbar = Assert.IsType<Grid>(window.FindControl<Grid>("IntegratedToolbar"));
                var transport = Assert.IsType<Border>(window.FindControl<Border>("IntegratedTransport"));
                transport.IsVisible = true;
                HeadlessUi.Flush();
                Assert.True(toolbar.Bounds.Width > 0);
                Assert.Equal(transportRow, Grid.GetRow(transport));
                AssertOpaque(window.Background);
                if (!OperatingSystem.IsWindows()) {
                    Assert.Equal(WindowDecorations.Full, window.WindowDecorations);
                    return;
                }

                Assert.Equal(WindowDecorations.BorderOnly, window.WindowDecorations);
                Assert.True(window.ExtendClientAreaToDecorationsHint);
                var caption = Assert.IsType<IntegratedWindowCaption>(window.FindControl<IntegratedWindowCaption>("IntegratedWindowTitleBar"));
                var drag = Assert.IsType<Border>(caption.FindControl<Border>("WindowTitleDragArea"));
                var maximize = Assert.IsType<Button>(caption.FindControl<Button>("WindowMaximizeButton"));
                Assert.Equal(WindowDecorationsElementRole.TitleBar, WindowDecorationProperties.GetElementRole(drag));
                Assert.Equal(WindowDecorationsElementRole.MaximizeButton, WindowDecorationProperties.GetElementRole(maximize));
                Assert.True(drag.Bounds.Width >= 80);
                Assert.True(maximize.Bounds.Width >= 40);
                Assert.True(caption.Bounds.Bottom <= toolbar.Bounds.Top);
                var glyph = Assert.IsType<Path>(caption.FindControl<Path>("WindowMaximizeGlyph"));
                Assert.Equal(16, glyph.Bounds.Width);
                Assert.InRange(glyph.Data!.Bounds.Width, 8, 12);
                HeadlessUi.SaveScreenshot(window, $"IntegratedWindowChrome-{width}");

                // Headless does not dispatch Win32 non-client mouse messages. Check the command
                // path independently of the native hit-test role asserted above.
                maximize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.Equal(WindowState.Maximized, window.WindowState);
                Assert.True(maximize.Classes.Contains("maximized"));
                maximize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.Equal(WindowState.Normal, window.WindowState);

                window.WindowState = WindowState.FullScreen;
                HeadlessUi.Flush();
                Assert.False(caption.IsVisible);
                window.WindowState = WindowState.Normal;
                HeadlessUi.Flush();
                Assert.True(caption.IsVisible);
                Assert.False(maximize.Classes.Contains("maximized"));
            } finally { window.Close(); }
        });

        [Fact]
        public void DetachedPianoRollUsesSharedCaptionAndOpaqueTheme() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var roll = new PianoRoll(new PianoRollViewModel { PlaybackViewModel = new PlaybackViewModel() });
            var window = new PianoRollDetachedWindow(roll) { Width = 480, Height = 620, WindowState = WindowState.Normal };
            window.SetRenderScaling(1.5);
            try {
                window.Show();
                HeadlessUi.Flush();
                var caption = Assert.IsType<IntegratedWindowCaption>(window.FindControl<IntegratedWindowCaption>("IntegratedWindowTitleBar"));
                var editorCard = Assert.IsType<Border>(roll.FindControl<Border>("PianoRollMainBorder"));
                AssertOpaque(window.Background);
                AssertOpaque(editorCard.Background);

                if (!OperatingSystem.IsWindows()) {
                    Assert.False(caption.IsVisible);
                    Assert.Equal(WindowDecorations.Full, window.WindowDecorations);
                    return;
                }
                Assert.Equal(WindowDecorations.BorderOnly, window.WindowDecorations);
                window.Title = "Detached piano roll";
                var label = Assert.IsType<TextBlock>(caption.FindControl<TextBlock>("IntegratedWindowTitle"));
                Assert.Equal(window.Title, label.Text);
                var container = Assert.IsType<ContentControl>(window.FindControl<ContentControl>("PianoRollContainer"));
                Assert.True(caption.Bounds.Height >= 34);
                Assert.True(container.Bounds.Top >= caption.Bounds.Height);
                HeadlessUi.SaveScreenshot(window, "DetachedPianoRollChrome");
                var close = Assert.IsType<Button>(caption.FindControl<Button>("WindowCloseButton"));
                close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.False(window.IsVisible);
                Assert.Same(roll, container.Content);
            } finally { window.ForceClose(); }
        });

        private static void AssertOpaque(IBrush? background) {
            var brush = Assert.IsAssignableFrom<ISolidColorBrush>(background);
            Assert.Equal(byte.MaxValue, brush.Color.A);
            Assert.Equal(1, brush.Opacity);
        }
    }
}
