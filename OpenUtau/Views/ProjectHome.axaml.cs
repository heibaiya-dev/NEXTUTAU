using System;
using System.Linq;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;

namespace OpenUtau.App.Views {
    public partial class ProjectHome : UserControl {
        public event EventHandler<RoutedEventArgs>? NewRequested;
        public event EventHandler<RoutedEventArgs>? OpenRequested;
        public event EventHandler<RoutedEventArgs>? RecoveryRequested;

        bool recentSearchEnabled;
        IDisposable? recentChanges;

        public ProjectHome() {
            InitializeComponent();
            LibraryNav.SelectionChanged += (_, _) => {
                if (HubNav.IsSelected) SingerHubHost.Content ??= new SingerHubPane();
                UpdateRecentSearch();
            };
            DataContextChanged += (_, _) => UpdateRecentSearch();
            RecentSearch.TextChanging += (_, _) => FilterRecents();
            SizeChanged += (_, e) => LayoutRoot.Classes.Set("compact", e.NewSize.Width < 680);
        }

        public void SetRecentSearchEnabled(bool enabled) {
            if (recentSearchEnabled == enabled) return;
            recentSearchEnabled = enabled;
            if (!enabled) RecentSearch.Clear();
            UpdateRecentSearch();
        }

        void UpdateRecentSearch() {
            RecentSearch.IsVisible = recentSearchEnabled && RecentNav.IsSelected;
            recentChanges?.Dispose();
            recentChanges = RecentSearch.IsVisible && DataContext is MainWindowViewModel vm
                ? vm.RecentFiles.WeakSubscribe(_ => FilterRecents()) : null;
            FilterRecents();
        }

        void FilterRecents() {
            var files = (DataContext as MainWindowViewModel)?.RecentFiles;
            var query = RecentSearch.IsVisible ? RecentSearch.Text?.Trim() : null;
            // PathName includes the filename. Keep the original entries, order and open command.
            var matches = string.IsNullOrEmpty(query) ? null : files?.Where(file =>
                file.PathName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            RecentList.ItemsSource = matches == null ? files : matches;
            RecentSearchEmpty.IsVisible = files?.Count > 0 && matches?.Length == 0;
        }

        void RequestNew(object? sender, RoutedEventArgs e) => NewRequested?.Invoke(this, e);
        void RequestOpen(object? sender, RoutedEventArgs e) => OpenRequested?.Invoke(this, e);
        void RequestRecovery(object? sender, RoutedEventArgs e) => RecoveryRequested?.Invoke(this, e);
    }
}
