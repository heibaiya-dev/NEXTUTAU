using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using OpenUtau.Core.Assistant;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>
    /// 消息流里的一条气泡：用户指令，或助手一次「规划 + 执行」的结果。
    /// 助手消息带「已执行 N 步」与逐步的 ✓/✗ 明细，可以折叠展开。
    /// </summary>
    public sealed class AssistantMessageViewModel : ViewModelBase {
        string text;
        string? planText;
        bool isExpanded;
        bool isPending;
        bool isError;

        AssistantMessageViewModel(bool isUser, string text) {
            IsUser = isUser;
            this.text = text;
            TimeText = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
            // 助手气泡先以「进行中」出现，等 Complete/Fail 收尾。
            isPending = !isUser;
        }

        public static AssistantMessageViewModel User(string text) =>
            new AssistantMessageViewModel(true, text);

        public static AssistantMessageViewModel Assistant(string text) =>
            new AssistantMessageViewModel(false, text);

        public bool IsUser { get; }

        public bool IsAssistant => !IsUser;

        public string TimeText { get; }

        public ObservableCollection<AssistantStepViewModel> Steps { get; } =
            new ObservableCollection<AssistantStepViewModel>();

        public string Text {
            get => text;
            set => this.RaiseAndSetIfChanged(ref text, value);
        }

        /// <summary>计划摘要，例如「计划：调音量 / 加颤音」；没有多步计划时为空。</summary>
        public string? PlanText {
            get => planText;
            private set {
                planText = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(HasPlan));
            }
        }

        public bool HasPlan => !string.IsNullOrEmpty(planText);

        public bool HasSteps => Steps.Count > 0;

        /// <summary>「已执行 3 步」或「已执行 3 步 · 1 步失败」。</summary>
        public string StepCountText {
            get {
                if (Steps.Count == 0) {
                    return "没有可执行步骤";
                }
                int failed = Steps.Count(step => !step.Ok);
                return failed == 0
                    ? $"已执行 {Steps.Count} 步"
                    : $"已执行 {Steps.Count} 步 · {failed} 步失败";
            }
        }

        /// <summary>明细是否展开；出现失败步骤时自动展开。</summary>
        public bool IsExpanded {
            get => isExpanded;
            set => this.RaiseAndSetIfChanged(ref isExpanded, value);
        }

        /// <summary>还在执行中（显示不定长进度条）。</summary>
        public bool IsPending {
            get => isPending;
            private set => this.RaiseAndSetIfChanged(ref isPending, value);
        }

        public bool IsError {
            get => isError;
            private set => this.RaiseAndSetIfChanged(ref isError, value);
        }

        /// <summary>把规划器的计划写进气泡：一行摘要 + 保留每个步骤的顺序。</summary>
        public void SetPlan(AssistantPlan plan) {
            PlanText = "计划：" + string.Join(" / ", plan.Steps.Select(Describe));
        }

        /// <summary>追加一步执行结果。</summary>
        public void AddStep(AssistantStep step, AssistantToolResult result) {
            Steps.Add(new AssistantStepViewModel(step, result));
            this.RaisePropertyChanged(nameof(HasSteps));
            this.RaisePropertyChanged(nameof(StepCountText));
            if (!result.Ok) {
                IsExpanded = true;
            }
        }

        /// <summary>收尾：正常结束。</summary>
        public void Complete(string message) {
            Text = message;
            IsPending = false;
        }

        /// <summary>收尾：异常结束。</summary>
        public void Fail(string message) {
            Text = message;
            IsError = true;
            IsExpanded = true;
            IsPending = false;
        }

        static string Describe(AssistantStep step) =>
            string.IsNullOrWhiteSpace(step.Label) ? step.ToolName : step.Label;
    }

    /// <summary>一步工具调用的结果行：✓/✗ + 标签 + 摘要 + 可选明细。</summary>
    public sealed class AssistantStepViewModel {
        public AssistantStepViewModel(AssistantStep step, AssistantToolResult result) {
            Label = string.IsNullOrWhiteSpace(step.Label) ? step.ToolName : step.Label;
            ToolName = step.ToolName;
            Ok = result.Ok;
            Summary = result.Summary;
            Detail = result.Detail ?? string.Empty;
        }

        public string Label { get; }

        public string ToolName { get; }

        public string Summary { get; }

        public string Detail { get; }

        public bool HasDetail => Detail.Length > 0;

        public bool Ok { get; }

        public string Glyph => Ok ? "✓" : "✗";

        public string ToolTipText => string.IsNullOrEmpty(Detail) ? Summary : $"{Summary}\n{Detail}";
    }
}
