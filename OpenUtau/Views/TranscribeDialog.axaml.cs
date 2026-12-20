using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;

namespace OpenUtau.App.Views {
    public partial class TranscribeDialog : Window {
        public bool Confirmed { get; private set; }
        bool downloadingRmvpe;

        public TranscribeDialog() {
            InitializeComponent();
            OkButton.Content = ThemeManager.GetString("button.apply");
            CancelButton.Content = ThemeManager.GetString("button.cancel");
        }

        void OnOkClicked(object? sender, RoutedEventArgs e) {
            Confirmed = true;
            Close();
        }

        void OnCancelClicked(object? sender, RoutedEventArgs e) {
            Close();
        }

        async void DownloadAlgorithm(object? sender, RoutedEventArgs e) {
            if (DataContext is not TranscribeViewModel vm || sender is not Button { Tag: string id }) return;
            if (!await ModelResourcePrompt.EnsureAsync(this, [id]) || !IsVisible) return;
            vm.RefreshAlgorithms();
            vm.SelectedAlgorithm = id == "some" ? TranscribeAlgorithm.SOME : TranscribeAlgorithm.GAME;
        }

        void OnRmvpeRowPressed(object? sender, PointerPressedEventArgs e) {
            e.Handled = true;
            _ = HandleRmvpeRowClick();
        }

        async System.Threading.Tasks.Task HandleRmvpeRowClick() {
            var vm = DataContext as TranscribeViewModel;
            if (vm == null || downloadingRmvpe) {
                return;
            }
            if (!vm.RmvpeAvailable) {
                if (RmvpeCheck != null) {
                    RmvpeCheck.IsChecked = false;
                }
                downloadingRmvpe = true;
                try {
                    if (!await PackageInstallPrompt.DownloadForTranscriptionAsync(this, new[] { "rmvpe" })) return;
                    if (!vm.RefreshRmvpeAvailability()) {
                        await MessageBox.Show(this, "RMVPE 已下载，但未找到音高模型。", Title ?? "音频扒谱", MessageBox.MessageBoxButtons.Ok);
                        return;
                    }
                } finally {
                    downloadingRmvpe = false;
                }
            }
            var current = vm.PredictPitd;
            vm.PredictPitd = !current;
            if (RmvpeCheck != null) {
                RmvpeCheck.IsChecked = !current;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.Key == Key.Escape) {
                e.Handled = true;
                Close();
            } else if (e.Key == Key.Return) {
                var vm = DataContext as TranscribeViewModel;
                if (vm?.CanRun == true) {
                    e.Handled = true;
                    Confirmed = true;
                    Close();
                }
            } else {
                base.OnKeyDown(e);
            }
        }
    }
}
