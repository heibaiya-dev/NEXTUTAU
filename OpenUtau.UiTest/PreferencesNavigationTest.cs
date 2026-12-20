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
                drawer.SelectedItem = window.FindControl<ListBoxItem>("PhonemizerExtensionItem")!;
                CheckPage();
                var extension = Assert.IsType<PhonemizerExtensionPage>(pages.SelectedItem);
                Assert.Equal(3, extension.FindControl<ComboBox>("ModeBox")!.ItemCount);
                Assert.True(extension.FindControl<ComboBox>("ModelBox")!.IsEffectivelyVisible);
                HeadlessUi.SaveScreenshot(window, "PhonemizerExtensionPreferences");
                drawer.SelectedItem = window.FindControl<ListBoxItem>("NuSingerItem")!;
                CheckPage();
                var nu = Assert.IsType<NuSingerPage>(pages.SelectedItem);
                Assert.True(nu.FindControl<Button>("AddMemberButton")!.IsEffectivelyVisible);
                Assert.True(nu.FindControl<Button>("ExportButton")!.IsEffectivelyVisible);
                HeadlessUi.SaveScreenshot(window, "NuSingerPreferences");
            } finally { window.Close(); }
        });
    }
}
