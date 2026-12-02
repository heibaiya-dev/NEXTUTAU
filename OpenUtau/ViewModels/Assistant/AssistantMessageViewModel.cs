using System.Collections.ObjectModel;
using System.Linq;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    public enum AssistantMessageKind { User, Assistant, Thinking, Notice, Error }

    public sealed class AssistantMessageViewModel : ViewModelBase {
        string text;
        bool isExpanded;
        AssistantMessageViewModel(AssistantMessageKind kind, string text) { Kind = kind; this.text = text; }
        public static AssistantMessageViewModel User(string text) => new(AssistantMessageKind.User, text);
        public static AssistantMessageViewModel Assistant(string text) => new(AssistantMessageKind.Assistant, text);
        public static AssistantMessageViewModel Thinking() => new(AssistantMessageKind.Thinking, "");
        public static AssistantMessageViewModel Notice(string text, string? diagnostic = null) => new(AssistantMessageKind.Notice, text) { Diagnostic = diagnostic };
        public static AssistantMessageViewModel Error(string text, string? diagnostic = null) => new(AssistantMessageKind.Error, text) { Diagnostic = diagnostic };
        public string? Diagnostic { get; private init; }
        public bool HasErrorDetail => IsError && HasDiagnostic;
        public bool HasResultDetail => !IsError && HasDiagnostic;
        public bool HasDiagnostic => !string.IsNullOrEmpty(Diagnostic);
        public AssistantMessageKind Kind { get; }
        public bool IsUser => Kind == AssistantMessageKind.User;
        public bool IsAssistant => Kind == AssistantMessageKind.Assistant;
        public bool IsThinking => Kind == AssistantMessageKind.Thinking;
        public bool IsError => Kind == AssistantMessageKind.Error;
        public bool IsNotice => IsError || Kind == AssistantMessageKind.Notice;
        public string Text { get => text; private set { this.RaiseAndSetIfChanged(ref text, value); this.RaisePropertyChanged(nameof(HasText)); } }
        public bool HasText => Text.Length != 0;
        public void AppendText(string delta) => Text += delta;
        public void Complete(string final) => Text = final;
        public bool IsExpanded { get => isExpanded; set => this.RaiseAndSetIfChanged(ref isExpanded, value); }
        public ObservableCollection<AssistantStepViewModel> Steps { get; } = new();
        public bool HasSteps => Steps.Count != 0;
        public bool IsPending => Steps.Any(step => step.IsPending);
        public string StepCountText {
            get {
                int failed = Steps.Count(step => !step.IsPending && !step.Ok);
                return $"工具调用 {Steps.Count}" + (failed == 0 ? "" : $" · {failed} 失败");
            }
        }
        public void AddToolStart(string id, string name) {
            Steps.Add(new AssistantStepViewModel(id, name));
            NotifySteps();
        }
        public void AddToolResult(string id, string observation, bool ok) {
            var step = Steps.LastOrDefault(item => item.Id == id && item.IsPending);
            if (step == null) Steps.Add(step = new AssistantStepViewModel(id, "工具结果"));
            step.Complete(observation, ok);
            if (!ok) IsExpanded = true;
            NotifySteps();
        }
        void NotifySteps() {
            this.RaisePropertyChanged(nameof(HasSteps));
            this.RaisePropertyChanged(nameof(IsPending));
            this.RaisePropertyChanged(nameof(StepCountText));
        }
    }

    public sealed class AssistantStepViewModel : ViewModelBase {
        string summary = "正在执行…";
        bool ok;
        bool pending = true;
        public AssistantStepViewModel(string id, string name) { Id = id; Label = name; }
        public string Id { get; }
        public string Label { get; }
        public string Summary { get => summary; private set => this.RaiseAndSetIfChanged(ref summary, value); }
        public bool Ok { get => ok; private set => this.RaiseAndSetIfChanged(ref ok, value); }
        public bool IsPending { get => pending; private set => this.RaiseAndSetIfChanged(ref pending, value); }
        public bool IsFailed => !IsPending && !Ok;
        public string Glyph => IsPending ? "⋯" : Ok ? "✓" : "×";
        public void Complete(string observation, bool success) {
            Summary = observation; Ok = success; IsPending = false;
            this.RaisePropertyChanged(nameof(Glyph)); this.RaisePropertyChanged(nameof(IsFailed));
        }
    }
}
