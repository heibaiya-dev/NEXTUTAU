using Avalonia.Controls;
using OpenUtau.App.Controls;
using Xunit;

namespace OpenUtau.UiTest {
    public class ToolActivityIndicatorTest {
        [Fact]
        public void SpinnerStopsWhenHiddenByItsParentOrCompleted() => HeadlessUi.Run(() => {
            var indicator = new ToolRunIndicator { Width = 14, Height = 14 };
            var group = new Border { Child = indicator };
            var window = new Window { Content = group };
            try {
                window.Show();
                HeadlessUi.Flush();
                Assert.Equal(ToolActivityMotion.Enabled, indicator.IsSpinnerActive);
                group.IsVisible = false;
                Assert.False(indicator.IsSpinnerActive);
                group.IsVisible = true;
                Assert.Equal(ToolActivityMotion.Enabled, indicator.IsSpinnerActive);
                indicator.IsVisible = false;
                Assert.False(indicator.IsSpinnerActive);
            } finally { window.Close(); }
        });
    }
}
