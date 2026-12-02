using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    public partial class ReasoningEffortPopover : UserControl {
        readonly AssistantChatViewModel chat;
        Button? selection;
        string[] levels = Array.Empty<string>();
        bool loadingSlider;
        public event EventHandler? HideRequested;

        public ReasoningEffortPopover(AssistantChatViewModel chat) {
            this.chat = chat;
            InitializeComponent();
            DataContext = chat;
            EffortSlider.ValueChanged += (_, _) => UpdateSliderLabel();
            // Slider capture may mark release handled; save once the drag or keyboard adjustment ends.
            EffortSlider.AddHandler(PointerReleasedEvent, (_, _) => ApplyEffort(close: false), RoutingStrategies.Bubble, handledEventsToo: true);
            EffortSlider.AddHandler(KeyUpEvent, (_, e) => {
                if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
                    ApplyEffort(close: false);
            }, RoutingStrategies.Bubble, handledEventsToo: true);
            if (chat.CanChangeEffort) ShowEfforts(); else ShowModels();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            QueueFocus();
        }

        void QueueFocus() => Dispatcher.UIThread.Post(() => {
            Control target = chat.IsModelListOpen ? selection ?? BackToEffortButton : EffortSlider;
            if (target.IsEffectivelyVisible && target.Focus()) target.BringIntoView();
        }, DispatcherPriority.Input);

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.Key == Key.Escape) {
                if (chat.IsModelListOpen && chat.CanChangeEffort) { ShowEfforts(); QueueFocus(); }
                else HideRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            } else if (e.Key == Key.Enter && EffortSlider.IsFocused && ApplyEffortButton.IsEnabled) {
                ApplyEffort();
                e.Handled = true;
            } else base.OnKeyDown(e);
        }

        void OnModelListClick(object? sender, RoutedEventArgs e) { ShowModels(); QueueFocus(); }
        void OnBackToEffortClick(object? sender, RoutedEventArgs e) { ShowEfforts(); QueueFocus(); }

        void ShowEfforts() {
            chat.IsModelListOpen = false;
            selection = null;
            levels = chat.CurrentEfforts.ToArray();
            loadingSlider = true;
            EffortSlider.Maximum = levels.Length;
            EffortSlider.Value = chat.EffortIndex;
            EffortLastLabel.Text = levels.Length == 0 ? "" : AgentModelCatalog.EffortLabel(levels[^1]);
            ToolTip.SetTip(EffortLastLabel, EffortLastLabel.Text);
            loadingSlider = false;
            UpdateSliderLabel();
        }

        int SliderIndex => (int)Math.Round(EffortSlider.Value);
        void UpdateSliderLabel() {
            if (loadingSlider) return;
            int index = SliderIndex;
            string label = index <= 0 || index > levels.Length ? "默认" : AgentModelCatalog.EffortLabel(levels[index - 1]);
            EffortReadout.Text = label;
            ToolTip.SetTip(EffortReadout, label);
            AutomationProperties.SetHelpText(EffortSlider, $"{label} · 第 {index} 档，共 {levels.Length + 1} 档");
            ApplyEffortButton.IsEnabled = chat.CanChangeEffort && index != chat.EffortIndex;
        }

        void OnApplyEffortClick(object? sender, RoutedEventArgs e) => ApplyEffort();
        void ApplyEffort(bool close = true) {
            if (!ApplyEffortButton.IsEnabled) return;
            if (chat.CommitEffort(SliderIndex) && close) HideRequested?.Invoke(this, EventArgs.Empty);
            else ShowEfforts();
        }

        void ShowModels() {
            chat.IsModelListOpen = true;
            ModelItems.Children.Clear();
            selection = null;
            foreach (var group in chat.Models.GroupBy(model => model.ChannelId)) {
                var category = new TextBlock { Text = group.First().Provider, Margin = new Thickness(9, 6, 9, 1) };
                category.Classes.Add("pickerCaption");
                ModelItems.Children.Add(category);
                foreach (var model in group) {
                    var option = Row(model.Name, model.IsEnabled ? null : "不可用", model.IsSelected);
                    option.IsEnabled = model.IsEnabled;
                    ToolTip.SetTip(option, model.Name);
                    if (model.IsEnabled && (selection == null || model.IsSelected)) selection = option;
                    option.Click += (_, _) => {
                        if (chat.SelectModel(model.Id)) HideRequested?.Invoke(this, EventArgs.Empty);
                    };
                    ModelItems.Children.Add(option);
                }
            }
        }

        Button Row(string label, string? detail, bool selected) {
            var title = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            if (detail == null) row.Children.Add(title);
            else {
                var description = new TextBlock { Text = detail };
                description.Classes.Add("pickerCaption");
                row.Children.Add(new StackPanel { Spacing = 2, Children = { title, description } });
            }
            var check = new PathIcon { Width = 13, Height = 13, Opacity = selected ? 1 : 0, IsHitTestVisible = false };
            if (this.TryFindResource("AgentIconCheck", out var data) && data is Geometry geometry) check.Data = geometry;
            check.Classes.Add("pickerCheck");
            Grid.SetColumn(check, 1);
            row.Children.Add(check);
            var button = new Button { Content = row };
            button.Classes.Add("pickerRow");
            button.Classes.Set("selected", selected);
            AutomationProperties.SetName(button, selected ? label + "，已选中" : label);
            return button;
        }
    }
}
