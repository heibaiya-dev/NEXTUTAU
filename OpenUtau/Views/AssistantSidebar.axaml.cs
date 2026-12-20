using System;
using System.ComponentModel;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    /// <summary>
    /// 可停靠的 AI 侧边栏，包含对话、任务抽屉和扒谱工具。
    /// 主窗口只负责摆位置、喂上下文（<see cref="UpdateContext"/>）、
    /// 打开时聚焦输入框（<see cref="FocusInput"/>）。
    /// </summary>
    public partial class AssistantSidebar : UserControl {
        AssistantSidebarViewModel? model;
        internal bool HasContent => model != null;

        public AssistantSidebar() {
            // The main window creates a hidden sidebar. Leave the transcript, model catalog
            // and agent runtime entirely cold until the first open or explicit model access.
            AttachedToVisualTree += (_, _) => {
                if (IsVisible || HasContent) EnsureContent();
            };
            DetachedFromVisualTree += (_, _) => {
                if (!movingBetweenWindows) model?.Agents.Detach();
            };
        }

        public AssistantSidebar(AssistantSidebarViewModel model) : this() => InitializeContent(model);

        AssistantSidebarViewModel EnsureContent() {
            if (model == null) InitializeContent(new AssistantSidebarViewModel());
            if (TopLevel.GetTopLevel(this) is Window window) {
                if (host != window) {
                    if (host != null) host.Closed -= OnHostClosed;
                    host = window;
                    host.Closed += OnHostClosed;
                }
                model!.Agents.Attach(model.Chat.SessionId);
            }
            return model!;
        }

        Window? host;
        void InitializeContent(AssistantSidebarViewModel viewModel) {
            model = viewModel;
            DataContext = viewModel;
            InitializeComponent();
            AgentTrackEditsToggle.IsCheckedChanged += (_, _) => TrackingChanged?.Invoke(this, EventArgs.Empty);
            // TextBox with AcceptsReturn swallows Enter in its class handler; listen on the
            // tunnel route so plain Enter sends before the newline is inserted.
            ChatInputBox.AddHandler(KeyDownEvent, OnChatInputKeyDown, RoutingStrategies.Tunnel);
            viewModel.Transcribe.ConfirmModelDownload = async model => TopLevel.GetTopLevel(this) is Window owner
                && await MessageBox.Show(owner, $"首次使用需要下载 {model}模型。仅下载模型，音频在本机处理。是否继续？", "下载模型", MessageBox.MessageBoxButtons.YesNo)
                    == MessageBox.MessageBoxResult.Yes;
            FluentMotion.RevealOnToggle(this, AgentWelcome, 0, 9, milliseconds: 260);
            FluentMotion.RevealOnToggle(AgentWelcome, AgentComposer, 0, 14, bothWays: true, milliseconds: 220);
            FluentMotion.RevealOnToggle(AgentWelcome, AgentShortcuts, 0, 8);
            FluentMotion.RevealOnToggle(HistoryPanel, HistoryPanel, 0, -8);
            FluentMotion.RevealOnToggle(CommandsPanel, CommandsPanel, 0, 10);
            FluentMotion.RevealOnToggle(TaskLayer, TaskDrawerSurface, 20, 0, milliseconds: 210);
            ViewModel.Chat.ContentChanged += OnChatContentChanged;
            ChatScroller.ScrollChanged += OnChatScrollChanged;
            ViewModel.Chat.DraftPrepared += () => { ChatInputBox.Focus(); ChatInputBox.CaretIndex = ChatInputBox.Text?.Length ?? 0; };
            SizeChanged += (_, e) => {
                // Keep the transcript, plan and composer usable when the main window is short.
                TaskDrawerSurface.Width = Math.Clamp(e.NewSize.Width - 14, 0, 350);
                AgentPlanScroller.MaxHeight = Math.Clamp((e.NewSize.Height - 340) * 0.35, 0, 108);
                AgentQueueScroller.MaxHeight = Math.Clamp((e.NewSize.Height - 270) * 0.26, 0, 93);
                ChatInputBox.MaxHeight = Math.Clamp((e.NewSize.Height - 210) * 0.25, 42, 120);
                if (QuestionHost.Content is AssistantQuestionCard card) card.SizeForSidebar(e.NewSize.Height);
            };
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.Chat.ConfirmAction = ConfirmToolAsync;
            ViewModel.Chat.ModelSetupRequested += PromptSetup;
            ViewModel.Chat.PropertyChanged += (_, change) => {
                if (change.PropertyName == nameof(ViewModel.Chat.SessionId)) {
                    SessionChanged?.Invoke(this, EventArgs.Empty);
                    followChat = true;
                    QueueChatFollow();
                    ViewModel.IsTaskCenterOpen = false;
                    ViewModel.Agents.Attach(ViewModel.Chat.SessionId);
                }
                if (change.PropertyName == nameof(ViewModel.Chat.PendingQuestion)) UpdateQuestionCard();
                if (change.PropertyName == nameof(ViewModel.Chat.IsRunning) && ViewModel.Chat.IsRunning) ModelPopup.IsOpen = false;
                if (change.PropertyName == nameof(ViewModel.Chat.IsTranscriptVisible)) {
                    QueueChatFollow();
                }
            };
        }

        void OnHostClosed(object? sender, EventArgs e) {
            if (sender is AgentTrackingWindow || !ReferenceEquals(sender, host)) return;
            DisposeSession();
        }

        internal void DisposeSession() {
            HideSetup(restoreFocus: false);
            if (model != null) model.Chat.ModelSetupRequested -= PromptSetup;
            if (host != null) host.Closed -= OnHostClosed;
            host = null;
            model?.Agents.Detach();
            model?.Chat.Dispose();
        }

        internal event EventHandler? TrackingChanged;
        internal event EventHandler? SessionChanged;
        bool movingBetweenWindows;

        // Move this very control. The agent runtime, draft, task drawer and pending answers
        // belong to the main window, even while the panel has a different native host.
        internal void ChangeHost(bool floating, Action move) {
            movingBetweenWindows = true;
            try {
                ModelPopup.IsOpen = false;
                AgentCloseButton.IsVisible = !floating;
                AgentSurface.BorderThickness = floating ? default : new Avalonia.Thickness(1, 0, 0, 0);
                ToolTip.SetTip(AgentTrackEditsToggle, floating ? "退出追踪并停靠到主窗口" : "开启追踪模式，置顶 Agent 并自动排列主、子智能体操作的钢琴卷帘");
                move();
            } finally {
                movingBetweenWindows = false;
            }
            QueueChatFollow();
        }

        System.Threading.Tasks.Task<bool> ConfirmToolAsync(AssistantStep step, CancellationToken ct) {
            var result = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(async () => {
                if (ct.IsCancellationRequested || TopLevel.GetTopLevel(this) is not Window owner) { result.TrySetResult(false); return; }
                var allow = new Button { Content = "允许本次调用" }; var deny = new Button { Content = "拒绝" };
                var dialog = new Window { Title = "确认 Agent 工具调用", Width = 480, Height = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                AssistantFormSizing.Apply(dialog);
                var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, Children = { deny, allow } };
                var preview = step.Arguments.GetRawText();
                var grid = new Grid { Margin = new Avalonia.Thickness(16), RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10 };
                var args = new ScrollViewer { Content = new SelectableTextBlock { Text = preview, TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
                Grid.SetRow(args,1); Grid.SetRow(buttons,2); grid.Children.Add(new TextBlock { Text = step.Label ?? step.ToolName }); grid.Children.Add(args); grid.Children.Add(buttons); dialog.Content = grid;
                deny.Click += (_,_) => dialog.Close(false); allow.Click += (_,_) => dialog.Close(true);
                using var reg = ct.Register(() => Dispatcher.UIThread.Post(() => { if(dialog.IsVisible) dialog.Close(false); }));
                try { result.TrySetResult(!ct.IsCancellationRequested && await dialog.ShowDialog<bool>(owner) && !ct.IsCancellationRequested); }
                catch (Exception) { result.TrySetResult(false); }
            });
            return result.Task;
        }

        async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) {
            if (e.PropertyName == nameof(AssistantSidebarViewModel.SelectedTab)) {
                await AnimateTabChangeAsync();
            }
        }

        async System.Threading.Tasks.Task AnimateTabChangeAsync() {
            var next = ViewModel.SelectedTab;
            if (displayedTab == next) {
                return;
            }
            int direction = next > displayedTab ? 1 : -1;
            displayedTab = next;
            tabMotionCancellation?.Cancel();
            var cancellation = new CancellationTokenSource();
            tabMotionCancellation = cancellation;
            try {
                // 不直接写 IsVisible：页面可见性始终由 VM 绑定控制，连续切页不会覆盖绑定。
                foreach (var page in new Control[] { OperatePage, TranscribeSurface }) {
                    page.Opacity = 1;
                    FluentMotion.SetTransform(page, 0);
                }
                if (IsVisible && !FluentMotion.ReducedMotion) {
                    var incoming = PageControl(next);
                    FluentMotion.SetTransform(incoming, 6 * direction);
                    incoming.Opacity = 0;
                    await FluentMotion.SlideAsync(incoming, 6 * direction, 0, 0, 1, 135,
                        FluentMotion.Enter, cancellation.Token);
                }
            } catch (OperationCanceledException) {
                // 新切换取代旧动画；控件的绑定仍是可见性唯一来源。
            } finally {
                if (ReferenceEquals(tabMotionCancellation, cancellation)) {
                    tabMotionCancellation = null;
                    PageControl(ViewModel.SelectedTab).Opacity = 1;
                    FluentMotion.SetTransform(PageControl(ViewModel.SelectedTab), 0);
                }
                cancellation.Dispose();
            }
        }

        Control PageControl(AssistantSidebarTab tab) => tab switch {
            AssistantSidebarTab.Transcribe => TranscribeSurface,
            _ => OperatePage,
        };

        /// <summary>用户点了标题栏的关闭按钮；主窗口接到后把侧栏隐藏即可。</summary>
        public event EventHandler? CloseRequested;

        public AssistantSidebarViewModel ViewModel => model ?? EnsureContent();
        CancellationTokenSource? tabMotionCancellation;
        AssistantSidebarTab displayedTab = AssistantSidebarTab.Operate;

        /// <summary>刷新当前上下文（工程 / 片段 / 选中音符），并同步给工具层。</summary>
        public void UpdateContext(AssistantContext context) {
            ViewModel.UpdateContext(context);
        }

        /// <summary>聚焦底部输入框。</summary>
        public void FocusInput() {
            if (QuestionHost.Content is AssistantQuestionCard card) card.FocusAnswer();
            else ChatInputBox.Focus();
        }

        public event EventHandler? QuestionRequested;
        void UpdateQuestionCard() {
            bool hadFocus = QuestionHost.Content is AssistantQuestionCard old && old.IsKeyboardFocusWithin;
            if (ViewModel.Chat.PendingQuestion is { } question) {
                ViewModel.SelectedTab = AssistantSidebarTab.Operate;
                ViewModel.IsTaskCenterOpen = ViewModel.Chat.ShowHistory = ViewModel.Chat.ShowTools = false;
                var card = new AssistantQuestionCard(question);
                card.SizeForSidebar(Bounds.Height);
                QuestionHost.Content = card;
                QuestionHost.IsVisible = true;
                QuestionRequested?.Invoke(this, EventArgs.Empty);
                card.FocusAnswer();
            } else {
                QuestionHost.IsVisible = false;
                QuestionHost.Content = null;
                if (hadFocus) FocusInput();
            }
        }

        bool followChat = true;
        bool chatFollowQueued;
        internal bool TrackAssistantEdits {
            get => HasContent && AgentTrackEditsToggle.IsChecked == true;
            set { if (HasContent) AgentTrackEditsToggle.IsChecked = value; }
        }

        void OnChatContentChanged(object? sender, EventArgs e) => QueueChatFollow();

        void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e) {
            if (!ReferenceEquals(e.Source, ChatScroller) || !ChatScroller.IsEffectivelyVisible) return;
            // Markdown arrives after the message event, so follow the measured extent as well.
            if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) {
                QueueChatFollow();
            } else if (e.OffsetDelta.Y != 0) {
                followChat = ChatScroller.Extent.Height - ChatScroller.Viewport.Height - ChatScroller.Offset.Y <= 24;
            }
        }

        void QueueChatFollow() {
            if (!followChat || chatFollowQueued || !ChatScroller.IsEffectivelyVisible) return;
            chatFollowQueued = true;
            Dispatcher.UIThread.Post(() => {
                chatFollowQueued = false;
                if (followChat && ChatScroller.IsEffectivelyVisible) ChatScroller.ScrollToEnd();
            }, DispatcherPriority.Background);
        }

        void OnCloseClick(object? sender, RoutedEventArgs e) {
            ViewModel.IsTaskCenterOpen = false;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        // 点击建议先填入草稿，用户确认后发送；扒谱建议切到独立的扒谱页。
        void OnQuickPromptClick(object? sender, RoutedEventArgs e) {
            if (sender is not Button button) {
                return;
            }
            if (button.Tag is string tag && tag == "transcribe") {
                ViewModel.SelectedTab = AssistantSidebarTab.Transcribe;
                return;
            }
            if (button.Tag is string tagValue) {
                if (tagValue is "tools" or "pitch-tools") {
                    ViewModel.Chat.ToolSearch = tagValue == "pitch-tools" ? "音高线" : "";
                    ViewModel.Chat.ShowTools = true;
                    AgentCommandScroller.Offset = default;
                    Dispatcher.UIThread.Post(() => AgentToolSearch.Focus(), DispatcherPriority.Input);
                } else ViewModel.Chat.PrepareDraft(tagValue);
            }
        }

        // 回车发送；Shift+回车、Ctrl+回车换行。
        void OnChatInputKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key == Key.Escape && (ViewModel.Chat.ShowTools || ViewModel.Chat.ShowHistory)) {
                ViewModel.Chat.ShowTools = ViewModel.Chat.ShowHistory = false;
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter
                    || e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                    || e.KeyModifiers.HasFlag(KeyModifiers.Control)) {
                return;
            }
            e.Handled = true;
            ViewModel.Chat.Send();
        }

        void OnModelSettingsClick(object? sender, RoutedEventArgs e) {
            OpenModelSettings();
        }

        async void OpenModelSettings() {
            if (TopLevel.GetTopLevel(this) is Window owner) {
                await new AssistantModelDialog().ShowDialog(owner);
                RefreshAfterSettings();
            }
        }

        void OnTaskCenterClick(object? sender, RoutedEventArgs e) => SetTaskCenterOpen(!ViewModel.IsTaskCenterOpen);
        void OnTaskBackdropPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e) => SetTaskCenterOpen(false);
        void OnTaskCenterKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Escape) return;
            SetTaskCenterOpen(false);
            e.Handled = true;
        }
        void SetTaskCenterOpen(bool open) {
            ViewModel.IsTaskCenterOpen = open;
            if (open) CloseTaskCenterButton.Focus(); else AgentTaskCenterButton.Focus();
        }
        void OnBackToChat(object? sender, RoutedEventArgs e) {
            ViewModel.SelectedTab = AssistantSidebarTab.Operate;
            Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Input);
        }

        void OnHistoryClick(object? sender, RoutedEventArgs e) {
            ViewModel.IsTaskCenterOpen = false;
            ViewModel.SelectedTab = AssistantSidebarTab.Operate;
            ViewModel.Chat.OpenHistory();
            if (!ViewModel.Chat.ShowHistory) FocusInput();
        }

        void OnEffortClick(object? sender, RoutedEventArgs e) {
            if (ModelPopup.IsOpen) { ModelPopup.IsOpen = false; return; }
            if (ViewModel.Chat.IsRunning) return;
            if (ViewModel.Chat.NeedsModelSetup) { PromptSetup(); return; }
            ViewModel.Chat.IsEffortOpen = true;
            var picker = new ReasoningEffortPopover(ViewModel.Chat) { Width = Math.Clamp(Bounds.Width - 16, 160, 228) };
            picker.HideRequested += (_, _) => ModelPopup.IsOpen = false;
            ModelPopup.Child = picker;
            ModelPopup.IsOpen = true;
        }
        void OnModelPopupClosed(object? sender, EventArgs e) {
            ModelPopup.Child = null;
            ViewModel.Chat.IsEffortOpen = false;
            AgentComposerModelButton.Focus();
        }
        void OnSelectMode(object? sender, RoutedEventArgs e) {
            if (sender is MenuItem { Tag: string value } && Enum.TryParse<AgentExecutionMode>(value, out var mode))
                ViewModel.Chat.SetMode(mode);
        }

        void OnNewSessionClick(object? sender, RoutedEventArgs e) {
            ViewModel.SelectedTab = AssistantSidebarTab.Operate;
            Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Input);
        }

        void OnToolToggleClick(object? sender, RoutedEventArgs e) {
            if (ViewModel.Chat.ShowTools) AgentToolSearch.Focus();
            else FocusInput();
        }

        void OnRemoveNoteAttachment(object? sender, RoutedEventArgs e) {
            ViewModel.Chat.ClearNoteAttachment();
            FocusInput();
        }

        void OnCloseToolsClick(object? sender, RoutedEventArgs e) {
            ViewModel.Chat.ShowTools = false;
            FocusInput();
        }

        void OnToolSearchKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Escape) return;
            OnCloseToolsClick(sender, e);
            e.Handled = true;
        }

        async void OnRemoveVocalsClick(object? sender, RoutedEventArgs e) {
            if (TopLevel.GetTopLevel(this) is not Window window || !ViewModel.Transcribe.CanSeparate) return;
            var input = ViewModel.Transcribe.AudioPath;
            string suggested = System.IO.Path.GetFileNameWithoutExtension(input) + "-伴奏.wav";
            var wav = new Avalonia.Platform.Storage.FilePickerFileType("WAV 音频") { Patterns = new[] { "*.wav" } };
            string? result = await FilePicker.SaveFile(window, "保存伴奏", System.IO.Path.GetDirectoryName(input), suggested, wav);
            if (!string.IsNullOrWhiteSpace(result)) await ViewModel.Transcribe.RemoveVocalsAsync(result);
        }

        async void OnPickAudioClick(object? sender, RoutedEventArgs e) {
            if (TopLevel.GetTopLevel(this) is not Window window) {
                return;
            }
            string? path = await FilePicker.OpenFile(
                window, "dialogs.transcribe.caption", FilePicker.AudioFiles);
            if (path != null) {
                ViewModel.Transcribe.SetAudioPath(path);
            }
        }
    }
}
