using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    static class AssistantFormSizing {
        public static void Apply(Window window) => window.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(
            new Uri("avares://NEXTUTAU/Views/")) { Source = new Uri("avares://NEXTUTAU/Styles/AssistantControlSizing.axaml") });
    }

    sealed class AssistantChannelModelEditor : Window {
        readonly TextBox model = new() { PlaceholderText = "例如 deepseek-chat" };
        readonly TextBox name = new() { PlaceholderText = "留空则使用 API 模型名" };
        readonly TextBox context = new() { PlaceholderText = "0（未指定）" };
        readonly TextBox efforts = new() { PlaceholderText = "例如 low, medium, high" };
        readonly TextBox defaultEffort = new() { PlaceholderText = "留空跟随服务默认" };
        readonly TextBox extra = new() { AcceptsReturn = true, MinHeight = 64, MaxHeight = 140, TextWrapping = TextWrapping.Wrap, PlaceholderText = "{}" };
        readonly CheckBox enabled = new() { Content = "启用此模型" };
        readonly CheckBox demote = new() { Content = new TextBlock { Text = "将非首位系统消息转为普通消息", TextWrapping = TextWrapping.Wrap } };
        readonly SelectableTextBlock status = new() { TextWrapping = TextWrapping.Wrap };
        readonly string id;
        readonly HashSet<string> used;
        CancellationTokenSource? cancelTest;
        bool closed;

        public AssistantChannelModelEditor(AgentModelConfiguration? source, IEnumerable<(string Id,string Model)> existing,
                Func<AgentModelConfiguration,AgentModelConfiguration> resolve, AgentModelConfiguration? defaults = null) {
            AssistantFormSizing.Apply(this);
            id = source?.Id ?? AgentModelCatalog.NewModelId();
            used = existing.Where(m => m.Id != id).Select(m => m.Model).ToHashSet(StringComparer.Ordinal);
            Title = source == null ? "添加模型" : "编辑模型";
            source ??= defaults;
            Width = 502; Height = 580; MinWidth = 390; MinHeight = 345; WindowStartupLocation = WindowStartupLocation.CenterOwner;
            model.Text = source?.Model; name.Text = source?.DisplayName;
            context.Text = source?.ContextWindow > 0 ? source.ContextWindow.ToString(CultureInfo.InvariantCulture) : "";
            efforts.Text = source == null ? "" : string.Join(", ", source.ReasoningEfforts);
            defaultEffort.Text = source?.ReasoningEffort; extra.Text = source?.ExtraBodyJson;
            enabled.IsChecked = source?.Enabled ?? true; demote.IsChecked = source?.DemoteNonLeadingSystem ?? false;
            var fields = new StackPanel { Spacing = 10, Margin = new Thickness(0,0,5,0), Children = {
                Field("API 模型名", model), Field("展示名（可选）", name), Field("上下文窗口（tokens）", context),
                Field("可选思考档位（逗号分隔）", efforts), Field("默认思考档位", defaultEffort), enabled,
                new Expander { Header = "高级请求设置", Content = new StackPanel { Spacing = 7, Children = { Field("请求体额外 JSON 参数", extra), demote } } },
                status,
            } };
            var cancel = new Button { Content = "取消" };
            var save = new Button { Content = "确认模型", Classes = { "accent" } };
            var test = new Button { Content = "测试连接" };
            cancel.Click += (_, _) => Close(null);
            save.Click += (_, _) => { try { Close(Read()); } catch (ArgumentException ex) { status.Text = ex.Message; } };
            test.Click += async (_, _) => {
                if (cancelTest != null) return;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)); cancelTest = cts;
                test.IsEnabled = false;
                try {
                    var config = resolve(Read()); config.ThrowIfInvalid();
                    status.Text = "正在发送不带工具的测试请求…";
                    using var client = new AgentModelClient(config);
                    await client.CompleteAsync(new[] { AgentMessage.User("请回复：连接正常。") }, Array.Empty<AssistantToolSpec>(), cts.Token);
                    if (!closed) status.Text = "连接成功，未执行任何工具。";
                } catch (AgentModelException ex) { if (!closed) status.Text = ex.Message + "\n" + ex.DisplayDiagnostic; }
                catch (OperationCanceledException) { if (!closed) status.Text = "测试超时或已取消。"; }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { if (!closed) status.Text = ex.Message; }
                finally { cancelTest = null; if (!closed) test.IsEnabled = true; }
            };
            var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12, Margin = new Thickness(18) };
            var header = new TextBlock { Text = Title, FontSize = 22, FontWeight = FontWeight.SemiBold };
            var scroll = new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
            var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 8, Children = { test, cancel, save } };
            Grid.SetColumn(cancel, 2); Grid.SetColumn(save, 3); Grid.SetRow(scroll, 1); Grid.SetRow(footer, 2);
            grid.Children.Add(header); grid.Children.Add(scroll); grid.Children.Add(footer); Content = grid;
        }

        static StackPanel Field(string title, TextBox input) {
            Avalonia.Automation.AutomationProperties.SetName(input, title);
            return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold }, input } };
        }
        AgentModelConfiguration Read() {
            string api = model.Text?.Trim() ?? "";
            if (api.Length == 0 || used.Contains(api)) throw new ArgumentException("请填写未在本渠道重复的 API 模型名。");
            var effortList = AgentModelCatalog.NormalizeEfforts(efforts.Text).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var choice = defaultEffort.Text?.Trim();
            if (!string.IsNullOrEmpty(choice) && !effortList.Contains(choice)) throw new ArgumentException("默认档位必须是模型声明的可选档位之一。");
            int window = 0;
            if (!string.IsNullOrWhiteSpace(context.Text) && !int.TryParse(context.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out window))
                throw new ArgumentException("上下文窗口须为非负整数。");
            var config = new AgentModelConfiguration("", api, "", enabled.IsChecked == true, string.IsNullOrEmpty(choice) ? null : choice) {
                Id = id, DisplayName = name.Text?.Trim() ?? "", ContextWindow = window, ReasoningEfforts = effortList,
                ExtraBodyJson = extra.Text?.Trim(), DemoteNonLeadingSystem = demote.IsChecked == true,
            };
            if (!config.HasValidExtraBody) throw new ArgumentException("额外请求参数须为 JSON 对象。");
            return config;
        }
        protected override void OnClosed(EventArgs e) { closed = true; cancelTest?.Cancel(); base.OnClosed(e); }
    }

    sealed class AssistantModelDiscoveryDialog : Window {
        public AssistantModelDiscoveryDialog(string[] ids, IReadOnlySet<string>? added = null) {
            AssistantFormSizing.Apply(this);
            Title = "从供应商获取模型"; Width = 440; Height = 480; MinWidth = 330; MinHeight = 250; WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var existing = added ?? new HashSet<string>(StringComparer.Ordinal);
            var selected = new HashSet<string>(StringComparer.Ordinal);
            var search = new TextBox { PlaceholderText = "搜索模型 ID" };
            var list = new ListBox();
            // 全局样式把 CheckBox 模板的根 Grid 固定为 20×20（列表里只放方框）。
            // 模型名放在复选框旁边而不是 Content 里，否则会被裁成只剩方框。
            list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>()) {
                Setters = {
                    new Setter(Layoutable.HeightProperty, double.NaN),
                    new Setter(Layoutable.MinHeightProperty, 28d),
                },
            });
            var add = new Button { Content = "添加所选 · 0", Classes = { "accent" }, IsEnabled = false };
            var cancel = new Button { Content = "取消" };
            var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
            var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 8, Margin = new Thickness(16) };
            void Refresh() {
                list.ItemsSource = ids.Where(id => id.Contains(search.Text ?? "", StringComparison.OrdinalIgnoreCase)).Take(200).Select(id => {
                    bool isAdded = existing.Contains(id);
                    var toggle = new CheckBox { IsChecked = selected.Contains(id), IsEnabled = !isAdded };
                    var label = new TextBlock {
                        Text = isAdded ? $"{id}（已添加）" : id,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    toggle.IsCheckedChanged += (_, _) => {
                        if (toggle.IsChecked == true) selected.Add(id); else selected.Remove(id);
                        add.Content = $"添加所选 · {selected.Count}"; add.IsEnabled = selected.Count > 0;
                    };
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
                    row.Children.Add(toggle); Grid.SetColumn(label, 1); row.Children.Add(label);
                    return row;
                }).ToArray();
                hint.Text = "供应商返回的模型都已在本渠道中。";
                hint.IsVisible = ids.Length > 0 && ids.All(existing.Contains);
            }
            search.TextChanged += (_, _) => Refresh(); Refresh();
            add.Click += (_, _) => Close(selected.Order(StringComparer.OrdinalIgnoreCase).ToArray());
            cancel.Click += (_, _) => Close(null);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, add } };
            var footer = new StackPanel { Spacing = 6, Children = { hint, buttons } };
            Grid.SetRow(list, 1); Grid.SetRow(footer, 2);
            grid.Children.Add(search); grid.Children.Add(list); grid.Children.Add(footer); Content = grid;
        }
    }
}
