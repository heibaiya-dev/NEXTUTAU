using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>
    /// 「操作」页：一句中文 → 规划器链给出 <see cref="AssistantPlan"/> → 逐步调用
    /// <see cref="AssistantToolRegistry"/>。另外维护操作清单（按分类分组、可搜索、
    /// 点一下就用参数默认值执行）。
    /// <para>
    /// 线程：工具调用必须在 UI 线程（工具层自己会开 undo 组），所以这一页全部逻辑
    /// 都在 UI 线程上跑；只有规划器内部的 HTTP 规划会产生后台等待，await 后自然回到 UI 线程。
    /// </para>
    /// </summary>
    public sealed class AssistantChatViewModel : ViewModelBase {
        readonly List<AssistantToolSpec> allSpecs;
        // null 表示每轮按当前设置创建默认规划器；显式注入的规划器保留给调用方和测试。
        IAssistantPlanner? planner;
        AssistantContext context = AssistantContext.Empty;
        CancellationTokenSource? cancellation;
        string input = string.Empty;
        string statusText = string.Empty;
        string toolSearch = string.Empty;
        string toolCountText = string.Empty;
        string contextLine = "工程：未打开";
        string modelStatus = string.Empty;
        bool isModelConfigured;
        bool isRunning;
        bool showTools;
        string mascotState = "idle";

        public AssistantChatViewModel() {
            allSpecs = AssistantToolRegistry.Specs.ToList();
            SendCommand = ReactiveCommand.CreateFromTask(SendInputAsync);
            CancelCommand = ReactiveCommand.Create(Cancel);
            NewSessionCommand = ReactiveCommand.Create(NewSession);
            ApplyToolFilter();
            RefreshModelStatus();
        }

        /// <summary>消息流有变化（新消息 / 新步骤），视图据此自动滚到底部。</summary>
        public event EventHandler? ContentChanged;

        public ObservableCollection<AssistantMessageViewModel> Messages { get; } =
            new ObservableCollection<AssistantMessageViewModel>();

        /// <summary>操作清单：按 <see cref="AssistantToolCategory"/> 分组，随搜索词过滤。</summary>
        public ObservableCollection<AssistantToolGroupViewModel> ToolGroups { get; } =
            new ObservableCollection<AssistantToolGroupViewModel>();

        public ICommand SendCommand { get; }

        public ICommand CancelCommand { get; }

        public ICommand NewSessionCommand { get; }

        /// <summary>仅反映字段是否有效，不代表已经验证服务在线。</summary>
        public string ModelStatus {
            get => modelStatus;
            private set => this.RaiseAndSetIfChanged(ref modelStatus, value);
        }

        public bool IsModelConfigured {
            get => isModelConfigured;
            private set {
                if (isModelConfigured != value) {
                    this.RaiseAndSetIfChanged(ref isModelConfigured, value);
                    this.RaisePropertyChanged(nameof(ModelShortStatus));
                }
            }
        }

        public string ModelShortStatus => IsModelConfigured ? "模型已配置" : "配置模型 / API Key";

        /// <summary>关闭模型设置后刷新可绑定状态；不发起网络请求。</summary>
        public void RefreshModelStatus() {
            var configuration = AgentModelConfiguration.Current;
            IsModelConfigured = configuration.IsValid;
            ModelStatus = configuration.IsValid
                ? $"模型：{configuration.Model} · 已配置（未验证连接）"
                : configuration.ValidationError;
        }

        /// <summary>上下文条文案：「工程 X · 轨道 n · 选中 m 个音符」。</summary>
        public string ContextLine {
            get => contextLine;
            private set => this.RaiseAndSetIfChanged(ref contextLine, value);
        }

        public string Input {
            get => input;
            set => this.RaiseAndSetIfChanged(ref input, value);
        }

        public bool IsRunning {
            get => isRunning;
            private set {
                this.RaiseAndSetIfChanged(ref isRunning, value);
                this.RaisePropertyChanged(nameof(IsIdle));
            }
        }

        /// <summary>没有在跑（发送按钮的可见性用它，省掉取反绑定）。</summary>
        public bool IsIdle => !isRunning;

        /// <summary>吉祥物状态；终态保留到下一次执行，取消后恢复 idle。</summary>
        public string MascotState {
            get => mascotState;
            private set {
                if (mascotState == value) {
                    return;
                }
                this.RaiseAndSetIfChanged(ref mascotState, value);
                this.RaisePropertyChanged(nameof(IsMascotIdle));
                this.RaisePropertyChanged(nameof(IsMascotPlanning));
                this.RaisePropertyChanged(nameof(IsMascotTool));
                this.RaisePropertyChanged(nameof(IsMascotError));
                this.RaisePropertyChanged(nameof(IsMascotSuccess));
            }
        }

        public bool IsMascotIdle => MascotState == "idle";
        public bool IsMascotPlanning => MascotState == "planning";
        public bool IsMascotTool => MascotState == "tool";
        public bool IsMascotError => MascotState == "error";
        public bool IsMascotSuccess => MascotState == "success";

        /// <summary>执行状态（「计划：…」「第 2/3 步：…」）。</summary>
        public string StatusText {
            get => statusText;
            private set => this.RaiseAndSetIfChanged(ref statusText, value);
        }

        /// <summary>操作清单是否展开。</summary>
        public bool ShowTools {
            get => showTools;
            set => this.RaiseAndSetIfChanged(ref showTools, value);
        }

        public string ToolCountText {
            get => toolCountText;
            private set => this.RaiseAndSetIfChanged(ref toolCountText, value);
        }

        public string ToolSearch {
            get => toolSearch;
            set {
                string next = value ?? string.Empty;
                if (toolSearch == next) {
                    return;
                }
                toolSearch = next;
                this.RaisePropertyChanged();
                ApplyToolFilter();
            }
        }

        public bool IsEmpty => Messages.Count == 0;

        /// <summary>清空对话和草稿；运行时禁止重置，避免后台结果写入新会话。</summary>
        public void NewSession() {
            if (IsRunning) {
                return;
            }
            Messages.Clear();
            Input = string.Empty;
            StatusText = string.Empty;
            MascotState = "idle";
            this.RaisePropertyChanged(nameof(IsEmpty));
            NotifyContentChanged();
        }

        /// <summary>
        /// 刷新当前上下文：给工具层写入同一份快照，并更新上下文条。
        /// Lead 在打开侧栏 / 切换片段 / 选择变化时调用。
        /// </summary>
        public void UpdateContext(AssistantContext context) {
            this.context = context ?? AssistantContext.Empty;
            AssistantToolRegistry.Context = this.context;
            ContextLine = BuildContextLine(this.context);
        }

        /// <summary>替换规划器；传入 null 时恢复按当前设置创建的默认规划器。</summary>
        public void SetPlanner(IAssistantPlanner? planner) {
            this.planner = planner;
        }

        /// <summary>发送输入框里的内容（发送按钮 / 回车）。</summary>
        public async Task SendInputAsync() {
            string instruction = Input.Trim();
            if (instruction.Length == 0) {
                return;
            }
            // Preserve the draft when configuration or context blocks submission.
            if (IsRunning || !AgentModelConfiguration.Current.IsValid || MissingContext() != null) {
                await RunAsync(instruction);
                return;
            }
            Input = string.Empty;
            await RunAsync(instruction);
        }

        /// <summary>执行一条中文指令：规划 → 逐步执行 → 结果写进消息流。</summary>
        public async Task RunAsync(string instruction) {
            string text = instruction?.Trim() ?? string.Empty;
            if (text.Length == 0) {
                return;
            }
            if (IsRunning) {
                StatusText = "上一条指令还在执行，先等它跑完或点「取消」。";
                return;
            }
            RefreshModelStatus();
            var configuration = AgentModelConfiguration.Current;
            string? missing = configuration.IsValid ? MissingContext() : configuration.ValidationError;
            if (missing != null) {
                MascotState = "error";
                AddMessage(AssistantMessageViewModel.User(text));
                var hint = AssistantMessageViewModel.Assistant(missing);
                hint.Complete(missing);
                AddMessage(hint);
                return;
            }
            AddMessage(AssistantMessageViewModel.User(text));
            var reply = AssistantMessageViewModel.Assistant("正在理解这条指令…");
            AddMessage(reply);

            using var cts = new CancellationTokenSource();
            cancellation = cts;
            IsRunning = true;
            MascotState = "planning";
            StatusText = "正在生成执行计划…";
            try {
                if (planner == null) {
                    var runContext = context;
                    int failedCalls = 0;
                    using var model = new AgentModelClient(configuration);
                    var manager = SubAgentManager.Shared;
                    var delegatedIds = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
                    using var cancelDelegates = cts.Token.Register(() => {
                        foreach (var id in delegatedIds.Keys) {
                            manager.Cancel(id);
                        }
                    });
                    var teamSpecs = AgentTeamToolset.Specs.Where(spec =>
                        spec.Name == AgentTeamToolset.Spawn || spec.Name == AgentTeamToolset.List
                        || spec.Name == AgentTeamToolset.Send || spec.Name == AgentTeamToolset.Wait).ToArray();
                    var modelSpecs = allSpecs.Concat(teamSpecs).ToArray();
                    var conversation = new OperationConversation(
                        (history, token) => model.CompleteAsync(history, modelSpecs, token),
                        step => {
                            cts.Token.ThrowIfCancellationRequested();
                            var current = AgentModelConfiguration.Current;
                            if (!current.IsValid) {
                                RefreshModelStatus();
                                throw new InvalidOperationException(current.ValidationError);
                            }
                            StatusText = $"正在执行：{Describe(step)}";
                            MascotState = "tool";
                            using var scope = AssistantToolRegistryPort.Shared.PushContext(runContext);
                            return InvokeStep(step);
                        },
                        (step, result) => {
                            if (!result.Ok) failedCalls++;
                            reply.AddStep(step, result);
                            NotifyContentChanged();
                            MascotState = "planning";
                            StatusText = "正在根据操作结果继续…";
                        },
                        async (step, token) => {
                            string ReadString(string key) =>
                                step.Arguments.TryGetProperty(key, out var value)
                                && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                            if (step.ToolName == AgentTeamToolset.Spawn) {
                                try {
                                    var task = manager.SpawnFromMain(ReadString("prompt"),
                                        ReadString("name"), ReadString("role"));
                                    delegatedIds.TryAdd(task.Id, 0);
                                    if (token.IsCancellationRequested) {
                                        manager.Cancel(task.Id);
                                        token.ThrowIfCancellationRequested();
                                    }
                                    return AssistantToolResult.Success($"子代理已创建：{task.Id}，{task.Title}");
                                } catch (Exception error) when (error is ArgumentException || error is InvalidOperationException) {
                                    return AssistantToolResult.Failure(error.Message);
                                }
                            }
                            if (step.ToolName == AgentTeamToolset.List) {
                                var currentAgents = manager.ListAgents().Where(agent => delegatedIds.ContainsKey(agent.Id));
                                return AssistantToolResult.Success(JsonSerializer.Serialize(currentAgents));
                            }
                            if (step.ToolName == AgentTeamToolset.Send || step.ToolName == AgentTeamToolset.Wait) {
                                string id = ReadString(step.ToolName == AgentTeamToolset.Wait ? "id" : "target");
                                if (!delegatedIds.ContainsKey(id)) {
                                    return AssistantToolResult.Failure("只能操作本轮创建的子代理。");
                                }
                                if (step.ToolName == AgentTeamToolset.Send) {
                                    return AssistantToolResult.Success(manager.SendFromMain(id, ReadString("message")));
                                }
                                int seconds = step.Arguments.TryGetProperty("timeout_seconds", out var value)
                                    && value.TryGetInt32(out int requested) ? Math.Clamp(requested, 1, 120) : 30;
                                return AssistantToolResult.Success(await manager.WaitAsync(id, TimeSpan.FromSeconds(seconds), token));
                            }
                            token.ThrowIfCancellationRequested();
                            var current = AgentModelConfiguration.Current;
                            if (!current.IsValid) {
                                RefreshModelStatus();
                                throw new InvalidOperationException(current.ValidationError);
                            }
                            StatusText = $"正在执行：{Describe(step)}";
                            MascotState = "tool";
                            using var scope = AssistantToolRegistryPort.Shared.PushContext(runContext);
                            return InvokeStep(step);
                        });
                    string answer = await conversation.RunAsync(text, runContext, cts.Token);
                    MascotState = reply.Steps.Count == 0 ? "idle" : failedCalls == 0 ? "success" : "error";
                    reply.Complete(answer);
                    return;
                }
                var plan = await planner.PlanAsync(text, context, cts.Token);
                if (plan.Steps.Count == 0) {
                    // 空计划可能是回答，也可能是规划失败；没有明确结果可判定。
                    MascotState = "idle";
                    reply.Complete(plan.Summary);
                    return;
                }
                reply.SetPlan(plan);
                int index = 0;
                int failed = 0;
                foreach (var step in plan.Steps) {
                    cts.Token.ThrowIfCancellationRequested();
                    // 等待规划或上一操作期间，配置可能已被关闭或清除。
                    var current = AgentModelConfiguration.Current;
                    if (!current.IsValid) {
                        RefreshModelStatus();
                        MascotState = "error";
                        reply.Fail(current.ValidationError);
                        return;
                    }
                    index++;
                    StatusText = $"第 {index}/{plan.Steps.Count} 步：{Describe(step)}";
                    MascotState = "tool";
                    var result = InvokeStep(step);
                    if (!result.Ok) {
                        failed++;
                    }
                    reply.AddStep(step, result);
                    NotifyContentChanged();
                    // 让 UI 有机会刷新进度条与状态行。
                    await Task.Yield();
                }
                MascotState = failed == 0 ? "success" : "error";
                reply.Complete(failed == 0
                    ? $"已完成 {plan.Steps.Count} 步。"
                    : $"完成 {plan.Steps.Count} 步，其中 {failed} 步失败。");
            } catch (OperationCanceledException) when (cts.IsCancellationRequested) {
                MascotState = "idle";
                reply.Complete("已取消。");
            } catch (OperationCanceledException) {
                MascotState = "error";
                reply.Fail("模型请求超时或中断。");
            } catch (Exception e) {
                MascotState = "error";
                reply.Fail("执行失败：" + e.Message);
            } finally {
                cancellation = null;
                IsRunning = false;
                StatusText = string.Empty;
                NotifyContentChanged();
            }
        }

        /// <summary>取消正在执行的指令。</summary>
        public void Cancel() {
            if (cancellation == null) {
                return;
            }
            StatusText = "正在取消…";
            cancellation.Cancel();
        }

        /// <summary>按搜索词重建操作清单分组（只重建分组，不动消息流）。</summary>
        public void ApplyToolFilter() {
            string keyword = ToolSearch.Trim();
            ToolGroups.Clear();
            int matched = 0;
            foreach (var group in allSpecs.GroupBy(spec => spec.Category).OrderBy(group => group.Key)) {
                var items = group
                    .Where(spec => Matches(spec, keyword))
                    .Select(spec => new AssistantToolItemViewModel(spec, RunTool))
                    .ToList();
                if (items.Count == 0) {
                    continue;
                }
                matched += items.Count;
                ToolGroups.Add(new AssistantToolGroupViewModel(CategoryTitle(group.Key), items));
            }
            ToolCountText = keyword.Length == 0
                ? $"{allSpecs.Count} 个操作"
                : $"匹配 {matched} 个";
        }

        // 没有工程时规划与工具都没有落点，先把原因说清楚。
        // 没有选中片段不算阻塞：工程级操作（BPM、工程概况）不需要片段，
        // 需要音符的工具会自己回一条中文失败说明。
        string? MissingContext() {
            if (context.Project == null) {
                return "还没有打开工程。打开一个 .ustx 后我就能直接操作它。";
            }
            return null;
        }

        static string BuildContextLine(AssistantContext context) {
            if (context.Project == null) {
                return "工程：未打开 · 轨道 — · 选中 0 个音符";
            }
            string track = context.Part == null
                ? "—"
                : (context.Part.trackNo + 1).ToString(CultureInfo.InvariantCulture);
            return $"工程 {context.Project.name} · 轨道 {track} · 选中 {context.SelectedNotes.Count} 个音符";
        }

        static string Describe(AssistantStep step) =>
            string.IsNullOrWhiteSpace(step.Label) ? step.ToolName : step.Label;

        static bool Matches(AssistantToolSpec spec, string keyword) {
            if (keyword.Length == 0) {
                return true;
            }
            return spec.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || spec.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || spec.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        }

        static string CategoryTitle(AssistantToolCategory category) => category switch {
            AssistantToolCategory.Edit => "音符编辑",
            AssistantToolCategory.Tuning => "调教 / 声学参数",
            AssistantToolCategory.Mix => "混音 / 轨道电平",
            AssistantToolCategory.Track => "轨道管理",
            AssistantToolCategory.Project => "工程设置",
            AssistantToolCategory.Transcribe => "扒谱",
            _ => "其他",
        };

        // 工具调用必须在 UI 线程；这里所有调用都发生在 UI 线程上的 VM 代码里。
        static AssistantToolResult InvokeStep(AssistantStep step) {
            string json = step.Arguments.ValueKind == JsonValueKind.Undefined
                ? "{}"
                : step.Arguments.GetRawText();
            try {
                return AssistantToolRegistry.InvokeJson(step.ToolName, json);
            } catch (AssistantToolException e) {
                return AssistantToolResult.Failure(e.Message);
            } catch (Exception e) {
                return AssistantToolResult.Failure($"工具 {step.ToolName} 执行失败：{e.Message}");
            }
        }

        // 点操作清单里的一条：用参数默认值直接执行一步，结果同样进消息流。
        void RunTool(AssistantToolItemViewModel item) {
            if (IsRunning) {
                StatusText = "上一条指令还在执行，先等它跑完或点「取消」。";
                return;
            }
            RefreshModelStatus();
            var configuration = AgentModelConfiguration.Current;
            string? missing = configuration.IsValid ? MissingContext() : configuration.ValidationError;
            if (missing != null) {
                MascotState = "error";
                AddMessage(AssistantMessageViewModel.User($"执行操作：{item.Title}"));
                var hint = AssistantMessageViewModel.Assistant(missing);
                hint.Complete(missing);
                AddMessage(hint);
                return;
            }
            AddMessage(AssistantMessageViewModel.User($"执行操作：{item.Title}"));
            var reply = AssistantMessageViewModel.Assistant(item.Description);
            AddMessage(reply);
            IsRunning = true;
            MascotState = "tool";
            StatusText = $"正在执行：{item.Title}";
            try {
                var step = new AssistantStep(item.Name, ParseJson(item.DefaultArguments), item.Title);
                var result = InvokeStep(step);
                reply.AddStep(step, result);
                MascotState = result.Ok ? "success" : "error";
                reply.Complete(result.Ok ? result.Summary : "执行失败：" + result.Summary);
            } catch (Exception e) {
                MascotState = "error";
                reply.Fail("执行失败：" + e.Message);
            } finally {
                IsRunning = false;
                StatusText = string.Empty;
                NotifyContentChanged();
            }
        }

        /// <summary>按工具的 JSON Schema 生成一份「参数默认值」，供清单单项执行使用。</summary>
        internal static string BuildDefaultArguments(string? schemaJson) {
            if (string.IsNullOrWhiteSpace(schemaJson)) {
                return "{}";
            }
            try {
                using var document = JsonDocument.Parse(schemaJson);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("properties", out var properties)
                    || properties.ValueKind != JsonValueKind.Object) {
                    return "{}";
                }
                var arguments = new JsonObject();
                foreach (var property in properties.EnumerateObject()) {
                    arguments[property.Name] = BuildDefaultValue(property.Value);
                }
                return arguments.ToJsonString();
            } catch (JsonException) {
                return "{}";
            }
        }

        static JsonNode? BuildDefaultValue(JsonElement schema) {
            if (schema.ValueKind == JsonValueKind.Object
                && schema.TryGetProperty("default", out var declared)) {
                try {
                    return JsonNode.Parse(declared.GetRawText());
                } catch (JsonException) {
                    // schema 里的 default 不是合法 JSON，退回按类型取默认值。
                }
            }
            string? type = schema.ValueKind == JsonValueKind.Object
                && schema.TryGetProperty("type", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : null;
            return type switch {
                "integer" => JsonValue.Create(0),
                "number" => JsonValue.Create(0.0),
                "boolean" => JsonValue.Create(false),
                "array" => new JsonArray(),
                "object" => new JsonObject(),
                "string" => JsonValue.Create(string.Empty),
                _ => (JsonNode?)null,
            };
        }

        static JsonElement ParseJson(string json) {
            try {
                using var document = JsonDocument.Parse(
                    string.IsNullOrWhiteSpace(json) ? "{}" : json);
                return document.RootElement.Clone();
            } catch (JsonException) {
                using var empty = JsonDocument.Parse("{}");
                return empty.RootElement.Clone();
            }
        }

        void AddMessage(AssistantMessageViewModel message) {
            Messages.Add(message);
            this.RaisePropertyChanged(nameof(IsEmpty));
            NotifyContentChanged();
        }

        void NotifyContentChanged() => ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>操作清单的分组（一个 <see cref="AssistantToolCategory"/> 一组）。</summary>
    public sealed class AssistantToolGroupViewModel {
        public AssistantToolGroupViewModel(string title, IReadOnlyList<AssistantToolItemViewModel> items) {
            Title = title;
            Items = items;
        }

        public string Title { get; }

        public IReadOnlyList<AssistantToolItemViewModel> Items { get; }
    }

    /// <summary>操作清单里的一行：标题 + 说明，点一下就按默认参数执行。</summary>
    public sealed class AssistantToolItemViewModel {
        public AssistantToolItemViewModel(AssistantToolSpec spec, Action<AssistantToolItemViewModel> run) {
            Name = spec.Name;
            Title = spec.Title;
            Description = spec.Description;
            DefaultArguments = AssistantChatViewModel.BuildDefaultArguments(spec.ParametersSchemaJson);
            RunCommand = ReactiveCommand.Create(() => run(this));
            ToolTipText = $"{Name}\n参数：{DefaultArguments}";
        }

        public string Name { get; }

        public string Title { get; }

        public string Description { get; }

        /// <summary>按 schema 默认值生成的参数 JSON（悬停提示里能看到）。</summary>
        public string DefaultArguments { get; }

        public string ToolTipText { get; }

        public ICommand RunCommand { get; }
    }
}
