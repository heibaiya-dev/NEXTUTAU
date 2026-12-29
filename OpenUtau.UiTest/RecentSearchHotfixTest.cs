using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class RecentSearchHotfixTest {
        [Fact]
        public void LiveToggleFiltersOnlyRecentRowsAndRestoresTheOriginalList() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            using var vm = new MainWindowViewModel();
            var song = new RecentFileInfo(Path.Combine("Projects", "Harmony.ustx"));
            var take = new RecentFileInfo(Path.Combine("录音室", "Lead.ustx"));
            vm.RecentFiles.Clear();
            vm.RecentFiles.Add(song);
            vm.RecentFiles.Add(take);
            vm.TemplateFiles.Clear();
            vm.TemplateFiles.Add(song);
            var home = new ProjectHome { DataContext = vm };
            var window = new Window { Content = home, Width = 800, Height = 550 };
            try {
                window.Show();
                HeadlessUi.Flush();
                var search = home.FindControl<TextBox>("RecentSearch")!;
                var list = home.FindControl<ItemsControl>("RecentList")!;
                var empty = home.FindControl<TextBlock>("RecentSearchEmpty")!;
                var nav = home.FindControl<ListBox>("LibraryNav")!;
                Button VisibleFile() => Assert.Single(home.GetVisualDescendants().OfType<Button>(),
                    button => button.IsEffectivelyVisible && button.Classes.Contains("libraryFile"));
                Assert.False(search.IsEffectivelyVisible);
                Assert.Same(vm.RecentFiles, list.ItemsSource);

                home.SetRecentSearchEnabled(true);
                search.Text = "  hArMoNy  ";
                HeadlessUi.Flush();
                Assert.True(search.IsEffectivelyVisible);
                Assert.Equal((string?)home.FindResource("hotfix.recent.search"), search.PlaceholderText);
                Assert.Same(vm.OpenRecentCommand, VisibleFile().Command);
                Assert.Equal(song.PathName, VisibleFile().CommandParameter);
                search.Text = "录音室";
                HeadlessUi.Flush();
                Assert.Equal(take.PathName, VisibleFile().CommandParameter);
                Assert.Equal(new[] { song, take }, vm.RecentFiles.ToArray());

                search.Text = "demo";
                HeadlessUi.Flush();
                Assert.Empty(list.Items);
                Assert.True(empty.IsEffectivelyVisible);
                Assert.Equal((string?)home.FindResource("hotfix.recent.empty"), empty.Text);
                nav.SelectedIndex = 1;
                HeadlessUi.Flush();
                Assert.False(search.IsEffectivelyVisible);
                Assert.False(empty.IsEffectivelyVisible);
                Assert.Same(vm.OpenTemplateCommand, VisibleFile().Command);

                nav.SelectedIndex = 0;
                var demo = new RecentFileInfo("Demo.ustx");
                vm.RecentFiles.Add(demo);
                HeadlessUi.Flush();
                Assert.False(empty.IsEffectivelyVisible);
                Assert.Equal(demo.PathName, VisibleFile().CommandParameter);
                home.SetRecentSearchEnabled(false);
                Assert.False(search.IsVisible);
                Assert.True(string.IsNullOrEmpty(search.Text));
                Assert.Same(vm.RecentFiles, list.ItemsSource);
                home.SetRecentSearchEnabled(true);
                HeadlessUi.Flush();
                Assert.Equal(new[] { song, take, demo }, list.Items.Cast<RecentFileInfo>().ToArray());
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally { window.Close(); }
        });
    }
}
