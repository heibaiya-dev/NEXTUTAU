using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class AssistantModelDialog : Window {
        CancellationTokenSource? testCancellation;
        bool closed;

        public AssistantModelDialog() {
            InitializeComponent();
            UseLlmSwitch.IsChecked = Preferences.Default.AssistantUseLlm;
            EndpointBox.Text = Preferences.Default.AssistantLlmEndpoint;
            ModelBox.Text = Preferences.Default.AssistantLlmModel;
            KeyBox.Text = Preferences.Default.AssistantLlmKey;
            ReasoningEffortBox.SelectedIndex = Preferences.Default.AssistantLlmReasoningEffort switch {
                "low" => 1,
                "medium" => 2,
                "high" => 3,
                _ => 0,
            };

            // A successful test only applies to the exact fields that were tested.
            UseLlmSwitch.IsCheckedChanged += OnConfigurationChanged;
            EndpointBox.TextChanged += OnConfigurationChanged;
            ModelBox.TextChanged += OnConfigurationChanged;
            KeyBox.TextChanged += OnConfigurationChanged;
            ReasoningEffortBox.SelectionChanged += OnConfigurationChanged;
        }

        AgentModelConfiguration ReadConfiguration() => new(
            EndpointBox.Text?.Trim() ?? string.Empty,
            ModelBox.Text?.Trim() ?? string.Empty,
            KeyBox.Text?.Trim() ?? string.Empty,
            UseLlmSwitch.IsChecked == true,
            (ReasoningEffortBox.SelectedItem as ComboBoxItem)?.Tag as string);

        void OnConfigurationChanged(object? sender, RoutedEventArgs args) {
            StatusPanel.IsVisible = false;
        }

        void ShowStatus(string text) {
            StatusText.Text = text;
            StatusPanel.IsVisible = true;
        }

        void SetTesting(bool testing) {
            TestButton.IsEnabled = !testing;
            SaveButton.IsEnabled = !testing;
            UseLlmSwitch.IsEnabled = !testing;
            EndpointBox.IsEnabled = !testing;
            ModelBox.IsEnabled = !testing;
            KeyBox.IsEnabled = !testing;
            ReasoningEffortBox.IsEnabled = !testing;
        }

        async void OnTestClick(object? sender, RoutedEventArgs args) {
            var configuration = ReadConfiguration();
            if (!configuration.IsValid) {
                ShowStatus(configuration.ValidationError);
                return;
            }

            SetTesting(true);
            ShowStatus("正在请求模型并检查回复…");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            testCancellation = cancellation;
            try {
                // Read an isolated form snapshot: never write unsaved values into global prefs.
                using var client = new AgentModelClient(configuration);
                var specs = AssistantToolRegistryPort.Shared.Specs;
                var turn = await client.CompleteAsync(
                    new[] {
                        AgentMessage.System("你是编辑助手。请根据请求调用提供的工具；不要执行或编造其他操作。"),
                        AgentMessage.User("返回工程概况"),
                    },
                    specs,
                    cancellation.Token);
                bool recognizedToolCall = turn.ToolCalls.Any(call =>
                    specs.Any(spec => string.Equals(spec.Name, call.Name, StringComparison.Ordinal)));
                if (!closed) {
                    if (recognizedToolCall) {
                        ShowStatus("连接成功：模型已返回可识别的工具调用（未执行工具）。");
                    } else if (!string.IsNullOrWhiteSpace(turn.Text)) {
                        ShowStatus("连接成功：模型已返回回复，但尚未验证工具调用能力。");
                    } else {
                        ShowStatus("服务已返回，但模型没有有效回复或可识别的工具调用。");
                    }
                }
            } catch (OperationCanceledException) {
                if (!closed) {
                    ShowStatus("连接测试超时，请检查地址、网络或模型服务状态。");
                }
            } catch (HttpRequestException e) {
                if (!closed) {
                    ShowStatus("连接测试失败：网络请求错误。" + Redact(e.Message, configuration.ApiKey));
                }
            } catch (JsonException) {
                if (!closed) {
                    ShowStatus("连接测试失败：服务返回的内容不是有效的模型响应 JSON。");
                }
            } catch (Exception e) {
                if (!closed) {
                    ShowStatus("连接测试失败：" + DescribeFailure(e, configuration.ApiKey));
                }
            } finally {
                testCancellation = null;
                if (!closed) {
                    SetTesting(false);
                }
            }
        }

        // Never log credentials or display a server body that might echo the API key.
        static string DescribeFailure(Exception error, string apiKey) {
            const string httpPrefix = "模型请求失败 HTTP ";
            if (error.Message.StartsWith(httpPrefix, StringComparison.Ordinal)) {
                string remainder = error.Message.Substring(httpPrefix.Length);
                string status = new string(remainder.TakeWhile(char.IsDigit).ToArray());
                string advice = status switch {
                    "401" => "请检查 API Key 是否正确。",
                    "403" => "请检查 API Key 的权限。",
                    "404" => "请检查 API 地址和模型名称。",
                    "429" => "请求受到限流，请稍后再试。",
                    _ => "请检查模型服务、API 地址和模型名称。",
                };
                return $"模型服务返回 HTTP {status}。{advice}";
            }
            return Redact(error.Message, apiKey);
        }

        static string Redact(string message, string apiKey) =>
            string.IsNullOrEmpty(apiKey) ? message : message.Replace(apiKey, "[已隐藏]", StringComparison.Ordinal);

        void OnSaveClick(object? sender, RoutedEventArgs args) {
            var configuration = ReadConfiguration();
            if (!configuration.IsValid) {
                ShowStatus(configuration.ValidationError);
                return;
            }
            // Only the four model fields are changed; unrelated in-memory preferences survive.
            Preferences.Default.AssistantUseLlm = configuration.Enabled;
            Preferences.Default.AssistantLlmEndpoint = configuration.Endpoint;
            Preferences.Default.AssistantLlmModel = configuration.Model;
            Preferences.Default.AssistantLlmKey = configuration.ApiKey;
            Preferences.Default.AssistantLlmReasoningEffort = configuration.ReasoningEffort ?? string.Empty;
            Preferences.Save();
            Close(true);
        }

        void OnCancelClick(object? sender, RoutedEventArgs args) {
            Close(false);
        }

        protected override void OnClosed(EventArgs e) {
            closed = true;
            testCancellation?.Cancel();
            base.OnClosed(e);
        }
    }
}
