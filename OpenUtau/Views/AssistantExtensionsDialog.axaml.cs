using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Assistant.Extensions;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class AssistantExtensionsDialog : Window {
        sealed record Entry<T>(string Name, string Detail, T Value);
        readonly AgentSkillRegistry skills;
        readonly AgentMcpStore servers;
        readonly Preferences.SerializablePreferences preferences;
        readonly Action persistPreferences;
        readonly Func<AgentMcpServer, CancellationToken, Task<AgentMcpTestResult>> testMcp;
        readonly string[] status = { "从 Markdown、ZIP 或公开 Git 仓库导入技能。", "保存不会连接或启动服务。", "权限设置适用于本机所有工程。" };
        AgentSkillInfo? currentSkill;
        CancellationTokenSource? importing;
        bool refreshingSkills, closed;
        bool searchInitialized, clearSearchKey;

        public AssistantExtensionsDialog() : this(new AgentSkillRegistry(), AgentMcpStore.Default,
            Preferences.Default, Preferences.Save, AgentMcpManager.TestAsync) { }

        public AssistantExtensionsDialog(AgentSkillRegistry skills, AgentMcpStore servers,
                Preferences.SerializablePreferences preferences, Action persistPreferences,
                Func<AgentMcpServer, CancellationToken, Task<AgentMcpTestResult>> testMcp) {
            this.skills = skills;
            this.servers = servers;
            this.preferences = preferences;
            this.persistPreferences = persistPreferences;
            this.testMcp = testMcp;
            InitializeComponent();
            ExtensionTabs.SelectionChanged += (_, e) => {
                if (e.Source == ExtensionTabs) UpdateStatus();
            };
            SkillList.SelectionChanged += (_, e) => {
                if (!refreshingSkills && e.Source == SkillList) ShowSkill(SkillList.SelectedItem as Entry<AgentSkillInfo>);
            };
            McpList.SelectionChanged += (_, e) => {
                if (refreshingServers || e.Source != McpList) return;
                RememberServer();
                ShowServer(McpList.SelectedItem as Entry<AgentMcpServer>);
            };
            TransportBox.SelectionChanged += (_, _) => UpdateTransport();
            SearchEnabledSwitch.IsCheckedChanged += (_, _) => UpdateSearchFields();
            SearchModeBox.SelectionChanged += (_, _) => UpdateSearchFields();
            SearchProviderBox.SelectionChanged += (_, _) => {
                clearSearchKey = false;
                SearchKeyBox.Text = string.Empty;
                UpdateSearchFields();
            };
            FetchSwitch.IsChecked = preferences.AssistantFetchEnabled;
            CreateSkillsSwitch.IsChecked = preferences.AssistantAllowSkillCreation;
            DelegateSwitch.IsChecked = preferences.AssistantAllowSubAgents;
            var search = AgentWebSearchSettings.Load(preferences);
            SearchEnabledSwitch.IsChecked = search.Enabled;
            SearchModeBox.SelectedIndex = search.Mode == AgentWebSearchMode.Html ? 1 : 0;
            SearchEndpointBox.SelectedIndex = search.HtmlEndpoint == "www" ? 1 : 0;
            SearchProviderBox.SelectedIndex = (int)search.Provider;
            SearchCustomUrlBox.Text = search.CustomUrl;
            SearchCustomProtocolBox.SelectedIndex = (int)search.CustomProtocol;
            searchInitialized = true;
            UpdateSearchFields();
            LoadSkills();
            LoadServers(); // Both indices are local reads. Opening never tests a server.
            UpdateStatus();
        }

        void SetStatus(int tab, string text) {
            status[tab] = text;
            UpdateStatus();
        }

        void UpdateStatus() {
            int tab = ExtensionTabs.SelectedIndex;
            StatusText.Text = tab >= 0 && tab < status.Length ? status[tab] : string.Empty;
        }

        AgentWebSearchProvider SelectedSearchProvider => SearchProviderBox.SelectedIndex switch {
            1 => AgentWebSearchProvider.Brave,
            2 => AgentWebSearchProvider.Tavily,
            3 => AgentWebSearchProvider.Deepseek,
            4 => AgentWebSearchProvider.Custom,
            _ => AgentWebSearchProvider.Keenable,
        };

        void UpdateSearchFields() {
            if (!searchInitialized) return;
            bool enabled = SearchEnabledSwitch.IsChecked == true;
            bool html = SearchModeBox.SelectedIndex == 1;
            SearchSettingsPanel.IsVisible = enabled;
            SearchEndpointRow.IsVisible = enabled && html;
            SearchProviderRow.IsVisible = enabled && !html;
            SearchKeyPanel.IsVisible = enabled && !html;
            SearchCustomPanel.IsVisible = enabled && !html && SelectedSearchProvider == AgentWebSearchProvider.Custom;
            if (enabled && !html) {
                var provider = SelectedSearchProvider;
                SearchKeyHint.Text = AgentWebSearchSettings.KeyHint(provider);
                SearchKeyBox.PlaceholderText = AgentWebSearchSettings.KeyPlaceholder(preferences, provider);
                SearchClearKeyButton.IsVisible = AgentWebSearchSettings.HasKey(preferences, provider) && !clearSearchKey;
            }
        }

        void OnClearSearchKey(object? sender, RoutedEventArgs e) {
            clearSearchKey = true;
            SearchKeyBox.Text = string.Empty;
            SearchClearKeyButton.IsVisible = false;
            SearchKeyHint.Text = "保存后将清除此提供商已保存的 Key。";
        }

        bool LoadSkills(string? select = null) {
            try {
                var rows = skills.GetSkills().Select(info => new Entry<AgentSkillInfo>(info.Name,
                    info.BuiltIn ? "耳语调音 · 内置" : info.Enabled ? "已启用" : "已停用", info)).ToArray();
                var selected = rows.FirstOrDefault(row => row.Name == select) ?? rows.FirstOrDefault();
                refreshingSkills = true;
                try {
                    SkillList.ItemsSource = rows;
                    SkillList.SelectedItem = selected;
                } finally { refreshingSkills = false; }
                SkillCountText.Text = $"技能 · {rows.Length}";
                NoSkillsText.IsVisible = rows.Length == 0;
                return ShowSkill(selected);
            } catch (Exception ex) {
                AddSkillButton.IsEnabled = ToggleSkillButton.IsEnabled = DeleteSkillButton.IsEnabled = false;
                SkillCountText.Text = "技能";
                NoSkillsText.IsVisible = false;
                SetStatus(0, "无法读取技能目录：" + SkillError(ex));
                return false;
            }
        }

        bool ShowSkill(Entry<AgentSkillInfo>? selected) {
            currentSkill = selected?.Value;
            bool editable = currentSkill is { BuiltIn: false };
            DeleteSkillButton.IsVisible = ToggleSkillButton.IsVisible = editable;
            DeleteSkillButton.IsEnabled = ToggleSkillButton.IsEnabled = editable && importing == null;
            ToggleSkillButton.Content = currentSkill?.Enabled == true ? "停用技能" : "启用技能";
            SkillTitle.Text = currentSkill?.BuiltIn == true ? "耳语调音 · 内置" : currentSkill?.Name ?? "选择一个技能";
            SkillDescriptionText.Text = currentSkill?.Description;
            SkillBodyScroller.ScrollToHome();
            try { SkillBodyText.Text = currentSkill == null ? "使用「添加 skill」导入 Markdown、ZIP 或 Git 仓库。" : skills.Read(currentSkill.Name); }
            catch (Exception ex) { SkillBodyText.Text = "无法读取技能正文：" + SkillError(ex); return false; }
            return true;
        }

        async void OnAddSkill(object? sender, RoutedEventArgs e) {
            if (importing != null) return;
            var source = await new SkillImportDialog().ShowDialog<SkillImportDialog.Source>(this);
            if (source == SkillImportDialog.Source.None || closed) return;
            string? input = source == SkillImportDialog.Source.Git
                ? await SkillImportDialog.AskForRepository(this)
                : await FilePicker.OpenFile(this, "选择技能文件", new Avalonia.Platform.Storage.FilePickerFileType("技能文件（Markdown、ZIP）") { Patterns = new[] { "*.md", "*.zip" } });
            if (string.IsNullOrWhiteSpace(input) || closed) return;
            using var cts = new CancellationTokenSource();
            importing = cts; AddSkillButton.IsEnabled = false;
            ToggleSkillButton.IsEnabled = DeleteSkillButton.IsEnabled = false;
            SetStatus(0, source == SkillImportDialog.Source.Git ? "正在克隆并读取技能…" : "正在读取技能文件…");
            try {
                var importer = new AgentSkillImporter(skills);
                var result = source == SkillImportDialog.Source.Git
                    ? await importer.ImportGitAsync(input, cts.Token)
                    : await Task.Run(() => importer.ImportFile(input, cts.Token), cts.Token);
                if (!closed) {
                    LoadSkills(result.Imported.FirstOrDefault());
                    SetStatus(0, $"已导入 {result.Imported.Count} 个技能，跳过 {result.Skipped.Count} 个同名项。新导入技能默认停用，请阅读后再启用。");
                }
            } catch (OperationCanceledException) { }
            catch (Exception ex) { if (!closed) SetStatus(0, "导入失败：" + SkillError(ex)); }
            finally {
                importing = null;
                if (!closed) {
                    AddSkillButton.IsEnabled = true;
                    ToggleSkillButton.IsEnabled = DeleteSkillButton.IsEnabled = currentSkill is { BuiltIn: false };
                }
            }
        }

        void OnToggleSkill(object? sender, RoutedEventArgs e) {
            if (importing != null || currentSkill is not { BuiltIn: false } item) return;
            try {
                skills.SetEnabled(item.Name, !item.Enabled);
                if (LoadSkills(item.Name)) SetStatus(0, item.Enabled ? "技能已停用。" : "技能已启用。");
            } catch (Exception ex) { SetStatus(0, "未更新技能状态：" + SkillError(ex)); }
        }

        async void OnDeleteSkill(object? sender, RoutedEventArgs e) {
            if (importing != null || currentSkill is not { BuiltIn: false } item) return;
            var answer = await MessageBox.Show(this, $"从本机删除技能「{item.Name}」？也可以停用并保留正文。", "删除技能", MessageBox.MessageBoxButtons.YesNo);
            if (answer != MessageBox.MessageBoxResult.Yes || closed) return;
            try { skills.Remove(item.Name); if (LoadSkills()) SetStatus(0, $"已删除技能「{item.Name}」。"); }
            catch (Exception ex) { SetStatus(0, "未删除技能：" + SkillError(ex)); }
        }

        static string SkillError(Exception ex) => ex switch {
            UnauthorizedAccessException => "没有访问权限，请检查本机技能目录。",
            FileNotFoundException => "技能已被移除，请重新打开设置。",
            IOException => "请检查技能目录是否可写，以及文件是否被占用。",
            ArgumentException or InvalidOperationException or FormatException or InvalidDataException => ex.Message,
            _ => "请检查技能内容与本机目录后重试。",
        };

        void OnSavePermissions(object? sender, RoutedEventArgs e) {
            bool oldEnabled = preferences.AssistantWebSearchEnabled;
            string oldMode = preferences.AssistantWebSearchMode;
            string oldProvider = preferences.AssistantWebSearchProvider;
            string oldCustomUrl = preferences.AssistantWebSearchCustomUrl;
            string oldCustomProtocol = preferences.AssistantWebSearchCustomProtocol;
            string oldEndpoint = preferences.AssistantWebSearchEndpoint;
            string oldKeySlots = preferences.AssistantWebSearchKeySlots;
            bool oldFetch = preferences.AssistantFetchEnabled;
            bool oldCreateSkills = preferences.AssistantAllowSkillCreation;
            bool oldSubAgents = preferences.AssistantAllowSubAgents;
            try {
                var mode = SearchModeBox.SelectedIndex == 1 ? AgentWebSearchMode.Html : AgentWebSearchMode.Api;
                var protocol = SearchCustomProtocolBox.SelectedIndex switch {
                    1 => AgentSearchApiProtocol.Tavily,
                    2 => AgentSearchApiProtocol.Deepseek,
                    _ => AgentSearchApiProtocol.Brave,
                };
                AgentWebSearchSettings.Save(preferences, SearchEnabledSwitch.IsChecked == true, mode, SelectedSearchProvider,
                    SearchKeyBox.Text ?? string.Empty, clearSearchKey, SearchCustomUrlBox.Text ?? string.Empty, protocol,
                    SearchEndpointBox.SelectedIndex == 1 ? "www" : "cn");
                preferences.AssistantFetchEnabled = FetchSwitch.IsChecked == true;
                preferences.AssistantAllowSkillCreation = CreateSkillsSwitch.IsChecked == true;
                preferences.AssistantAllowSubAgents = DelegateSwitch.IsChecked == true;
                persistPreferences();
                clearSearchKey = false;
                SearchKeyBox.Text = string.Empty;
                UpdateSearchFields();
                SetStatus(2, "网页、搜索与技能权限已保存。");
            } catch (Exception ex) {
                preferences.AssistantWebSearchEnabled = oldEnabled;
                preferences.AssistantWebSearchMode = oldMode;
                preferences.AssistantWebSearchProvider = oldProvider;
                preferences.AssistantWebSearchCustomUrl = oldCustomUrl;
                preferences.AssistantWebSearchCustomProtocol = oldCustomProtocol;
                preferences.AssistantWebSearchEndpoint = oldEndpoint;
                preferences.AssistantWebSearchKeySlots = oldKeySlots;
                preferences.AssistantFetchEnabled = oldFetch;
                preferences.AssistantAllowSkillCreation = oldCreateSkills;
                preferences.AssistantAllowSubAgents = oldSubAgents;
                SetStatus(2, ex is ArgumentException or PlatformNotSupportedException or System.Security.Cryptography.CryptographicException
                    ? ex.Message : "权限未保存。请检查本机配置目录是否可写，再试一次。");
            }
        }

        void OnClose(object? sender, RoutedEventArgs e) => Close();
        protected override void OnClosed(EventArgs e) {
            closed = true;
            testing?.Cancel();
            importing?.Cancel();
            base.OnClosed(e);
        }
    }
}
