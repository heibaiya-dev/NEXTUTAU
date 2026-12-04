using System;
using System.Threading;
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
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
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

        [Theory]
        [InlineData(1200, 1.0, false)]
        [InlineData(620, 1.5, true)]
        public void AssistantStaysBelowHeaderAndDoesNotMoveCaptionButtons(int width, double scale, bool overlay) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var window = new MainWindow { Width = width, Height = 640, WindowState = WindowState.Normal };
            window.SetRenderScaling(scale);
            try {
                window.Show();
                window.InitProject();
                ((MainWindowViewModel)window.DataContext!).Page = 1;
                HeadlessUi.Flush();
                var toolbar = Assert.IsType<Grid>(window.FindControl<Grid>("IntegratedToolbar"));
                var toggle = Assert.IsType<Button>(window.FindControl<Button>("AssistantToggleButton"));
                var assistant = Assert.IsType<AssistantSidebar>(window.FindControl<AssistantSidebar>("AssistantPanel"));
                var caption = Assert.IsType<IntegratedWindowCaption>(window.FindControl<IntegratedWindowCaption>("IntegratedWindowTitleBar"));
                var close = caption.FindControl<Button>("WindowCloseButton")!;
                var captionBefore = close.TranslatePoint(default, window);
                var toolbarBefore = toolbar.Bounds;

                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                try {
                    HeadlessUi.Flush();
                    Assert.True(assistant.IsVisible);
                    Assert.Equal(overlay ? 0 : 1, Grid.GetColumn(assistant));
                    Assert.Equal(overlay ? 2 : 1, Grid.GetColumnSpan(assistant));
                    Assert.Equal(toolbarBefore, toolbar.Bounds);
                    Point toolbarBottom = toolbar.TranslatePoint(new Point(0, toolbar.Bounds.Height), window)!.Value;
                    Point panelTop = assistant.TranslatePoint(default, window)!.Value;
                    Assert.True(panelTop.Y >= toolbarBottom.Y);

                    if (OperatingSystem.IsWindows()) {
                        Assert.True(caption.IsVisible);
                        Assert.NotNull(captionBefore);
                        Assert.Equal(captionBefore, close.TranslatePoint(default, window));
                        var headerRight = caption.TranslatePoint(new Point(caption.Bounds.Width, 0), window)!.Value.X;
                        var windowRight = window.ClientSize.Width - window.WindowDecorationMargin.Right;
                        Assert.Equal(windowRight, headerRight, 4);
                        Assert.Equal(headerRight, captionBefore.Value.X + close.Bounds.Width, 4);
                    }
                    Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return assistant.Opacity >= 0.999; }, TimeSpan.FromSeconds(3)));
                    HeadlessUi.SaveScreenshot(window, $"IntegratedWindowChrome-WithAssistant-{width}");
                } finally {
                    toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(SpinWait.SpinUntil(() => { HeadlessUi.Flush(); return !assistant.IsVisible; }, TimeSpan.FromSeconds(3)));
                }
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SpacePlaysAndPausesInsteadOfActivatingCaptionButtons(bool detached) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var doc = DocManager.Inst;
            var previous = doc.Project;
            var project = Core.Format.Ustx.Create();
            var part = new UVoicePart { trackNo = 0, position = 0, Duration = 1920 };
            part.notes.Add(project.CreateNote(60, 0, 480));
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var playback = PlaybackManager.Inst;
            playback.StopPlayback();
            PianoRoll? roll = detached ? new PianoRoll(new PianoRollViewModel { PlaybackViewModel = new PlaybackViewModel() }) : null;
            Window window = roll == null ? new MainWindow() : new PianoRollDetachedWindow(roll);
            try {
                window.WindowState = WindowState.Normal;
                window.Show();
                if (window is MainWindow main) {
                    main.InitProject();
                    ((MainWindowViewModel)main.DataContext!).Page = 1;
                } else {
                    roll!.InitializePianoRollWindowAsync();
                }
                doc.StartUndoGroup();
                doc.ExecuteCmd(new AddPartCommand(project, part));
                doc.EndUndoGroup();
                if (roll != null) doc.ExecuteCmd(new LoadPartNotification(part, project, 0));
                HeadlessUi.Flush();
                Assert.True(roll?.Focus() ?? window.Focus());

                if (OperatingSystem.IsWindows()) {
                    var caption = window.FindControl<IntegratedWindowCaption>("IntegratedWindowTitleBar")!;
                    foreach (var name in new[] { "WindowMinimizeButton", "WindowMaximizeButton", "WindowCloseButton" }) {
                        var button = caption.FindControl<Button>(name)!;
                        Assert.True(button.IsEffectivelyVisible);
                        Assert.False(button.Focus());
                    }
                }

                void PressSpace() {
                    window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                    window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                }
                Assert.False(playback.PlayingMaster);
                PressSpace();
                Assert.True(playback.PlayingMaster);
                PressSpace();
                Assert.False(playback.PlayingMaster);
                HeadlessUi.Flush();
                Assert.Equal(WindowState.Normal, window.WindowState);
                Assert.True(window.IsVisible);
            } finally {
                playback.CancelActiveRender();
                if (window is PianoRollDetachedWindow editor) editor.ForceClose();
                else window.Close();
                doc.ExecuteCmd(new LoadProjectNotification(previous ?? Core.Format.Ustx.Create()));
            }
        });

        private static void AssertOpaque(IBrush? background) {
            var brush = Assert.IsAssignableFrom<ISolidColorBrush>(background);
            Assert.Equal(byte.MaxValue, brush.Color.A);
            Assert.Equal(1, brush.Opacity);
        }
    }
}
