using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    /// <summary>可独立于模型或音高版本编辑的演唱控制。关闭窗口直接丢弃草稿。</summary>
    public partial class SingingDialog : Window {
        private readonly Func<bool> current;
        private readonly SingingSession? session;

        public SingingDialog(UProject project, UVoicePart part, UNote[] notes, bool wholePart, Func<bool> current) {
            this.current = current;
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
            ScopeLabel.Text = string.Format(ThemeManager.GetString(wholePart ? "smartpitch.scope.all" : "smartpitch.scope"),
                part.name, notes.Length);
            try {
                bool chinese = Preferences.Default.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
                session = new SingingSession(project, part, notes, chinese);
                ControlsEditor.Session = session;
                session.Changed += UpdateStatus;
                UpdateStatus();
            } catch (ArgumentException error) {
                ShowError(error.Message);
            }
            Opened += (_, _) => {
                var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
                if (screen != null) MaxHeight = Math.Max(1, screen.WorkingArea.Height / screen.Scaling - 32);
            };
            Closed += (_, _) => {
                if (session != null) session.Changed -= UpdateStatus;
                ControlsEditor.Session = null;
            };
        }

        private void UpdateStatus() {
            if (session == null) return;
            ApplySinging.IsEnabled = session.HasChanges;
            Changes.Text = session.HasChanges ? string.Format(ThemeManager.GetString("singing.edited"), session.ChangedNotes)
                : ThemeManager.GetString("singing.draft");
        }

        private void OnDismiss(object? sender, RoutedEventArgs e) => Close(false);

        private void OnApply(object? sender, RoutedEventArgs e) {
            if (session?.HasChanges != true) return;
            if (!current()) {
                ShowError(ThemeManager.GetString("singing.stale"));
                return;
            }
            var result = session.Apply();
            if (!result.Ok) ShowError(result.Summary);
            else Close(true);
        }

        private void ShowError(string text) {
            Status.Text = text;
            Status.IsVisible = true;
            ApplySinging.IsEnabled = false;
        }
    }
}
