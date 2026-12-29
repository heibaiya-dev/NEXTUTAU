using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Editing;

namespace OpenUtau.App.Controls {
    public partial class LivePitchSettingsButton : UserControl {
        public LivePitchSettingsButton() {
            InitializeComponent();
            // 横栏末端留给固定的窗口按钮；文字放不下时保留完整图标与工具提示。
            EffectiveViewportChanged += (_, e) => {
                if (this.FindAncestorOfType<PianoRollTopBarViewToggles>() != null)
                    Classes.Set("compact", e.EffectiveViewport.Right < 152);
            };
        }

        private async void OnOpenSettings(object? sender, RoutedEventArgs e) {
            if (DataContext is not PianoRollViewModel roll || TopLevel.GetTopLevel(this) is not Window owner) return;
            var vm = roll.NotesViewModel;
            if (vm.Part is not { } part || !vm.ClassicLivePitchEnabled) return;
            var project = vm.Project;
            var before = ClassicLivePitch.GetSettings(part);
            var dialog = new SmartPitchDialog(project, part, part.notes, live: true);
            if (!await dialog.ShowDialog<bool>(owner) || dialog.LiveSettings is not { } settings || before == settings) return;
            if (vm.Part == part && vm.Project == project && vm.ClassicLivePitchEnabled &&
                    ClassicLivePitch.IsEnabled(part) && ClassicLivePitch.GetSettings(part) == before) {
                vm.ChangeLivePitch(part, ClassicLivePitch.SetSettings(part, settings));
            }
        }
    }
}
