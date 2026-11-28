using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using Xunit;

namespace OpenUtau.Core.Assistant.Agents.Tests {
    public class OperationConversationTest {
        const string Calls = """
            {"choices":[{"message":{"role":"assistant","content":null,"reasoning_content":"trace","tool_calls":[
            {"id":"a","type":"function","function":{"name":"edit","arguments":"{\"n\":1}"}},
            {"id":"b","type":"function","function":{"name":"edit","arguments":"bad"}}]}}]}
            """;
        const string Final = """{"choices":[{"message":{"role":"assistant","content":"请确认。"}}]}""";
        sealed class Handler : HttpMessageHandler {
            public readonly List<string> Bodies = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                Bodies.Add(await request.Content!.ReadAsStringAsync(token));
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(Bodies.Count == 1 ? Calls : Final, Encoding.UTF8, "application/json"),
                };
            }
        }

        [Fact]
        public async Task ReplaysCallsAndResultsBeforeFinalAnswer() {
            var handler = new Handler();
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(new AgentModelConfiguration("https://unit.invalid/v1", "test", "key", true), http);
            int invoked = 0;
            var results = new List<AssistantToolResult>();
            var conversation = new OperationConversation(
                (history, token) => model.CompleteAsync(history, Array.Empty<AssistantToolSpec>(), token),
                step => { invoked++; return AssistantToolResult.Success("done"); },
                (_, result) => results.Add(result));
            Assert.Equal("请确认。", await conversation.RunAsync("test", AssistantContext.Empty, CancellationToken.None));
            Assert.Equal(1, invoked);
            Assert.Equal(2, results.Count);
            Assert.False(results[1].Ok);
            Assert.Equal(2, handler.Bodies.Count);
            using var document = JsonDocument.Parse(handler.Bodies[1]);
            var messages = document.RootElement.GetProperty("messages");
            Assert.Equal("trace", messages[2].GetProperty("reasoning_content").GetString());
            Assert.Equal(JsonValueKind.Null, messages[2].GetProperty("content").ValueKind);
            Assert.Equal("a", messages[3].GetProperty("tool_call_id").GetString());
            Assert.Equal("b", messages[4].GetProperty("tool_call_id").GetString());
            Assert.StartsWith("ERROR:", messages[4].GetProperty("content").GetString());
        }

        [Fact]
        public async Task CancellationStopsBeforeNextCall() {
            using var cts = new CancellationTokenSource();
            using var doc = JsonDocument.Parse("{\"role\":\"assistant\"}");
            var turn = new AgentModelTurn("", new[] {
                new AgentModelToolCall("a", "edit", "{}"), new AgentModelToolCall("b", "edit", "{}"),
            }, doc.RootElement.Clone());
            int calls = 0;
            var conversation = new OperationConversation((_, _) => Task.FromResult(turn), step => {
                calls++;
                cts.Cancel();
                return AssistantToolResult.Success("done");
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conversation.RunAsync("test", AssistantContext.Empty, cts.Token));
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task RepeatedToolCallsStopAtTurnLimit() {
            using var doc = JsonDocument.Parse("{\"role\":\"assistant\"}");
            var turn = new AgentModelTurn("", new[] { new AgentModelToolCall("a", "edit", "{}") }, doc.RootElement.Clone());
            int calls = 0;
            var conversation = new OperationConversation((_, _) => Task.FromResult(turn), step => {
                calls++;
                return AssistantToolResult.Success("done");
            });
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => conversation.RunAsync("test", AssistantContext.Empty, CancellationToken.None));
            Assert.Contains("上限", error.Message);
            Assert.Equal(OperationConversation.MaxTurns, calls);
        }
    }
}
