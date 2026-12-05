using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    public class ProjectHomeTest {
        [Theory]
        [InlineData(1080, "Light", false)]
        [InlineData(420, "Dark", true)]
        public void LibraryNavigationAndFileActionsSurviveResize(int width, string theme, bool compact) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var prefs = Preferences.Default;
            var original = (prefs.FollowSystemTheme, prefs.ThemeName);
            var window = new MainWindow { Width = width, Height = 620, WindowState = WindowState.Normal };
            try {
                prefs.FollowSystemTheme = false;
                prefs.ThemeName = theme;
                OpenUtau.App.App.SetTheme();
                var vm = Assert.IsType<MainWindowViewModel>(window.DataContext);
                vm.RecentFiles.Clear();
                vm.TemplateFiles.Clear();
                window.Show();
                HeadlessUi.Flush();
                var home = Assert.Single(window.GetVisualDescendants().OfType<ProjectHome>());
                var nav = home.FindControl<ListBox>("LibraryNav")!;
                Assert.Equal(compact, home.FindControl<Grid>("LayoutRoot")!.Classes.Contains("compact"));
                Assert.NotEmpty(home.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && t.Text == (string?)home.FindResource("welcome.recent.empty")));

                var file = new RecentFileInfo(System.IO.Path.Combine("Projects", "Harmony.ustx"));
                vm.RecentFiles.Add(file);
                vm.TemplateFiles.Add(file);
                HeadlessUi.Flush();
                Button VisibleFile() => Assert.Single(home.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("libraryFile")));
                Assert.Same(vm.OpenRecentCommand, VisibleFile().Command);
                Assert.Equal(file.PathName, VisibleFile().CommandParameter);
                Assert.Equal(file.Name, AutomationProperties.GetName(VisibleFile()));
                Assert.True(VisibleFile().Focus());
                HeadlessUi.SaveScreenshot(window, $"ProjectLibrary-{theme}");

                var recent = (ListBoxItem)nav.Items[0]!;
                Assert.True(recent.Focus());
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                HeadlessUi.Flush();
                Assert.Equal(1, nav.SelectedIndex);
                Assert.Same(vm.OpenTemplateCommand, VisibleFile().Command);
                nav.SelectedIndex = 2;
                HeadlessUi.Flush();
                Assert.True(Assert.Single(home.GetVisualDescendants().OfType<SingerHubPane>()).IsEffectivelyVisible);
                Assert.Equal(0, vm.Page);
            } finally {
                window.Close();
                (prefs.FollowSystemTheme, prefs.ThemeName) = original;
                OpenUtau.App.App.SetTheme();
            }
        });
    }
}
