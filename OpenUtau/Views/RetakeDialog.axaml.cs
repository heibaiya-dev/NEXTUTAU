using System;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views {
    /// <summary>只在点击重录后使用当前模型。关闭窗口会取消尚未写入的演唱方案。</summary>
    public partial class RetakeDialog : Window {
        readonly UProject project;
        readonly UVoicePart part;
        readonly UNote[] target;
        readonly Func<bool> current;
        CancellationTokenSource? active;
        public bool ChangedPitch { get; private set; }

        public RetakeDialog(UProject project, UVoicePart part, UNote[] target, bool whole, Func<bool> current) {
            this.project = project;
            this.part = part;
            this.target = target;
            this.current = current;
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
            ScopeLabel.Text = string.Format(ThemeManager.GetString(whole ? "smartpitch.scope.all" : "smartpitch.scope"),
                part.name, target.Length);
            WholePart.IsVisible = whole;
            WholePart.IsCheckedChanged += (_, _) => Refresh();
            Dimension.SelectionChanged += (_, _) => Refresh();
            Closing += (_, _) => active?.Cancel();
            Opened += (_, _) => {
                var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
                if (screen != null) MaxHeight = Math.Max(1, screen.WorkingArea.Height / screen.Scaling - 32);
            };
            Refresh();
        }

        void Refresh() {
            var model = AgentModelCatalog.Selected;
            ModelLabel.Text = model?.IsValid == true ? model.Name : ThemeManager.GetString("retake.missing");
            Generate.IsEnabled = active == null && model?.IsValid == true && Dimension.SelectedIndex >= 0
                && (!WholePart.IsVisible || WholePart.IsChecked == true);
            string key = ((RetakeDimension)Dimension.SelectedIndex).ToString().ToLowerInvariant();
            Description.Text = ThemeManager.GetString("retake." + key + ".hint");
        }

        void OnClose(object? sender, RoutedEventArgs e) => Close();

        async void OnGenerate(object? sender, RoutedEventArgs e) {
            if (!Generate.IsEnabled || active != null || !current()) return;
            using var cts = new CancellationTokenSource();
            active = cts;
            Generate.IsEnabled = Options.IsEnabled = false;
            Working.IsVisible = true;
            Status.IsVisible = false;
            var mode = (RetakeDimension)Dimension.SelectedIndex;
            try {
                var result = await PerformanceRetake.RequestAsync(project, part, target, mode, (int)Strength.Value,
                    ReplaceExisting.IsChecked == true, cts.Token, current);
                if (cts.IsCancellationRequested) return;
                Status.Text = result.Summary;
                if (result.Ok && result.Detail != null) {
                    using var data = System.Text.Json.JsonDocument.Parse(result.Detail);
                    ChangedPitch |= data.RootElement.GetProperty("pitch_notes").GetInt32() > 0;
                    if (data.RootElement.GetProperty("written").GetBoolean()) {
                        Dismiss.Content = ThemeManager.GetString("retake.done");
                        Generate.Content = ThemeManager.GetString("retake.again");
                    }
                }
            } catch (OperationCanceledException) when (cts.IsCancellationRequested) {
            } catch (ArgumentException error) {
                Status.Text = error.Message;
            } catch (Exception) {
                Status.Text = ThemeManager.GetString("retake.error");
            } finally {
                active = null;
                if (!cts.IsCancellationRequested) {
                    Working.IsVisible = false;
                    Status.IsVisible = Options.IsEnabled = true;
                    Refresh();
                    Status.BringIntoView();
                }
            }
        }
    }
}
