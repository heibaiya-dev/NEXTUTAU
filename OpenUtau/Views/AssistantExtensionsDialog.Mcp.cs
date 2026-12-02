using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Extensions;

namespace OpenUtau.App.Views {
    public partial class AssistantExtensionsDialog {
        CancellationTokenSource? testing;
        bool refreshingServers;
        string? serverId;
        sealed record ServerDraft(string Name, bool Stdio, bool Enabled, string Url, string Command, string Args, string Headers, string Environment);
        readonly Dictionary<string, ServerDraft> serverDrafts = new();
        static string Pretty<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
        ServerDraft Fields() => new(McpNameBox.Text ?? "", TransportBox.SelectedIndex == 1, McpEnabled.IsChecked == true,
            McpUrlBox.Text ?? "", McpCommandBox.Text ?? "", McpArgsBox.Text ?? "", McpHeadersBox.Text ?? "", McpEnvironmentBox.Text ?? "");
        void RememberServer() => serverDrafts[serverId ?? ""] = Fields();
        void ShowServer(Entry<AgentMcpServer>? selected) {
            serverId = selected?.Value.Id;
            var s = selected?.Value ?? new AgentMcpServer();
            var draft = serverDrafts.GetValueOrDefault(serverId ?? "") ?? new ServerDraft(s.Name, s.Transport == AgentMcpTransport.Stdio,
                s.Enabled, s.Url, s.Command, Pretty(s.Arguments), Pretty(s.Headers), Pretty(s.Environment));
            McpTitle.Text = selected == null ? "新服务" : "编辑服务";
            McpNameBox.Text = draft.Name; TransportBox.SelectedIndex = draft.Stdio ? 1 : 0; McpEnabled.IsChecked = draft.Enabled;
            McpUrlBox.Text = draft.Url; McpCommandBox.Text = draft.Command; McpArgsBox.Text = draft.Args;
            McpHeadersBox.Text = draft.Headers; McpEnvironmentBox.Text = draft.Environment;
            DeleteMcpButton.IsEnabled = selected != null; McpResultPanel.IsVisible = false; UpdateTransport();
        }
        void UpdateTransport() { HttpFields.IsVisible = TransportBox.SelectedIndex != 1; StdioFields.IsVisible = !HttpFields.IsVisible; }
        void LoadServers(string? select = null) {
            refreshingServers = true;
            try {
                var rows = servers.List().Select(s => new Entry<AgentMcpServer>(s.Name, $"{s.Transport} · {(s.Enabled ? "已启用" : "已停用")}", s)).ToArray();
                McpList.ItemsSource = rows; var active = rows.FirstOrDefault(r => r.Value.Id == select) ?? rows.FirstOrDefault();
                McpList.SelectedItem = active; McpCountText.Text = $"服务 · {rows.Length}"; NoMcpText.IsVisible = rows.Length == 0;
                ShowServer(active);
            } catch (Exception ex) { SetStatus(1, ex.Message); SaveMcpButton.IsEnabled = false; }
            finally { refreshingServers = false; }
        }
        AgentMcpServer ReadServer() {
            var d = Fields();
            static T Json<T>(string text, T empty) where T : class => string.IsNullOrWhiteSpace(text) ? empty
                : JsonSerializer.Deserialize<T>(text) ?? throw new JsonException();
            try {
                return new AgentMcpServer { Id = serverId ?? "", Name = d.Name.Trim(), Enabled = d.Enabled,
                    Transport = d.Stdio ? AgentMcpTransport.Stdio : AgentMcpTransport.Http, Url = d.Url.Trim(), Command = d.Command.Trim(),
                    Arguments = d.Stdio ? Json(d.Args, Array.Empty<string>()) : Array.Empty<string>(),
                    Environment = d.Stdio ? Json(d.Environment, new Dictionary<string,string>()) : new(),
                    Headers = d.Stdio ? new() : Json(d.Headers, new Dictionary<string,string>()) };
            } catch (JsonException) { throw new ArgumentException("启动参数须为字符串数组；请求头和环境变量须为键、值均为字符串的 JSON 对象。"); }
        }
        void OnNewMcp(object? sender, RoutedEventArgs e) {
            RememberServer(); refreshingServers = true;
            try { McpList.SelectedItem = null; ShowServer(null); } finally { refreshingServers = false; }
            McpNameBox.Focus();
        }
        void OnSaveMcp(object? sender, RoutedEventArgs e) {
            try { var saved = servers.Save(ReadServer()); serverDrafts.Remove(serverId ?? ""); LoadServers(saved.Id); SetStatus(1, "已保存服务配置，未建立连接。"); }
            catch (Exception ex) { SetStatus(1, ex.Message); }
        }
        async void OnDeleteMcp(object? sender, RoutedEventArgs e) {
            string? id = serverId;
            if (id == null || await MessageBox.Show(this, "从本机移除此 MCP 服务及其连接配置？", "删除服务", MessageBox.MessageBoxButtons.YesNo) != MessageBox.MessageBoxResult.Yes || closed) return;
            try { servers.Remove(id); serverDrafts.Remove(id); LoadServers(); SetStatus(1, "已删除服务。"); } catch (Exception ex) { SetStatus(1, ex.Message); }
        }
        async void OnTestMcp(object? sender, RoutedEventArgs e) {
            if (testing != null) { testing.Cancel(); return; }
            using var cts = new CancellationTokenSource(); testing = cts;
            McpFields.IsEnabled = McpList.IsEnabled = McpEnabled.IsEnabled = NewMcpButton.IsEnabled = SaveMcpButton.IsEnabled = DeleteMcpButton.IsEnabled = false;
            TestMcpButton.Content = "取消测试"; McpResultPanel.IsVisible = false; SetStatus(1, "正在连接并读取工具清单…");
            try {
                var result = await testMcp(ReadServer(), cts.Token);
                if (closed) return;
                McpResultText.Text = result.Message + (result.ToolNames.Count == 0 ? "" : "\n" + string.Join(" · ", result.ToolNames));
                McpResultPanel.IsVisible = true; SetStatus(1, result.Ok ? "连接测试结束，未执行工具。" : result.Message);
            } catch (OperationCanceledException) { if (!closed) SetStatus(1, "已取消连接测试。"); }
            catch (Exception ex) { if (!closed) SetStatus(1, ex is ArgumentException ? ex.Message : "无法连接 MCP 服务。"); }
            finally {
                testing = null;
                if (!closed) { TestMcpButton.Content = "测试并查看工具"; McpFields.IsEnabled = McpList.IsEnabled = McpEnabled.IsEnabled = NewMcpButton.IsEnabled = SaveMcpButton.IsEnabled = true; DeleteMcpButton.IsEnabled = serverId != null; }
            }
        }
    }
}
