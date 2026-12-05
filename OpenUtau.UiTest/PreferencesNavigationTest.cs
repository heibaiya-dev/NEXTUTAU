using Avalonia.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class PreferencesNavigationTest {
        [Fact]
        public void HeadingAndPageFollowNavigation() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var window = new PreferencesDialog { DataContext = PianoRollViewModel.GetSharedPreferencesViewModel() };
            try {
                window.Show();
                HeadlessUi.Flush();
                var drawer = window.FindControl<ListBox>("DrawerList")!;
                var pages = window.FindControl<Carousel>("PageCarousel")!;
                Assert.Equal(0, drawer.SelectedIndex);
                void CheckPage() {
                    HeadlessUi.Flush();
                    Assert.Equal(drawer.SelectedIndex, pages.SelectedIndex);
                    var item = Assert.IsType<ListBoxItem>(drawer.SelectedItem);
                    var heading = window.FindControl<TextBlock>("PageHeading")!;
                    Assert.True(heading.IsEffectivelyVisible);
                    Assert.Equal(item.Content as string, heading.Text);
                }
                CheckPage();
                HeadlessUi.SaveScreenshot(window, "FluentPreferences");
                drawer.SelectedIndex = 1;
                CheckPage();
                Assert.True(window.FindControl<Button>("AgentModelsButton")!.IsEffectivelyVisible);
            } finally { window.Close(); }
        });
    }
}
