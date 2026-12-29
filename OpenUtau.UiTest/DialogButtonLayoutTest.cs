using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class DialogButtonLayoutTest {
        [Theory]
        [InlineData(1.0, false)]
        [InlineData(1.5, true)]
        [InlineData(2.0, true)]
        public void ChineseConfirmationButtonsFitTheirLabels(double scale, bool dark) => HeadlessUi.Run(() => {
            var dialog = new CreateDoubleVocalDialog();
            dialog.Resources["button.cancel"] = "\u53D6\u6D88";
            dialog.Resources["button.ok"] = "\u597D";
            dialog.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            dialog.SetRenderScaling(scale);
            try {
                dialog.Show();
                HeadlessUi.Flush();
                AssertLabelFits(Assert.IsType<Button>(dialog.FindControl<Button>("CancelButton")));
                AssertLabelFits(Assert.IsType<Button>(dialog.FindControl<Button>("OkButton")));
                if (scale == 1.5) HeadlessUi.SaveScreenshot(dialog, "DialogButtonsDark150");
            } finally { dialog.Close(); }
        });

        [Fact]
        public void MessageBoxWrapsActionsInNarrowWindows() => HeadlessUi.Run(() => {
            var dialog = new MessageBox { Width = 300, Height = 225, SizeToContent = SizeToContent.Manual };
            var buttons = Assert.IsAssignableFrom<Panel>(dialog.FindControl<Panel>("Buttons"));
            var actions = new[] { new Button { Content = "Open the download page" },
                new Button { Content = "Open the extension package manager" }, new Button { Content = "Cancel" } };
            buttons.Children.AddRange(actions);
            try {
                dialog.Show();
                HeadlessUi.Flush();
                Assert.True(actions.Select(button => button.Bounds.Top).Distinct().Count() > 1);
                foreach (var button in actions) {
                    Assert.True(button.Bounds.Right <= buttons.Bounds.Width + 1);
                    Assert.True(button.Bounds.Bottom <= buttons.Bounds.Height + 1);
                    AssertLabelFits(button);
                }
            } finally { dialog.Close(); }
        });

        [Fact]
        public void ExpandedRenderErrorKeepsActionsOutsideTheScrollArea() => HeadlessUi.Run(() => {
            var owner = new Window();
            try {
                owner.Show();
                var trace = string.Concat(Enumerable.Repeat("Phoneme n みG3 is unsupported.\n", 1000));
                var result = MessageBox.Show(owner, "渲染失败", "错误", MessageBox.MessageBoxButtons.OkCopy, trace);
                var dialog = Assert.Single(owner.OwnedWindows.OfType<MessageBox>());
                dialog.SizeToContent = SizeToContent.Manual;
                dialog.Width = 500;
                dialog.Height = 320;
                dialog.SetRenderScaling(1.5);
                HeadlessUi.Flush();
                var expander = Assert.Single(dialog.GetVisualDescendants().OfType<Expander>());
                expander.IsExpanded = true;
                HeadlessUi.Flush();
                var scroll = dialog.FindControl<ScrollViewer>("MessageScroll")!;
                var buttons = dialog.FindControl<WrapPanel>("Buttons")!;
                Assert.True(scroll.Bounds.Bottom <= buttons.Bounds.Top + 1);
                Assert.True(buttons.Bounds.Bottom <= dialog.ClientSize.Height + 1);
                var actions = buttons.Children.OfType<Button>().ToArray();
                Assert.Equal(2, actions.Length);
                Assert.All(actions, button => Assert.True(button.Bounds.Height > 0));
                actions[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.True(result.IsCompletedSuccessfully);
                Assert.Empty(owner.OwnedWindows);
            } finally { owner.Close(); }
        });

        static void AssertLabelFits(Button button) {
            var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
            var label = Assert.IsAssignableFrom<TextBlock>(presenter.Child);
            var probe = new TextBlock { Text = label.Text, FontSize = label.FontSize, FontFamily = label.FontFamily,
                FontWeight = label.FontWeight, FontStyle = label.FontStyle, TextWrapping = label.TextWrapping };
            var space = new Size(presenter.Bounds.Width - presenter.Padding.Left - presenter.Padding.Right
                - presenter.BorderThickness.Left - presenter.BorderThickness.Right,
                presenter.Bounds.Height - presenter.Padding.Top - presenter.Padding.Bottom
                - presenter.BorderThickness.Top - presenter.BorderThickness.Bottom);
            probe.Measure(new Size(label.Bounds.Width, double.PositiveInfinity));
            Assert.True(space.Height + 0.75 >= probe.DesiredSize.Height,
                $"'{label.Text}' needs {probe.DesiredSize.Height:F1} DIPs, but the button has {space.Height:F1} for text.");
            Assert.True(space.Width + 0.75 >= label.Bounds.Width);
        }
    }
}
