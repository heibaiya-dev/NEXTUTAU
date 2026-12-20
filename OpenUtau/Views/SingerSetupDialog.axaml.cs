using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;

namespace OpenUtau.App.Views {
    public partial class SingerSetupDialog : Window {
        public SingerSetupDialog() {
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
            FluentMotion.RevealOnToggle(SettingsPanel, SettingsPanel, 0, -6);
            Opened += (_, _) => {
                var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
                if (screen != null) MaxHeight = Math.Max(1, screen.WorkingArea.Height / screen.Scaling - 32);
            };
            Closed += (_, _) => (DataContext as SingerSetupViewModel)?.CancelCheck();
        }

        async void InstallClicked(object? sender, RoutedEventArgs arg) {
            if (DataContext is not SingerSetupViewModel { CanInstall: true } viewModel) return;
            try {
                var installation = viewModel.Install();
                Close();
                await installation;
            } catch (Exception error) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(new MessageCustomizableException(
                    "Failed to install singer.", "<translate:singersetup.failed>", error)));
            }
        }
    }
}
