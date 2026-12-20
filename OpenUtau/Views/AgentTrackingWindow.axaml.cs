using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant;

namespace OpenUtau.App.Views {
    public partial class AgentTrackingWindow : Window {
        internal event Action? ArrangeRequested;

        public AgentTrackingWindow() {
            InitializeComponent();
            Caption.Attach(this, () => $"Agent · 已置顶{windowCount}");
            ShowActivity(null, 0);
        }

        string windowCount = string.Empty;
        internal void ShowActivity(AssistantPartActivity? activity, int count) {
            string actor = activity == null ? "追踪已开启" : activity.AgentId == "lead" ? "主智能体" : $"子智能体 · {activity.AgentName}";
            string target = activity == null ? "等待主、子智能体操作分片" :
                $"{(activity.IsEdit ? "编辑" : "查看")}  ·  轨道 {activity.Part.trackNo + 1}  ·  {activity.Part.DisplayName}";
            if (activity is { IsEdit: true, Notes.Count: > 0 }) target += $"  ·  {activity.Notes.Count} 个音符";
            windowCount = count == 0 ? string.Empty : $" · {count} 个卷帘";
            Title = activity == null ? "Agent · 追踪模式" : $"Agent · {actor}{windowCount}";
            Actor.Text = actor;
            Target.Text = target;
            ToolTip.SetTip(Actor, actor);
            ToolTip.SetTip(Target, target);
        }

        void ArrangeClicked(object? sender, RoutedEventArgs e) => ArrangeRequested?.Invoke();
        void DockClicked(object? sender, RoutedEventArgs e) => Close();
    }
}
