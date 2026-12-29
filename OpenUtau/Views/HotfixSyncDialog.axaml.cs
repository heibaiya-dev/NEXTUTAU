using System;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenUtau.Core;

namespace OpenUtau.App.Views {
    public partial class HotfixSyncDialog : Window {
        internal const int Threshold = 3;
        public HotfixSyncDialog() => InitializeComponent();

        internal void Report(int done, int total) {
            Transfer.Maximum = total;
            Transfer.Value = Math.Max(Transfer.Value, done);
            Count.Text = $"{Transfer.Value} / {total}";
        }

        internal void Finish(bool failed) {
            if (!IsVisible) return;
            Status.Text = ThemeManager.GetString(failed ? "hotfix.partial" : "hotfix.done");
            DispatcherTimer.RunOnce(() => { if (IsVisible) Close(); }, TimeSpan.FromSeconds(failed ? 4 : 1.5));
        }
    }
}
