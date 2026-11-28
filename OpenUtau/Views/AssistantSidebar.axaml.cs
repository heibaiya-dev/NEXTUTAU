using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    /// <summary>
    /// 可停靠的 AI 侧边栏：操作 / 子代理 / 扒谱 三页。
    /// 主窗口只负责摆位置、喂上下文（<see cref="UpdateContext"/>）、
    /// 打开时聚焦输入框（<see cref="FocusInput"/>）。
    /// </summary>
    public partial class AssistantSidebar : UserControl {
        public AssistantSidebar() {
            InitializeComponent();
            ViewModel = new AssistantSidebarViewModel();
            DataContext = ViewModel;
            ViewModel.Chat.ContentChanged += OnChatContentChanged;
            ViewModel.Chat.PropertyChanged += OnChatPropertyChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            mascotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            mascotTimer.Tick += OnMascotTimerTick;
            AttachedToVisualTree += (_, _) => {
                mascotAttached = true;
                UpdateMascotAnimation();
            };
            DetachedFromVisualTree += (_, _) => {
                mascotAttached = false;
                UpdateMascotAnimation();
            };
            PropertyChanged += (_, e) => {
                if (e.Property == IsVisibleProperty) {
                    UpdateMascotAnimation();
                }
            };
        }

        void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e) {
            if (e.PropertyName == nameof(AssistantChatViewModel.IsMascotPlanning)) {
                UpdateMascotAnimation();
            }
        }

        void UpdateMascotAnimation() {
            if (mascotAttached && IsEffectivelyVisible && ViewModel.Chat.IsMascotPlanning
                    && !FluentMotion.ReducedMotion) {
                if (!mascotTimer.IsEnabled) {
                    mascotClock.Restart();
                    mascotTimer.Start();
                }
            } else {
                mascotTimer.Stop();
                mascotClock.Reset();
                if (MascotThinkingRing.RenderTransform is RotateTransform rotation) {
                    rotation.Angle = 0;
                }
            }
        }

        void OnMascotTimerTick(object? sender, EventArgs e) {
            if (MascotThinkingRing.RenderTransform is RotateTransform rotation) {
                rotation.Angle = (mascotClock.Elapsed.TotalMilliseconds % 750) * 360 / 750;
            }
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
                foreach (var page in new[] { OperatePage, AgentsPage, (Control)TranscribePage }) {
                    page.Opacity = 1;
                    FluentMotion.SetTransform(page, 0);
                }
                if (IsVisible && !FluentMotion.ReducedMotion) {
                    var incoming = PageControl(next);
                    FluentMotion.SetTransform(incoming, 10 * direction);
                    incoming.Opacity = 0;
                    await FluentMotion.SlideAsync(incoming, 10 * direction, 0, 0, 1, 160,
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
            AssistantSidebarTab.Agents => AgentsPage,
            AssistantSidebarTab.Transcribe => TranscribePage,
            _ => OperatePage,
        };

        /// <summary>用户点了标题栏的关闭按钮；主窗口接到后把侧栏隐藏即可。</summary>
        public event EventHandler? CloseRequested;

        public AssistantSidebarViewModel ViewModel { get; }
        readonly DispatcherTimer mascotTimer;
        readonly Stopwatch mascotClock = new Stopwatch();
        bool mascotAttached;
        CancellationTokenSource? tabMotionCancellation;
        AssistantSidebarTab displayedTab = AssistantSidebarTab.Operate;

        public void SetDisplayedTabForTest(AssistantSidebarTab tab) => displayedTab = tab;

        /// <summary>刷新当前上下文（工程 / 片段 / 选中音符），并同步给工具层。</summary>
        public void UpdateContext(AssistantContext context) {
            ViewModel.UpdateContext(context);
        }

        /// <summary>聚焦底部输入框。</summary>
        public void FocusInput() {
            ChatInputBox.Focus();
        }

        // 只有用户原本贴近底部时才跟随新消息；向上查看历史时不强制抢走滚动位置。
        void OnChatContentChanged(object? sender, EventArgs e) {
            var distanceFromEnd = ChatScroller.Extent.Height - ChatScroller.Viewport.Height
                - ChatScroller.Offset.Y;
            if (distanceFromEnd <= 48) {
                Dispatcher.UIThread.Post(() => ChatScroller.ScrollToEnd(), DispatcherPriority.Background);
            }
        }

        void OnCloseClick(object? sender, RoutedEventArgs e) {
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
            if (button.Content is string text) {
                ViewModel.Chat.Input = text;
                ChatInputBox.Focus();
            }
        }

        // 回车发送，Shift+回车换行。
        void OnChatInputKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) {
                return;
            }
            e.Handled = true;
            _ = ViewModel.Chat.SendInputAsync();
        }

        async void OnModelSettingsClick(object? sender, RoutedEventArgs e) {
            if (TopLevel.GetTopLevel(this) is Window owner) {
                await new AssistantModelDialog().ShowDialog(owner);
                ViewModel.Chat.RefreshModelStatus();
            }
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
