using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    public partial class AssistantChannelDialog : Window {
        sealed record ModelRow(string Id, string Name, string Subtitle);
        enum Auth { Protected, Environment, Anonymous }
        sealed record AuthOption(Auth Mode, string Label) { public override string ToString() => Label; }
        static readonly HttpClient discovery = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        readonly AgentModelChannel original;
        readonly List<AgentModelConfiguration> models;
        readonly bool existing;
        CancellationTokenSource? fetchCancellation;
        bool closed;

        public AssistantChannelDialog() : this(null) { }
        public AssistantChannelDialog(AgentModelChannel? channel, AgentModelConfiguration? legacy = null) {
            InitializeComponent();
            original = channel ?? new(AgentModelCatalog.NewChannelId(), "", "");
            existing = channel != null && legacy == null;
            models = (legacy != null ? new[] { legacy } : AgentModelCatalog.ChannelModels(original.Id)).ToList();
            ChannelTitle.Text = existing ? "编辑渠道" : "添加渠道";
            Title = ChannelTitle.Text;
            ChannelNameBox.Text = original.Name;
            ChannelEndpointBox.Text = original.Endpoint;
            ChannelRequestType.ItemsSource = new[] { "自动识别", "Chat Completions", "Responses" };
            ChannelRequestType.SelectedIndex = Enum.IsDefined(original.RequestType) ? (int)original.RequestType : 0;
            ChannelEnabled.IsChecked = original.Enabled;
            KeyEnvironmentBox.Text = original.KeyEnvironment;
            var sources = new List<AuthOption>();
            if (OperatingSystem.IsWindows()) sources.Add(new(Auth.Protected, "Windows 用户加密存储"));
            sources.Add(new(Auth.Environment, "从环境变量读取"));
            sources.Add(new(Auth.Anonymous, "无需密钥"));
            var mode = original.AllowAnonymous ? Auth.Anonymous : original.KeyEnvironment.Length > 0 ? Auth.Environment : sources[0].Mode;
            KeyMode.ItemsSource = sources;
            KeyMode.SelectedItem = sources.First(source => source.Mode == mode);
            if (YegouApi.IsManaged(original)) {
                ChannelEndpointBox.IsReadOnly = true;
                KeyMode.IsVisible = KeyEnvironmentBox.IsVisible = ChannelKeyBox.IsVisible = AddModelButton.IsVisible = false;
                AuthLabel.Text = "野狗 API 账号授权";
                KeyHint.Text = "使用此分组的临时密钥。登录或断开连接请返回模型服务，展开野狗 API。";
            }
            DeleteChannelButton.IsVisible = existing;
            var available = AgentModelSync.AvailableModels(original);
            if (available.Count > 0) ChannelStatus.Text = $"启动时已同步 {available.Count} 个模型，可点击“获取模型列表”查看。";
            RefreshModels();
        }

        void OnKeyModeChanged(object? sender, SelectionChangedEventArgs e) {
            if (KeyMode.SelectedItem is not AuthOption option) return;
            ChannelKeyBox.IsVisible = option.Mode == Auth.Protected;
            KeyEnvironmentBox.IsVisible = option.Mode == Auth.Environment;
            ChannelKeyBox.PlaceholderText = original.ProtectedKey.Length > 0 ? "已保存密钥，留空保留" : "输入供应商 API Key";
            KeyHint.Text = option.Mode switch {
                Auth.Protected => "密钥只可由当前 Windows 用户解密，不存进各个模型。更换服务器时需要重新输入。",
                Auth.Environment => "只保存变量名；修改环境变量后可能需要重启 NEXTUTAU。",
                _ => "请求不带 Authorization 头。适用于无需登录的本地模型。",
            };
        }

        AgentModelChannel ReadChannel(bool protectKey) {
            string name = ChannelNameBox.Text?.Trim() ?? "", endpoint = ChannelEndpointBox.Text?.Trim() ?? "";
            if (name.Length == 0 || !AgentModelCatalog.IsChannelEndpoint(endpoint))
                throw new ArgumentException("请填写渠道名称和有效的 HTTP(S) Base URL（不含用户名、查询参数或片段）。");
            var draft = original with {
                Name = name, Endpoint = endpoint, Enabled = ChannelEnabled.IsChecked == true,
                RequestType = (AgentRequestType)ChannelRequestType.SelectedIndex,
            };
            if (YegouApi.IsManaged(original)) return draft;
            if (KeyMode.SelectedItem is AuthOption { Mode: Auth.Anonymous })
                return draft with { AllowAnonymous = true, ProtectedKey = "", KeyEnvironment = "" };
            if (KeyMode.SelectedItem is AuthOption { Mode: Auth.Environment }) {
                string env = KeyEnvironmentBox.Text?.Trim() ?? "";
                if (!Regex.IsMatch(env, @"^[A-Za-z_][A-Za-z0-9_]*$")) throw new ArgumentException("请输入有效的 API Key 环境变量名。");
                return draft with { AllowAnonymous = false, ProtectedKey = "", KeyEnvironment = env };
            }
            string key = ChannelKeyBox.Text?.Trim() ?? "";
            bool sameServer = Uri.TryCreate(original.Endpoint, UriKind.Absolute, out var old) &&
                string.Equals(old.GetLeftPart(UriPartial.Authority), new Uri(endpoint).GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
            if (key.Length == 0 && original.ProtectedKey.Length > 0 && !sameServer) throw new ArgumentException("更换服务器时请重新输入 API Key。");
            return key.Length > 0 && protectKey ? draft.WithNewKey(key) : draft with { KeyEnvironment = "", AllowAnonymous = false };
        }

        void RefreshModels() {
            ModelsHeading.Text = $"模型列表（{models.Count}）";
            EmptyModels.IsVisible = models.Count == 0;
            ChannelModelList.ItemsSource = models.Select(model => new ModelRow(model.Id, model.Name,
                model.Model + (model.ContextWindow > 0 ? $" · 上下文 {model.ContextWindow:N0}" : "")
                    + (model.MaxOutputTokens > 0 ? $" · 输出 {model.MaxOutputTokens:N0}" : "")
                    + (model.ReasoningEfforts.Count > 0 ? $" · 思考 {AgentModelCatalog.EffortLabel(model.ReasoningEffort)}" : "")
                    + (model.Enabled ? "" : " · 已禁用"))).ToArray();
        }
        async void OnAddModel(object? sender, RoutedEventArgs e) => await EditModel(null);
        async void OnEditModel(object? sender, RoutedEventArgs e) {
            if (sender is Button { Tag: string id } && models.FirstOrDefault(model => model.Id == id) is { } model) await EditModel(model);
        }
        async Task EditModel(AgentModelConfiguration? model) {
            var draft = new AssistantChannelModelEditor(model, models.Select(m => (m.Id, m.Model)), ResolveForTest,
                defaults: model == null ? original.CreateModelDraft() : null);
            if (await draft.ShowDialog<AgentModelConfiguration?>(this) is not { } item) return;
            int index = models.FindIndex(m => m.Id == item.Id);
            if (index < 0) models.Add(item); else models[index] = item;
            RefreshModels();
        }
        AgentModelConfiguration ResolveForTest(AgentModelConfiguration model) {
            var channel = ReadChannel(protectKey: false);
            return channel.Resolve(model) with { ApiKey = KeyFor(channel), Enabled = true };
        }
        string KeyFor(AgentModelChannel channel) => !channel.AllowAnonymous && channel.KeyEnvironment.Length == 0
            && !string.IsNullOrWhiteSpace(ChannelKeyBox.Text) ? ChannelKeyBox.Text.Trim() : channel.ResolveKey();
        void OnRemoveModel(object? sender, RoutedEventArgs e) {
            if (sender is Button { Tag: string id }) { models.RemoveAll(model => model.Id == id); RefreshModels(); }
        }
        void OnSave(object? sender, RoutedEventArgs e) {
            try { AgentModelCatalog.SaveChannel(ReadChannel(protectKey: true), models); Close(true); }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException or PlatformNotSupportedException) { ChannelStatus.Text = ex.Message; }
        }
        void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
        async void OnDeleteChannel(object? sender, RoutedEventArgs e) {
            var confirm = new Window { Title = "删除渠道", Width = 380, Height = 155, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            AssistantFormSizing.Apply(confirm);
            var cancel = new Button { Content = "取消" };
            var delete = new Button { Content = "删除渠道" };
            confirm.Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = {
                new TextBlock { Text = "此渠道及其模型将被移除；已有对话不会删除。", TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, delete } },
            } };
            cancel.Click += (_, _) => confirm.Close(false);
            delete.Click += (_, _) => confirm.Close(true);
            if (await confirm.ShowDialog<bool>(this)) { AgentModelCatalog.RemoveChannel(original.Id); Close(true); }
        }

        async void OnFetchModels(object? sender, RoutedEventArgs e) {
            if (fetchCancellation != null) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            fetchCancellation = cts;
            FetchModelsButton.IsEnabled = false;
            try {
                var channel = ReadChannel(protectKey: false);
                string[] ids;
                if (YegouApi.IsManaged(channel)) {
                    var groups = await YegouApi.GetGroupsAsync(cts.Token);
                    var group = groups.FirstOrDefault(g => g.Id == channel.YegouGroupId);
                    if (group == null || !YegouApi.IsConnectedChannel(channel))
                        throw new ArgumentException("请检查登录账号和当前分组。");
                    ids = [.. group.Models.Order(StringComparer.OrdinalIgnoreCase)];
                } else {
                    string key = KeyFor(channel);
                    if (!channel.AllowAnonymous && key.Length == 0) throw new ArgumentException("请先提供该渠道的 API Key，或选择无需密钥。");
                    string baseUrl = AgentModelConfiguration.BaseEndpoint(channel.Endpoint);
                    using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
                    if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    ChannelStatus.Text = "正在获取模型列表…";
                    using var response = await discovery.SendAsync(request, cts.Token);
                    if (!response.IsSuccessStatusCode) { ChannelStatus.Text = $"获取失败：HTTP {(int)response.StatusCode}。也可手动添加模型。"; return; }
                    string json = await response.Content.ReadAsStringAsync(cts.Token);
                    ids = AgentModelDiscovery.Parse(json).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (YegouApi.IsService(baseUrl)) ids = [.. ids.Where(YegouApi.IsChatModel)];
                }
                if (closed) return;
                if (ids.Length == 0) { ChannelStatus.Text = "供应商没有返回可识别的模型 ID。也可手动添加模型。"; return; }
                var added = models.Select(model => model.Model).OfType<string>().ToHashSet(StringComparer.Ordinal);
                if (await new AssistantModelDiscoveryDialog(ids, added).ShowDialog<string[]?>(this) is not { Length: > 0 } selection) {
                    ChannelStatus.Text = added.Count >= ids.Length ? "供应商返回的模型都已添加。" : "未添加任何模型。"; return;
                }
                foreach (string id in selection.Where(id => !added.Contains(id))) models.Add(channel.CreateModelDraft(id));
                RefreshModels();
                ChannelStatus.Text = $"已加入 {selection.Length} 个模型，保存渠道后生效。";
            } catch (ArgumentException ex) { if (!closed) ChannelStatus.Text = ex.Message; }
            catch (OperationCanceledException) { if (!closed) ChannelStatus.Text = "获取模型列表超时。"; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException) {
                if (!closed) ChannelStatus.Text = "无法取得模型列表，请检查渠道或手动添加。";
            } finally { fetchCancellation = null; if (!closed) FetchModelsButton.IsEnabled = true; }
        }

        protected override void OnClosed(EventArgs e) { closed = true; fetchCancellation?.Cancel(); base.OnClosed(e); }
    }
}
