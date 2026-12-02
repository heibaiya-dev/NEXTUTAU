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
        public event EventHandler? HideRequested;

        public ReasoningEffortPopover(AssistantChatViewModel chat) {
            this.chat = chat;
            InitializeComponent();
            DataContext = chat;
            if (chat.CanChangeEffort) ShowEfforts(); else ShowModels();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            QueueFocus();
        }

        void QueueFocus() => Dispatcher.UIThread.Post(() => {
            var target = selection ?? (chat.IsModelListOpen ? BackToEffortButton : ModelButton);
            if (target.IsEffectivelyVisible && target.Focus()) target.BringIntoView();
        }, DispatcherPriority.Input);

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.Key == Key.Escape) {
                if (chat.IsModelListOpen && chat.CanChangeEffort) { ShowEfforts(); QueueFocus(); }
                else HideRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            } else base.OnKeyDown(e);
        }

        void OnModelListClick(object? sender, RoutedEventArgs e) { ShowModels(); QueueFocus(); }
        void OnBackToEffortClick(object? sender, RoutedEventArgs e) { ShowEfforts(); QueueFocus(); }

        void ShowEfforts() {
            chat.IsModelListOpen = false;
            EffortItems.Children.Clear();
            selection = null;
            int current = chat.EffortIndex;
            var levels = chat.CurrentEfforts.ToArray();
            for (int i = 0; i <= levels.Length; i++) {
                int index = i;
                string? level = i == 0 ? null : levels[i - 1];
                var option = Row(level == null ? "跟随模型设置" : AgentModelCatalog.EffortLabel(level),
                    detail: null, selected: i == current);
                ToolTip.SetTip(option, level ?? "不单独覆盖该模型的默认思考强度");
                option.Click += (_, _) => {
                    if (chat.CommitEffort(index)) HideRequested?.Invoke(this, EventArgs.Empty);
                };
                if (i == current) selection = option;
                EffortItems.Children.Add(option);
            }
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
