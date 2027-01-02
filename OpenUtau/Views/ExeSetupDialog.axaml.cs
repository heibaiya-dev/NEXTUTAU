using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Classic;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class ExeSetupDialog : Window {
        public ExeSetupDialog() {
            InitializeComponent();
        }

        void InstallAsRenderer(object? sender, RoutedEventArgs args) => Install(ExeType.renderer);
        void InstallAsResampler(object? sender, RoutedEventArgs args) => Install(ExeType.resampler);
        void InstallAsWavtool(object? sender, RoutedEventArgs args) => Install(ExeType.wavtool);
        void OnCancel(object? sender, RoutedEventArgs args) => Close();

        void Install(ExeType role) {
            if (DataContext is not ExeSetupViewModel viewModel) {
                return;
            }
            try {
                ExeInstaller.Install(viewModel.FilePath, role);
            } catch (Exception e) {
                Log.Error(e, "Failed to install {File} as {Role}", viewModel.FilePath, role);
                string reason = e is BadImageFormatException && viewModel.IsSharedLibrary && OS.IsWindows()
                    ? ExeSetupViewModel.WindowsLibraryRequirement : e.Message;
                _ = MessageBox.ShowError(this, e, $"{ThemeManager.GetString("exesetup.failed")}\n{reason}");
                return;
            }
            var message = string.Format(ThemeManager.GetString("exesetup.installed"), Path.GetFileName(viewModel.FilePath));
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, message, autoClearSeconds: 3));
            Close();
        }
    }
}
