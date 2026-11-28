using OpenUtau.Core.Assistant;
using ReactiveUI;

namespace OpenUtau.App.ViewModels.Assistant {
    /// <summary>侧边栏的三个功能区。</summary>
    public enum AssistantSidebarTab {
        /// <summary>自然语言操作软件。</summary>
        Operate,
        /// <summary>多开子智能体。</summary>
        Agents,
        /// <summary>RMVPE 扒谱。</summary>
        Transcribe,
    }

    /// <summary>
    /// 侧边栏根 ViewModel：管三个页面的切换，并把上下文统一发给需要的页面。
    /// 主窗口只跟这个对象打交道（<see cref="UpdateContext"/> / 输入框聚焦）。
    /// </summary>
    public sealed class AssistantSidebarViewModel : ViewModelBase {
        AssistantSidebarTab selectedTab = AssistantSidebarTab.Operate;

        public AssistantSidebarViewModel() {
            Chat = new AssistantChatViewModel();
            Agents = new AssistantAgentsViewModel();
            Transcribe = new AssistantTranscribeViewModel();
        }

        public AssistantChatViewModel Chat { get; }

        public AssistantAgentsViewModel Agents { get; }

        public AssistantTranscribeViewModel Transcribe { get; }

        public AssistantSidebarTab SelectedTab {
            get => selectedTab;
            set {
                if (selectedTab == value) {
                    return;
                }
                selectedTab = value;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(IsOperateTab));
                this.RaisePropertyChanged(nameof(IsAgentsTab));
                this.RaisePropertyChanged(nameof(IsTranscribeTab));
            }
        }

        // 三个分段 RadioButton 各绑一个 bool：设为 true 就切到该页。
        public bool IsOperateTab {
            get => SelectedTab == AssistantSidebarTab.Operate;
            set {
                if (value) {
                    SelectedTab = AssistantSidebarTab.Operate;
                }
            }
        }

        public bool IsAgentsTab {
            get => SelectedTab == AssistantSidebarTab.Agents;
            set {
                if (value) {
                    SelectedTab = AssistantSidebarTab.Agents;
                }
            }
        }

        public bool IsTranscribeTab {
            get => SelectedTab == AssistantSidebarTab.Transcribe;
            set {
                if (value) {
                    SelectedTab = AssistantSidebarTab.Transcribe;
                }
            }
        }

        /// <summary>
        /// 刷新当前编辑器上下文（工程 / 片段 / 选中音符）。主窗口在打开侧栏、
        /// 切换片段、选择变化时调用；「操作」页会把它同步给工具层。
        /// </summary>
        public void UpdateContext(AssistantContext context) {
            Chat.UpdateContext(context);
            Transcribe.UpdateContext(context);
        }
    }
}
