using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    /// <summary>引导和模型设置共用同一份账号、分组和个人密钥选择界面。</summary>
    public partial class YegouSetupPanel : UserControl {
        CancellationTokenSource? pending;
        bool manual;
        readonly ModelProfileFields profile = new();
        internal event Action? Changed;
        internal event Action? SessionChanged;
        internal event Action? AutoUseRequested;
        internal bool Busy => pending != null;
        internal bool Ready => !Busy && Model.Length > 0 && (manual
            ? !string.IsNullOrWhiteSpace(KeyBox.Text) : YegouApi.IsConnected && Group != null);
        IReadOnlyList<string> personalModels = [];
        bool filling;
        YegouGroup? Group => Groups.SelectedItem as YegouGroup;
        string Model => manual ? ModelId.Text?.Trim() ?? "" : Models.SelectedItem as string ?? "";

        public YegouSetupPanel() {
            InitializeComponent();
            Details.Content = profile;
            profile.Bind(ModelId, new("", "", "", true));
            profile.Changed += () => {
                Summary.Text = "模型参数  ·  " + profile.Summary;
                Changed?.Invoke();
            };
            Groups.SelectionChanged += (_, _) => {
                if (filling) return;
                FillModels(Group?.Models ?? [], null);
                if (Group != null) Message(Model.Length == 0 ? "请确认该组支持工具调用的对话模型。" : "");
            };
            Models.SelectionChanged += (_, _) => {
                if (manual && Models.SelectedItem is string id) {
                    ModelId.Text = id;
                    profile.Flush();
                }
                if (!manual && Group is { } group && group.Models.Contains(Model))
                    profile.Load(YegouApi.CreateDraft(group, Model));
                Details.IsVisible = Model.Length > 0;
                Price.IsVisible = !manual && Group != null && Model.Length > 0;
                Price.Text = Price.IsVisible ? Group!.Price(Model) : "";
                Changed?.Invoke();
            };
            KeyBox.TextChanged += (_, _) => {
                personalModels = [];
                FillModels([], null);
                Message("");
                QueueLookup();
            };
            ModelId.TextChanged += (_, _) => {
                if (Models.SelectedItem is string id && id != Model) Models.SelectedItem = null;
                if (manual) Details.IsVisible = Model.Length > 0;
                Changed?.Invoke();
            };
        }

        internal void Cancel() { lookup?.Cancel(); pending?.Cancel(); }
        void CancelOperation(object? sender, RoutedEventArgs e) => Cancel();
        internal void Clear() {
            Cancel();
            personalModels = [];
            KeyBox.Text = ModelId.Text = "";
            Details.IsVisible = Details.IsExpanded = false;
            profile.Load(new("", "", "", true));
            Groups.ItemsSource = null;
            FillModels([], null);
            Message("");
        }

        internal void RefreshSession() => SetMode(false);
        void Switch(object? sender, RoutedEventArgs e) => SetMode(!manual);
        void SetMode(bool useKey) {
            Clear();
            manual = useKey;
            SwitchButton.Content = manual ? "改用账号授权" : "个人密钥";
            SwitchButton.IsVisible = OperatingSystem.IsWindows();
            Manual.IsVisible = ModelId.IsVisible = manual;
            UpdateAccount();
            if (!manual && YegouApi.IsConnected) _ = LoadAsync(false, refresh: false);
        }

        void UpdateAccount() {
            bool connected = YegouApi.IsConnected;
            LoginButton.IsVisible = RegisterButton.IsVisible = !manual && !connected;
            RefreshButton.IsVisible = DisconnectButton.IsVisible = !manual && connected;
            Groups.IsVisible = !manual && connected && Groups.ItemCount > 0;
            Help.Text = manual ? $"输入后将自动获取模型。密钥由 Windows 加密保存，仅用于 {YegouApi.Endpoint}。"
                : connected ? "已连接野狗 API。已自动获取模型，调用前请确认分组倍率和价格。"
                : $"浏览器授权后，助手可使用你的套餐或余额，应用没有单独的消费上限。新注册使用邀请码 {YegouApi.Affiliate}。"
                    + (OperatingSystem.IsWindows() ? "" : "本次登录仅在应用运行期间有效。");
            Changed?.Invoke();
        }

        void Message(string message) {
            Status.Text = message;
            Status.IsVisible = message.Length > 0;
        }

        void FillModels(IReadOnlyList<string> models, string? previous, bool suggest = true) {
            Models.ItemsSource = models;
            Models.SelectedItem = string.IsNullOrEmpty(previous) ? (suggest ? AgentModelProfile.Suggest(models) : null) :
                models.Contains(previous) ? previous : null;
            Models.IsVisible = models.Count > 0;
            Changed?.Invoke();
        }

        static Task<bool> OpenBrowser(string url) {
            OS.OpenWeb(url);
            return Task.FromResult(true);
        }
        void OpenKeys(object? sender, RoutedEventArgs e) {
            try { OS.OpenWeb(YegouApi.Issuer + "/console/token"); }
            catch { Message("无法打开浏览器，请在野狗 API 站点管理个人令牌。"); }
        }
        string ReadKey() {
            string key = KeyBox.Text?.Trim() ?? "";
            if (key.Length == 0 || key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
                throw new ArgumentException("请输入完整的个人 API Key。");
            return key;
        }

        internal void OpenRegistration() {
            try {
                OS.OpenWeb(YegouApi.SignUpUrl);
                Message("注册完成后请返回这里，点击“授权登录”自动获取模型。");
            } catch { Message($"无法打开浏览器，请手动访问 {YegouApi.SignUpUrl}"); }
        }
        void Register(object? sender, RoutedEventArgs e) => OpenRegistration();
        internal Task AuthorizeAsync() => LoadAsync(!YegouApi.IsConnected);
        async void Login(object? sender, RoutedEventArgs e) => await AuthorizeAsync();
        async void Load(object? sender, RoutedEventArgs e) => await LoadAsync(false);
        CancellationTokenSource? lookup;
        async void QueueLookup() {
            lookup?.Cancel();
            if (!manual || Busy || KeyBox.Text?.Trim() is not { Length: >= 16 } key || key.Any(char.IsWhiteSpace)) return;
            using var delay = lookup = new CancellationTokenSource();
            try {
                await Task.Delay(900, delay.Token);
                if (!delay.IsCancellationRequested && IsEffectivelyVisible && manual) await LoadAsync(false);
            } catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(lookup, delay)) lookup = null; }
        }
        async Task LoadAsync(bool login, bool refresh = true) {
            lookup?.Cancel();
            bool autoUse = false;
            await RunAsync(async ct => {
                string previous = Model;
                if (manual) {
                    var ids = await YegouApi.GetModelsAsync(ReadKey(), ct);
                    ct.ThrowIfCancellationRequested();
                    personalModels = ids;
                    FillModels(ids, previous);
                    Message(ids.Count == 0 ? "没有可列出的模型，请手动输入模型 ID。" : "");
                    return;
                }
                if (login) {
                    Message("请在系统浏览器中完成授权，然后返回 NEXTUTAU。");
                    await YegouApi.LoginAsync(OpenBrowser, ct);
                    Message("正在获取分组和模型…");
                }
                string? id = Group?.Id;
                var groups = await YegouApi.GetGroupsAsync(ct, refresh);
                ct.ThrowIfCancellationRequested();
                var choice = YegouApi.ChooseModel(groups, id, previous);
                filling = true;
                try {
                    Groups.ItemsSource = groups;
                    Groups.SelectedItem = choice.Group;
                    FillModels(Group?.Models ?? [], choice.Model, suggest: false);
                } finally { filling = false; }
                Message(groups.Count == 0 ? "账号暂无可用模型。" :
                    Group == null ? id != null ? "原分组已不可用，请重新选择。" : "请确认计费分组，模型参数会自动填好。" :
                    Model.Length == 0 ? "请选择支持工具调用的对话模型。" : "");
                autoUse = (login || !refresh) && YegouApi.CanAutoUse(choice.Group, choice.Model);
            });
            if (autoUse && Ready && IsEffectivelyVisible) AutoUseRequested?.Invoke();
        }

        async void Disconnect(object? sender, RoutedEventArgs e) {
            if (TopLevel.GetTopLevel(this) is not Window owner ||
                    await MessageBox.Show(owner, "撤销此设备的野狗 API 授权？已保存的模型设置会保留。", "断开连接",
                        MessageBox.MessageBoxButtons.YesNo) != MessageBox.MessageBoxResult.Yes) return;
            await RunAsync(async ct => {
                bool confirmed = await YegouApi.DisconnectAsync(ct);
                Groups.ItemsSource = null;
                FillModels([], null);
                Message(confirmed ? "" : "本机已断开，请在野狗 API 的“已授权应用”中确认撤销。");
            });
        }

        async Task RunAsync(Func<CancellationToken, Task> action) {
            if (Busy) return;
            using var source = new CancellationTokenSource();
            bool connected = YegouApi.IsConnected;
            pending = source;
            Form.IsEnabled = false;
            CancelButton.IsVisible = true;
            Message("正在连接野狗 API…");
            Changed?.Invoke();
            try { await action(source.Token); }
            catch (OperationCanceledException) { Message("操作已取消或超时。"); }
            catch (ArgumentException) { Message(manual ? "请检查个人 API Key。" : "野狗 API 授权数据无效，请重新登录。"); }
            catch (InvalidOperationException e) when (e.Message.Contains("野狗 API", StringComparison.Ordinal)) { Message(e.Message); }
            catch (Exception) { Message("无法连接野狗 API，请检查网络、账号权限和系统时间。"); }
            finally {
                pending = null;
                Form.IsEnabled = true;
                CancelButton.IsVisible = false;
                UpdateAccount();
                if (connected != YegouApi.IsConnected) SessionChanged?.Invoke();
            }
        }

        internal AgentModelConfiguration Selection(bool save) {
            if (Busy) throw new ArgumentException("请等待连接完成或取消操作。");
            if (Model.Length == 0 || Model.Any(char.IsControl)) throw new ArgumentException("请先选择可用模型。");
            if (!manual) {
                if (Group == null || !YegouApi.IsConnected) throw new ArgumentException("请登录并选择分组。");
                var configured = profile.Apply(YegouApi.CreateDraft(Group, Model));
                return save ? YegouApi.SaveModel(Group, Model, configured) : configured;
            }
            string key = ReadKey();
            if (!save) return profile.Apply(new(YegouApi.Endpoint, Model, key, true));
            AgentModelCatalog.MigrateLegacyIfNeeded();
            var channel = new AgentModelChannel(AgentModelCatalog.NewChannelId(), "野狗 API", YegouApi.Endpoint).WithNewKey(key);
            var model = profile.Apply(channel.CreateModelDraft(Model));
            YegouApi.SaveChannelModels(channel, model, personalModels);
            return model;
        }
    }
}
