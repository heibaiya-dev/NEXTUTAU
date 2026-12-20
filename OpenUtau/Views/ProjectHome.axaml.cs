using System;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OpenUtau.App.Views {
    public partial class ProjectHome : UserControl {
        public event EventHandler<RoutedEventArgs>? NewRequested;
        public event EventHandler<RoutedEventArgs>? OpenRequested;
        public event EventHandler<RoutedEventArgs>? RecoveryRequested;

        public ProjectHome() {
            InitializeComponent();
            LibraryNav.SelectionChanged += (_, _) => {
                if (HubNav.IsSelected) SingerHubHost.Content ??= new SingerHubPane();
            };
            SizeChanged += (_, e) => LayoutRoot.Classes.Set("compact", e.NewSize.Width < 680);
        }

        void RequestNew(object? sender, RoutedEventArgs e) => NewRequested?.Invoke(this, e);
        void RequestOpen(object? sender, RoutedEventArgs e) => OpenRequested?.Invoke(this, e);
        void RequestRecovery(object? sender, RoutedEventArgs e) => RecoveryRequested?.Invoke(this, e);
    }
}
