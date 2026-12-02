using Avalonia.Controls;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class AssistantSearchSettingsUiTest {
        [Fact]
        public void SearchFieldsFollowTheSelectedModeAndProvider() {
            HeadlessUi.Run(() => {
                var dialog = new AssistantExtensionsDialog();
                try {
                    dialog.Show();
                    HeadlessUi.Flush();
                    var mode = Assert.IsType<ComboBox>(dialog.FindControl<ComboBox>("SearchModeBox"));
                    var provider = Assert.IsType<ComboBox>(dialog.FindControl<ComboBox>("SearchProviderBox"));
                    var custom = Assert.IsType<StackPanel>(dialog.FindControl<StackPanel>("SearchCustomPanel"));
                    var endpoint = Assert.IsType<Grid>(dialog.FindControl<Grid>("SearchEndpointRow"));
                    var keyPanel = Assert.IsType<StackPanel>(dialog.FindControl<StackPanel>("SearchKeyPanel"));

                    Assert.Equal(0, mode.SelectedIndex);
                    Assert.Equal(0, provider.SelectedIndex);
                    Assert.False(custom.IsVisible);

                    provider.SelectedIndex = 4;
                    HeadlessUi.Flush();
                    Assert.True(custom.IsVisible);
                    Assert.True(keyPanel.IsVisible);

                    mode.SelectedIndex = 1;
                    HeadlessUi.Flush();
                    Assert.True(endpoint.IsVisible);
                    Assert.False(custom.IsVisible);
                    Assert.False(keyPanel.IsVisible);
                } finally {
                    dialog.Close();
                }
            });
        }
    }
}
