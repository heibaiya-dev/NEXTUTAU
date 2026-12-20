using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.PhonemizerExtension;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class PhonemizerExtensionPage : UserControl {
        sealed record ModelOption(string Id, string Label, bool Available);
        readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
        bool loading = true;
        bool clearing;
        string clearMessage = string.Empty;

        public PhonemizerExtensionPage() {
            InitializeComponent();
            timer.Tick += (_, _) => RefreshStatus();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            RefreshOptions();
            timer.Start();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            timer.Stop();
            base.OnDetachedFromVisualTree(e);
        }

        void RefreshOptions() {
            loading = true;
            var mode = Preferences.Default.PhonemizerExtensionMode;
            ModeBox.SelectedIndex = Enum.IsDefined(mode) ? (int)mode : 0;
            string id = Preferences.Default.PhonemizerExtensionModelId ?? string.Empty;
            var options = new List<ModelOption> { new("", "请选择补音模型", false) };
            // Bind names and IDs only. Never copy a credential into the control or its data context.
            options.AddRange(AgentModelCatalog.Models.Where(m => m.IsValid && !string.IsNullOrEmpty(m.Id))
                .Select(m => new ModelOption(m.Id, $"{m.Provider} / {m.Name}", true)));
            if (id.Length > 0 && !options.Any(o => o.Id == id)) {
                options.Add(new(id, "原补音模型不可用", false));
            }
            ModelBox.ItemsSource = options;
            ModelBox.SelectedItem = options.First(o => o.Id == id);
            loading = false;
            RefreshStatus();
        }

        void OnSelectionChanged(object? sender, SelectionChangedEventArgs e) {
            if (loading || ModeBox.SelectedIndex < 0 || ModelBox.SelectedItem is not ModelOption choice) return;
            clearMessage = string.Empty;
            PhonemizerExtensionService.Configure((PhonemizerExtensionMode)ModeBox.SelectedIndex, choice.Id);
            RefreshStatus();
        }

        async void OnManageModels(object? sender, RoutedEventArgs e) {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            await new AssistantModelDialog().ShowDialog(owner);
            RefreshOptions();
        }

        async void OnClearCache(object? sender, RoutedEventArgs e) {
            clearing = true;
            ClearCacheButton.IsEnabled = false;
            clearMessage = await PhonemizerExtensionService.ClearCacheAsync()
                ? "缓存已清空，下次处理音符时会重新查找。" : "无法清空磁盘缓存，请检查缓存目录的访问权限。";
            clearing = false;
            RefreshStatus();
        }

        void RefreshStatus() {
            ModelStatus.Text = ModeBox.SelectedIndex == 0 ? "已关闭，不调用模型，也不使用补音缓存。"
                : ModelBox.SelectedItem is not ModelOption { Available: true }
                    ? "请选择可用模型。未选中可用模型时不会发送请求。"
                    : "补音模型独立于对话模型。请求失败时保留音素器的结果。";
            var status = PhonemizerExtensionService.Status;
            CacheStatus.Text = $"{status.Entries} 条发音  ·  {status.Pending} 项处理中  ·  {status.Backoff} 项暂停重试";
            ClearCacheButton.IsEnabled = !clearing && (status.Entries + status.Pending + status.Backoff > 0
                || status.LastOutcome == PhonemizerExtensionOutcome.CacheError);
            if (status.Pending > 0 || status.LastOutcome != PhonemizerExtensionOutcome.Idle) clearMessage = string.Empty;
            OutcomeText.Text = status.LastOutcome switch {
                PhonemizerExtensionOutcome.NoModel => "模型不可用，请在“管理模型”中检查配置。",
                PhonemizerExtensionOutcome.NoMatch => "未找到通过声库校验的发音，同一请求暂停两分钟。",
                PhonemizerExtensionOutcome.RequestFailed => "模型请求失败，同一请求暂停两分钟。",
                PhonemizerExtensionOutcome.CacheError => "无法读写部分缓存，请检查缓存目录或清空缓存。",
                _ => clearMessage,
            };
            OutcomeText.IsVisible = !string.IsNullOrEmpty(OutcomeText.Text);
        }
    }
}
