using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows.Input;
using Avalonia.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>
    /// 「子代理」页：调 <see cref="SubAgentManager.Shared"/> 多开子智能体，
    /// 每个子代理有自己的标题、状态、进度与日志，可新建 / 取消 / 清除已完成。
    /// <para>
    /// 刷新策略：<see cref="SubAgentManager.TaskChanged"/> 与任务的
    /// <see cref="INotifyPropertyChanged"/> 都会在后台线程触发，统一
    /// <c>Dispatcher.UIThread.Post</c> 回 UI 线程后按 Id 更新已有 VM，
    /// 不重建集合，所以长列表也不会闪。
    /// </para>
    /// </summary>
    public sealed class AssistantAgentsViewModel : ViewModelBase {
        readonly SubAgentManager manager = SubAgentManager.Shared;
        readonly Dictionary<string, AssistantAgentViewModel> byId =
            new Dictionary<string, AssistantAgentViewModel>(StringComparer.Ordinal);
        readonly Dictionary<string, PropertyChangedEventHandler> handlers =
            new Dictionary<string, PropertyChangedEventHandler>(StringComparer.Ordinal);

        string newTitle = string.Empty;
        string newInstruction = string.Empty;
        string statusHint = "子代理会各自排队执行，工具调用在工程上串行，避免 undo 组互相打断。";

        public AssistantAgentsViewModel() {
            CreateCommand = ReactiveCommand.Create(Create);
            CancelAllCommand = ReactiveCommand.Create(CancelAll);
            ClearFinishedCommand = ReactiveCommand.Create(ClearFinished);
            manager.TaskChanged += OnTaskChanged;
            foreach (var task in manager.Tasks) {
                Upsert(task);
            }
        }

        public ObservableCollection<AssistantAgentViewModel> Agents { get; } =
            new ObservableCollection<AssistantAgentViewModel>();

        /// <summary>并发上限下拉框（1..8，默认 3，与 Core 的夹取范围一致）。</summary>
        public IReadOnlyList<int> ConcurrencyOptions { get; } = Enumerable.Range(1, 8).ToArray();

        public ICommand CreateCommand { get; }

        public ICommand CancelAllCommand { get; }

        public ICommand ClearFinishedCommand { get; }

        /// <summary>同时运行的子代理数量；改大后排队中的任务立刻放行。</summary>
        public int Concurrency {
            get => manager.MaxConcurrency;
            set {
                int clamped = Math.Clamp(value, 1, 8);
                if (manager.MaxConcurrency == clamped) {
                    return;
                }
                manager.MaxConcurrency = clamped;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(ConcurrencyIndex));
            }
        }

        /// <summary>下拉框用 0..7 的下标，对应 1..8 的并发数。</summary>
        public int ConcurrencyIndex {
            get => Math.Clamp(Concurrency - 1, 0, 7);
            set => Concurrency = Math.Clamp(value, 0, 7) + 1;
        }

        public string NewTitle {
            get => newTitle;
            set => this.RaiseAndSetIfChanged(ref newTitle, value);
        }

        public string NewInstruction {
            get => newInstruction;
            set => this.RaiseAndSetIfChanged(ref newInstruction, value);
        }

        public string StatusHint {
            get => statusHint;
            private set => this.RaiseAndSetIfChanged(ref statusHint, value);
        }

        public bool IsEmpty => Agents.Count == 0;

        public string AgentsCountText => Agents.Count == 0 ? "暂无子代理" : $"{Agents.Count} 个子代理";

        /// <summary>新建一个子代理（标题可留空，Core 会用指令前几个字当标题）。</summary>
        void Create() {
            string instruction = NewInstruction.Trim();
            if (instruction.Length == 0) {
                StatusHint = "先写一条指令，例如「把第 2 轨音量降 3 dB」。";
                return;
            }
            try {
                string? title = string.IsNullOrWhiteSpace(NewTitle) ? null : NewTitle.Trim();
                var task = manager.Spawn(instruction, title);
                Upsert(task);
                NewInstruction = string.Empty;
                NewTitle = string.Empty;
                StatusHint = $"已创建：{task.Title}";
            } catch (Exception e) {
                StatusHint = "创建失败：" + e.Message;
            }
        }

        void CancelAll() {
            manager.CancelAll();
            StatusHint = "已请求取消全部子代理。";
        }

        void ClearFinished() {
            manager.ClearFinished();
            var live = new HashSet<string>(manager.Tasks.Select(task => task.Id), StringComparer.Ordinal);
            for (int i = Agents.Count - 1; i >= 0; i--) {
                if (!live.Contains(Agents[i].TaskId)) {
                    Remove(Agents[i].TaskId);
                }
            }
            StatusHint = "已清除结束的子代理。";
        }

        void CancelAgent(AssistantAgentViewModel agent) {
            if (!manager.Cancel(agent.TaskId)) {
                StatusHint = "这个子代理已经结束了。";
            }
        }

        void OnTaskChanged(object? sender, SubAgentTask task) {
            // 事件在后台线程触发：只投递，不在这里改集合。
            Dispatcher.UIThread.Post(() => Upsert(task));
        }

        void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e) {
            if (sender is not SubAgentTask task) {
                return;
            }
            Dispatcher.UIThread.Post(() => {
                if (byId.TryGetValue(task.Id, out var agent)) {
                    agent.SyncFrom(task);
                }
            });
        }

        // 按 Id 复用已有 VM：只更新字段，不重建集合。
        void Upsert(SubAgentTask task) {
            if (!byId.TryGetValue(task.Id, out var agent)) {
                agent = new AssistantAgentViewModel(task, CancelAgent);
                byId[task.Id] = agent;
                Agents.Insert(0, agent);
                PropertyChangedEventHandler handler = OnTaskPropertyChanged;
                handlers[task.Id] = handler;
                task.PropertyChanged += handler;
            }
            agent.SyncFrom(task);
            RefreshCounts();
        }

        void Remove(string id) {
            if (!byId.TryGetValue(id, out var agent)) {
                return;
            }
            byId.Remove(id);
            Agents.Remove(agent);
            if (handlers.Remove(id, out var handler)) {
                agent.Source.PropertyChanged -= handler;
            }
            RefreshCounts();
        }

        void RefreshCounts() {
            this.RaisePropertyChanged(nameof(IsEmpty));
            this.RaisePropertyChanged(nameof(AgentsCountText));
        }
    }

    /// <summary>
    /// 一张子代理卡片：标题、状态徽章、状态行、进度条、日志尾部；
    /// 展开后显示完整日志（等宽字体 + 时间戳）。
    /// </summary>
    public sealed class AssistantAgentViewModel : ViewModelBase {
        string title = string.Empty;
        string statusLine = string.Empty;
        string logTail = string.Empty;
        string logText = string.Empty;
        string resultText = string.Empty;
        int progress;
        int logCount;
        bool isLogExpanded;
        SubAgentState state = SubAgentState.Queued;

        public AssistantAgentViewModel(SubAgentTask source, Action<AssistantAgentViewModel> cancel) {
            Source = source;
            CancelCommand = ReactiveCommand.Create(() => cancel(this));
            SyncFrom(source);
        }

        public SubAgentTask Source { get; }

        public string TaskId => Source.Id;

        public ICommand CancelCommand { get; }

        public string Title {
            get => title;
            private set => this.RaiseAndSetIfChanged(ref title, value);
        }

        public SubAgentState State {
            get => state;
            private set {
                if (state == value) {
                    return;
                }
                state = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(StatusText));
                this.RaisePropertyChanged(nameof(IsQueued));
                this.RaisePropertyChanged(nameof(IsRunning));
                this.RaisePropertyChanged(nameof(IsWaiting));
                this.RaisePropertyChanged(nameof(IsSucceeded));
                this.RaisePropertyChanged(nameof(IsFailed));
                this.RaisePropertyChanged(nameof(IsCancelled));
                this.RaisePropertyChanged(nameof(CanCancel));
            }
        }

        /// <summary>「排队中 / 运行中 / 等待 / 已完成 / 失败 / 已取消」。</summary>
        public string StatusText => state switch {
            SubAgentState.Queued => "排队中",
            SubAgentState.Running => "运行中",
            SubAgentState.Waiting => "等待中",
            SubAgentState.Succeeded => "已完成",
            SubAgentState.Failed => "失败",
            SubAgentState.Cancelled => "已取消",
            _ => "未知",
        };

        public bool IsQueued => state == SubAgentState.Queued;

        public bool IsRunning => state == SubAgentState.Running;

        public bool IsWaiting => state == SubAgentState.Waiting;

        public bool IsSucceeded => state == SubAgentState.Succeeded;

        public bool IsFailed => state == SubAgentState.Failed;

        public bool IsCancelled => state == SubAgentState.Cancelled;

        /// <summary>当前步骤的一行说明。</summary>
        public string StatusLine {
            get => statusLine;
            private set => this.RaiseAndSetIfChanged(ref statusLine, value);
        }

        public int Progress {
            get => progress;
            private set {
                if (progress == value) {
                    return;
                }
                progress = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(ProgressText));
            }
        }

        public string ProgressText => $"{progress}%";

        /// <summary>日志最后一行，收起时显示。</summary>
        public string LogTail {
            get => logTail;
            private set {
                logTail = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(HasLogTail));
            }
        }

        public bool HasLogTail => logTail.Length > 0;

        /// <summary>完整日志（时间戳 + 消息，逐行）。</summary>
        public string LogText {
            get => logText;
            private set {
                logText = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(HasLog));
            }
        }

        public bool HasLog => logText.Length > 0;

        /// <summary>结束后的结论（成功摘要或失败原因）。</summary>
        public string ResultText {
            get => resultText;
            private set {
                resultText = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(HasResult));
            }
        }

        public bool HasResult => resultText.Length > 0;

        public bool IsLogExpanded {
            get => isLogExpanded;
            set => this.RaiseAndSetIfChanged(ref isLogExpanded, value);
        }

        public bool CanCancel => !Source.IsFinished;

        /// <summary>把 Core 任务的最新状态搬进 VM（只在 UI 线程调用）。</summary>
        public void SyncFrom(SubAgentTask source) {
            Title = source.Title;
            State = source.State;
            StatusLine = source.Status;
            Progress = source.Progress;
            ResultText = source.Result ?? string.Empty;
            LogTail = source.LogTail ?? string.Empty;
            if (logCount != source.Log.Count) {
                logCount = source.Log.Count;
                LogText = BuildLog(source);
            }
        }

        static string BuildLog(SubAgentTask source) {
            if (source.Log.Count == 0) {
                return string.Empty;
            }
            var builder = new StringBuilder();
            foreach (var entry in source.Log) {
                if (builder.Length > 0) {
                    builder.Append('\n');
                }
                builder.Append(entry.ToString());
            }
            return builder.ToString();
        }
    }
}
