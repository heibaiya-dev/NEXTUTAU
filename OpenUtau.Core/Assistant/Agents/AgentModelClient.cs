using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    public sealed record AgentMessage(string Role, string? Content,
        string? ToolCallId = null, string? ToolName = null,
        JsonElement? OriginalAssistantMessage = null) {
        public static AgentMessage System(string text) => new("system", text);
        public static AgentMessage User(string text) => new("user", text);
        public static AgentMessage Assistant(string text) => new("assistant", text);
        public static AgentMessage Assistant(AgentModelTurn turn) =>
            new("assistant", turn.Text, OriginalAssistantMessage: turn.OriginalMessage);
        public static AgentMessage Tool(string id, string name, string text) => new("tool", text, id, name);
    }

    public sealed record AgentModelToolCall(string Id, string Name, string ArgumentsJson);
    public sealed record AgentModelTurn(
        string Text,
        IReadOnlyList<AgentModelToolCall> ToolCalls,
        JsonElement? OriginalMessage = null);

    /// <summary>
    /// 有状态的大模型会话。每次调用都携带该智能体自己的完整消息历史与工具结果，
    /// 因而可以观察、修正和继续，而不是一次性生成固定计划。
    /// </summary>
    public sealed class AgentModelClient : IDisposable {
        static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(90) };
        readonly AgentModelConfiguration configuration;
        readonly HttpClient http;

        public AgentModelClient(AgentModelConfiguration configuration, HttpClient? http = null) {
            configuration.ThrowIfInvalid();
            this.configuration = configuration;
            this.http = http ?? SharedHttp;
        }

        public async Task<AgentModelTurn> CompleteAsync(
                IReadOnlyList<AgentMessage> messages,
                IReadOnlyList<AssistantToolSpec> tools,
                CancellationToken cancellationToken) {
            var payload = BuildRequest(messages, tools);
            using var request = new HttpRequestMessage(HttpMethod.Post, ComposeUrl(configuration.Endpoint)) {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + configuration.ApiKey);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode) {
                // A provider may echo Authorization, credentials, or user content in
                // its response body. Exceptions reach task logs, so never include it.
                throw new InvalidOperationException($"模型请求失败 HTTP {(int)response.StatusCode}。");
            }
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Parse(body);
        }

        string BuildRequest(IReadOnlyList<AgentMessage> messages, IReadOnlyList<AssistantToolSpec> tools) {
            using var buffer = new MemoryStream();
            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            writer.WriteString("model", configuration.Model);
            if (!string.IsNullOrWhiteSpace(configuration.ReasoningEffort)) {
                writer.WriteString("reasoning_effort", configuration.ReasoningEffort);
            }
            writer.WriteBoolean("stream", false);
            writer.WriteNumber("temperature", 0.2);
            writer.WriteStartArray("messages");
            foreach (var message in messages) {
                // Replay the assistant message itself, including null content, tool_calls,
                // and any provider-specific continuation fields, before tool results.
                if (message.Role == "assistant" && message.OriginalAssistantMessage is JsonElement original) {
                    original.WriteTo(writer);
                    continue;
                }
                writer.WriteStartObject();
                writer.WriteString("role", message.Role);
                writer.WriteString("content", message.Content);
                if (!string.IsNullOrWhiteSpace(message.ToolCallId)) {
                    writer.WriteString("tool_call_id", message.ToolCallId);
                }
                // Chat Completions tool messages are identified by tool_call_id;
                // name is not part of their schema on strict OpenAI-compatible APIs.
                if (message.Role != "tool" && !string.IsNullOrWhiteSpace(message.ToolName)) {
                    writer.WriteString("name", message.ToolName);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("tools");
            foreach (var tool in tools) {
                writer.WriteStartObject();
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description);
                writer.WritePropertyName("parameters");
                using (var schema = JsonDocument.Parse(string.IsNullOrWhiteSpace(tool.ParametersSchemaJson)
                    ? "{\"type\":\"object\"}" : tool.ParametersSchemaJson)) {
                    schema.RootElement.WriteTo(writer);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteString("tool_choice", "auto");
            writer.WriteEndObject();
            // Flush before taking the buffer: using declarations dispose only after
            // the return expression has been evaluated.
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        static AgentModelTurn Parse(string payload) {
            using var doc = JsonDocument.Parse(payload);
            var choices = doc.RootElement.GetProperty("choices");
            if (choices.GetArrayLength() == 0) throw new InvalidOperationException("模型没有返回 choices。");
            var message = choices[0].GetProperty("message");
            if (!message.TryGetProperty("role", out var role)
                    || role.ValueKind != JsonValueKind.String || role.GetString() != "assistant") {
                throw new InvalidOperationException("模型返回的消息不是 assistant。");
            }
            string text = message.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String ? content.GetString() ?? string.Empty : string.Empty;
            var calls = new List<AgentModelToolCall>();
            if (message.TryGetProperty("tool_calls", out var toolCalls)
                    && toolCalls.ValueKind != JsonValueKind.Null) {
                if (toolCalls.ValueKind != JsonValueKind.Array) {
                    throw new InvalidOperationException("模型返回的 tool_calls 不是数组。");
                }
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var call in toolCalls.EnumerateArray()) {
                    if (call.ValueKind != JsonValueKind.Object
                            || !call.TryGetProperty("id", out var idElement)
                            || idElement.ValueKind != JsonValueKind.String
                            || string.IsNullOrWhiteSpace(idElement.GetString())
                            || !ids.Add(idElement.GetString()!)
                            || !call.TryGetProperty("type", out var type)
                            || type.ValueKind != JsonValueKind.String || type.GetString() != "function"
                            || !call.TryGetProperty("function", out var function)
                            || function.ValueKind != JsonValueKind.Object
                            || !function.TryGetProperty("name", out var nameElement)
                            || nameElement.ValueKind != JsonValueKind.String
                            || string.IsNullOrWhiteSpace(nameElement.GetString())
                            || !function.TryGetProperty("arguments", out var args)
                            || args.ValueKind != JsonValueKind.String) {
                        // Never manufacture an id or silently drop a call: either would
                        // make matching tool responses invalid on the next request.
                        throw new InvalidOperationException("模型返回了无效或重复的 tool call。");
                    }
                    calls.Add(new AgentModelToolCall(idElement.GetString()!, nameElement.GetString()!, args.GetString()!));
                }
            }
            return new AgentModelTurn(text, calls, message.Clone());
        }

        static string ComposeUrl(string endpoint) {
            string trimmed = endpoint.TrimEnd('/');
            return trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? trimmed : trimmed + "/chat/completions";
        }

        public void Dispose() { }
    }
}
