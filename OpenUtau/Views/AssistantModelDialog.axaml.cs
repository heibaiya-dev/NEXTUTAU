using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    public partial class AssistantModelDialog : Window {
        sealed record ChannelRow(string Id, string Name, string Endpoint, bool Enabled, string Summary, bool CanMoveUp, bool CanMoveDown);
        sealed record Option(string Id, string Label) { public override string ToString() => Label; }
        sealed class Candidate(string id, string label, string description) {
            public string Id => id;
            public string Label => label;
            public string Description { get; set; } = description;
        }
        readonly ObservableCollection<Candidate> candidates = new();
        Option[] options = Array.Empty<Option>();
        bool updating, slotsChanged;
        public AssistantModelDialog() {
            InitializeComponent();
            AgentModelCatalog.MigrateChannelsIfPossible();
            AgentModelCatalog.ImportShippedProviderPreset();
            CandidatesList.ItemsSource = candidates;
            Yegou.SessionChanged += () => { SaveSlots(); Refresh(); };
            Yegou.Changed += () => UseYegouButton.IsEnabled = Yegou.Ready;
            Yegou.AutoUseRequested += () => {
                if (!AgentModelCatalog.Models.Any(m => m.IsValid)) ActivateYegou();
            };
            SyncStatus.Text = AgentModelSync.Status;
            AgentModelSync.Updated += UpdateSyncStatus;
            Closed += (_, _) => {
                AgentModelSync.Updated -= UpdateSyncStatus;
                Yegou.Clear();
            };
            Refresh();
        }
        void UpdateSyncStatus() => Avalonia.Threading.Dispatcher.UIThread.Post(() => SyncStatus.Text = AgentModelSync.Status);
        void OpenYegou(object? sender, RoutedEventArgs e) => Yegou.RefreshSession();
        void CloseYegou(object? sender, RoutedEventArgs e) => Yegou.Clear();
        void SaveYegou(object? sender, RoutedEventArgs e) => ActivateYegou();
        void ActivateYegou() {
            try {
                SaveSlots();
                var model = Yegou.Selection(save: true);
                if (AgentModelCatalog.Select(model.Id) == null) throw new ArgumentException("请检查分组和模型。");
                YegouSection.IsExpanded = false;
                Refresh();
                ServiceStatus.Text = $"已自动配置野狗 API，默认使用 {model.Name}。";
            } catch (ArgumentException error) { ServiceStatus.Text = error.Message; }
            catch (Exception) { ServiceStatus.Text = "无法保存，请检查系统密钥保护和本地设置目录。"; }
        }
        static string ChannelStatus(AgentModelChannel ch) => !ch.Enabled ? "已禁用"
            : YegouApi.IsManaged(ch) ? YegouApi.IsConnectedChannel(ch) ? "账号已授权" : "请连接对应的野狗 API 账号"
            : ch.AllowAnonymous ? "无需密钥" : ch.HasKey ? "已配置密钥" : "缺少密钥";
        void Refresh() {
            var models = AgentModelCatalog.Models;
            var channels = AgentModelCatalog.Channels;
            ChannelList.ItemsSource = channels.Select((ch, i) => new ChannelRow(ch.Id, ch.Name, ch.Endpoint, ch.Enabled,
                $"{models.Count(m => m.ChannelId == ch.Id)} 个模型 · " + ChannelStatus(ch),
                i > 0, i < channels.Count - 1)).ToArray();
            EmptyChannels.IsVisible = channels.Count == 0;
            LegacyList.ItemsSource = models.Where(model => string.IsNullOrEmpty(model.ChannelId)).ToArray();
            options = models.Where(model => model.IsValid).Select(model => new Option(model.Id, $"{model.Provider} / {model.Name}")).ToArray();
            updating = true;
            FillSlot(DefaultModelBox, "自动选择可用模型", AgentModelCatalog.Selected?.Id ?? "");
            FillSlot(SummaryModelBox, "跟随会话模型", AgentModelCatalog.SummaryModelId);
            candidates.Clear();
            foreach (var candidate in AgentModelCatalog.SubAgentChoices) {
                var model = models.FirstOrDefault(m => m.Id == candidate.ModelId);
                if (model != null) candidates.Add(new(candidate.ModelId,
                    $"{model.Provider} / {model.Name}" + (model.IsValid ? "" : "（不可用）"), candidate.Description));
            }
            RefreshCandidateOptions();
            updating = slotsChanged = false;
        }
        void FillSlot(ComboBox box, string fallback, string id) {
            var list = new[] { new Option("", fallback) }.Concat(options).ToList();
            if (!string.IsNullOrEmpty(id) && !list.Any(option => option.Id == id)) list.Add(new(id, "已配置的模型不可用"));
            box.ItemsSource = list;
            box.SelectedItem = list.FirstOrDefault(option => option.Id == id) ?? list[0];
        }
        void RefreshCandidateOptions() => AddCandidateBox.ItemsSource = options.Where(option => !candidates.Any(c => c.Id == option.Id)).ToArray();
        void OnSlotsChanged(object? sender, SelectionChangedEventArgs e) { if (!updating) slotsChanged = true; }
        void SaveSlots() {
            AgentModelCatalog.SetModelSlots((DefaultModelBox.SelectedItem as Option)?.Id ?? "",
                (SummaryModelBox.SelectedItem as Option)?.Id ?? "", candidates.Select(c => new AgentSubAgentModelChoice(c.Id, c.Description.Trim())));
            slotsChanged = false;
        }
        void OnSaveSlots(object? sender, RoutedEventArgs e) { SaveSlots(); ServiceStatus.Text = "模型分配已保存。"; }
        void OnAddCandidate(object? sender, RoutedEventArgs e) {
            if (AddCandidateBox.SelectedItem is not Option choice) return;
            candidates.Add(new(choice.Id, choice.Label, "")); slotsChanged = true; RefreshCandidateOptions();
        }
        void OnRemoveCandidate(object? sender, RoutedEventArgs e) {
            if (sender is Button { Tag: string id } && candidates.FirstOrDefault(c => c.Id == id) is Candidate item) {
                candidates.Remove(item); slotsChanged = true; RefreshCandidateOptions();
            }
        }
        async void OnExtensions(object? sender, RoutedEventArgs e) => await new AssistantExtensionsDialog().ShowDialog(this);
        async void OnAddChannel(object? sender, RoutedEventArgs e) => await EditChannel(null);
        async void OnEditChannel(object? sender, RoutedEventArgs e) {
            if (sender is Button { Tag: string id } && AgentModelCatalog.Channels.FirstOrDefault(ch => ch.Id == id) is { } channel)
                await EditChannel(channel);
        }
        async void OnAdoptLegacy(object? sender, RoutedEventArgs e) {
            if (sender is Button { Tag: string id } && AgentModelCatalog.Find(id) is { } model) {
                var channel = new AgentModelChannel(AgentModelCatalog.NewChannelId(), model.Provider, model.Endpoint);
                await EditChannel(channel, model);
            }
        }
        async Task EditChannel(AgentModelChannel? channel, AgentModelConfiguration? legacy = null) {
            SaveSlots();
            if (await new AssistantChannelDialog(channel, legacy).ShowDialog<bool>(this)) Refresh();
        }
        void Move(object? sender, int delta) {
            if (sender is not Button { Tag: string id }) return;
            SaveSlots(); AgentModelCatalog.MoveChannel(id, delta); Refresh();
        }
        void OnMoveUp(object? sender, RoutedEventArgs e) => Move(sender, -1);
        void OnMoveDown(object? sender, RoutedEventArgs e) => Move(sender, 1);
        void OnToggleChannel(object? sender, RoutedEventArgs e) {
            if (sender is not ToggleSwitch { Tag: string id } toggle || AgentModelCatalog.Channels.FirstOrDefault(ch => ch.Id == id) is not { } channel) return;
            SaveSlots();
            AgentModelCatalog.SaveChannel(channel with { Enabled = toggle.IsChecked == true }, AgentModelCatalog.ChannelModels(id));
            Refresh();
        }
        void OnClose(object? sender, RoutedEventArgs e) => Close();
        protected override void OnClosing(WindowClosingEventArgs e) {
            if (slotsChanged || candidates.Any(c => AgentModelCatalog.SubAgentChoices.FirstOrDefault(old => old.ModelId == c.Id)?.Description != c.Description.Trim())) SaveSlots();
            base.OnClosing(e);
        }
    }
}
