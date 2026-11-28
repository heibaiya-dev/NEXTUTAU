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
    public class AgentProtocolTest {
        // The handler receives every request locally; neither credentials nor network are used.
        static readonly AgentModelConfiguration TestConfiguration =
            new("https://unit.invalid/v1", "unit-model", "dummy-not-a-real-key", true);

        const string MultipleCalls = """
            {"choices":[{"message":{"role":"assistant","content":null,"reasoning_content":"trace",
              "tool_calls":[
                {"id":"call_a","type":"function","function":{"name":"edit_note","arguments":"{\"value\":1}"}},
                {"id":"call_b","type":"function","function":{"name":"edit_note","arguments":"not json"}},
                {"id":"call_c","type":"function","function":{"name":"edit_note","arguments":"{\"value\":2}"}}
              ]}}]}
            """;
        const string FinalAnswer = """
            {"choices":[{"message":{"role":"assistant","content":"完成并已核对。"}}]}
            """;

        sealed class MockHandler : HttpMessageHandler {
            readonly Func<int, CancellationToken, Task<HttpResponseMessage>> respond;
            public List<string> Bodies { get; } = new();

            public MockHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) {
                this.respond = respond;
            }

            protected override async Task<HttpResponseMessage> SendAsync(
                    HttpRequestMessage request, CancellationToken cancellationToken) {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("https://unit.invalid/v1/chat/completions", request.RequestUri!.ToString());
                Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return await respond(Bodies.Count, cancellationToken);
            }
        }

        static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        static MockHandler Sequence(params string[] responses) => new((index, _) => {
            if (index > responses.Length) throw new InvalidOperationException("Unexpected request");
            return Task.FromResult(Response(responses[index - 1]));
        });

        static AutonomousAgentExecutor Executor(AgentModelClient model, IAgentToolPort port) =>
            new(model, port, new AgentTeamRuntime(), null,
                (_, _, _, _) => throw new InvalidOperationException("Unexpected child"));

        static SubAgentTask NewTask() => new("task-1", "测试", "检查工程") {
            ParentId = "lead",
            Depth = 1,
        };

        static JsonElement Messages(string body) {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("messages").Clone();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("low")]
        [InlineData("medium")]
        [InlineData("high")]
        public async Task ReasoningEffortIsOptionalInBothRequests(string? effort) {
            var configuration = TestConfiguration with { ReasoningEffort = effort };
            var agentHandler = Sequence(FinalAnswer);
            using var agentHttp = new HttpClient(agentHandler);
            using var agent = new AgentModelClient(configuration, agentHttp);
            await agent.CompleteAsync(new[] { AgentMessage.User("test") },
                Array.Empty<AssistantToolSpec>(), CancellationToken.None);

            var plannerHandler = Sequence(FinalAnswer);
            using var plannerHttp = new HttpClient(plannerHandler);
            var planner = HttpChatPlanner.FromConfiguration(configuration, http: plannerHttp);
            Assert.True(planner.IsConfigured);
            await planner.PlanAsync("test", AssistantContext.Empty, CancellationToken.None);

            foreach (var body in new[] { Assert.Single(agentHandler.Bodies), Assert.Single(plannerHandler.Bodies) }) {
                using var document = JsonDocument.Parse(body);
                bool present = document.RootElement.TryGetProperty("reasoning_effort", out var value);
                Assert.Equal(!string.IsNullOrWhiteSpace(effort), present);
                if (present) Assert.Equal(effort, value.GetString());
                Assert.Equal("unit-model", document.RootElement.GetProperty("model").GetString());
                Assert.False(document.RootElement.GetProperty("stream").GetBoolean());
                Assert.Equal("auto", document.RootElement.GetProperty("tool_choice").GetString());
            }
        }

        [Theory]
        [InlineData("LOW")]
        [InlineData("minimal")]
        [InlineData(" high ")]
        public void InvalidReasoningEffortIsRejectedWithoutSending(string effort) {
            var configuration = TestConfiguration with { ReasoningEffort = effort };
            Assert.False(configuration.IsValid);
            Assert.Contains("reasoning_effort", configuration.ValidationError);
            Assert.Throws<InvalidOperationException>(() => new AgentModelClient(configuration));
            var planner = HttpChatPlanner.FromConfiguration(configuration);
            Assert.False(planner.IsConfigured);
        }

        [Fact]
        public void ReasoningEffortPreferenceRoundTripsAndDefaultsToOmitted() {
            var defaults = Newtonsoft.Json.JsonConvert.DeserializeObject<OpenUtau.Core.Util.Preferences.SerializablePreferences>("{}");
            Assert.Equal(string.Empty, defaults!.AssistantLlmReasoningEffort);
            defaults.AssistantLlmReasoningEffort = "high";
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(defaults);
            var restored = Newtonsoft.Json.JsonConvert.DeserializeObject<OpenUtau.Core.Util.Preferences.SerializablePreferences>(json);
            Assert.Equal("high", restored!.AssistantLlmReasoningEffort);
        }

        [Fact]
        public async Task MultipleToolCallsReplayExactAssistantAndEveryMatchingResult() {
            var handler = Sequence(MultipleCalls, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            var invoked = new List<int>();
            var port = new DelegateToolPort(new[] {
                new AssistantToolSpec("edit_note", AssistantToolCategory.Edit, "edit", "edit", "{\"type\":\"object\"}"),
            }, (_, args) => {
                int value = args.GetProperty("value").GetInt32();
                invoked.Add(value);
                if (value == 2) throw new InvalidOperationException("工具异常");
                return AssistantToolResult.Success("edited " + value);
            });
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, port).RunAsync(NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Succeeded, task.State);
            Assert.Equal("完成并已核对。", task.Result);
            Assert.Equal(2, task.Turns);
            Assert.Equal(3, task.ToolCalls);
            Assert.Equal(new[] { 1, 2 }, invoked);
            Assert.Equal(2, handler.Bodies.Count);

            using var firstDocument = JsonDocument.Parse(handler.Bodies[0]);
            var firstRoot = firstDocument.RootElement;
            Assert.Equal("unit-model", firstRoot.GetProperty("model").GetString());
            Assert.False(firstRoot.GetProperty("stream").GetBoolean());
            Assert.Equal("auto", firstRoot.GetProperty("tool_choice").GetString());
            Assert.Equal(JsonValueKind.Array, firstRoot.GetProperty("tools").ValueKind);
            var firstMessages = firstRoot.GetProperty("messages");
            Assert.Equal(2, firstMessages.GetArrayLength());
            Assert.Equal("system", firstMessages[0].GetProperty("role").GetString());
            Assert.Equal("user", firstMessages[1].GetProperty("role").GetString());

            var secondMessages = Messages(handler.Bodies[1]);
            Assert.Equal(6, secondMessages.GetArrayLength());
            Assert.Equal(firstMessages[0].GetRawText(), secondMessages[0].GetRawText());
            Assert.Equal(firstMessages[1].GetRawText(), secondMessages[1].GetRawText());
            var assistant = secondMessages[2];
            using var original = JsonDocument.Parse(MultipleCalls);
            Assert.Equal(JsonSerializer.Serialize(original.RootElement.GetProperty("choices")[0].GetProperty("message")),
                JsonSerializer.Serialize(assistant));
            Assert.Equal("assistant", assistant.GetProperty("role").GetString());
            Assert.Equal(JsonValueKind.Null, assistant.GetProperty("content").ValueKind);
            Assert.Equal("trace", assistant.GetProperty("reasoning_content").GetString());
            var calls = assistant.GetProperty("tool_calls");
            Assert.Equal(3, calls.GetArrayLength());
            string[] ids = { "call_a", "call_b", "call_c" };
            string[] arguments = { "{\"value\":1}", "not json", "{\"value\":2}" };
            for (int i = 0; i < ids.Length; i++) {
                Assert.Equal(ids[i], calls[i].GetProperty("id").GetString());
                Assert.Equal("function", calls[i].GetProperty("type").GetString());
                Assert.Equal("edit_note", calls[i].GetProperty("function").GetProperty("name").GetString());
                Assert.Equal(arguments[i], calls[i].GetProperty("function").GetProperty("arguments").GetString());
                var observation = secondMessages[i + 3];
                Assert.Equal("tool", observation.GetProperty("role").GetString());
                Assert.Equal(ids[i], observation.GetProperty("tool_call_id").GetString());
                Assert.False(observation.TryGetProperty("name", out _));
            }
            Assert.Equal("OK: edited 1", secondMessages[3].GetProperty("content").GetString());
            Assert.Contains("工具执行失败", secondMessages[4].GetProperty("content").GetString()!);
            Assert.Contains("工具异常", secondMessages[5].GetProperty("content").GetString()!);
        }

        [Fact]
        public async Task TextAndSingleCallAreReplayedBeforeResult() {
            const string response = """
                {"choices":[{"message":{"role":"assistant","content":"先检查。","tool_calls":[
                  {"id":"one","type":"function","function":{"name":"list_agents","arguments":"{}"}}
                ]}}]}
                """;
            var handler = Sequence(response, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Succeeded, task.State);
            Assert.Equal(2, handler.Bodies.Count);
            var messages = Messages(handler.Bodies[1]);
            Assert.Equal(4, messages.GetArrayLength());
            Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
            Assert.Equal("先检查。", messages[2].GetProperty("content").GetString());
            Assert.Equal("one", messages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
            Assert.Equal("tool", messages[3].GetProperty("role").GetString());
            Assert.Equal("one", messages[3].GetProperty("tool_call_id").GetString());
        }

        [Fact]
        public async Task InvalidFinishIsAnsweredAndCanBeCorrectedNextTurn() {
            const string response = """
                {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[
                  {"id":"finish_empty","type":"function","function":{"name":"finish","arguments":"{\"summary\":\"  \"}"}}
                ]}}]}
                """;
            var handler = Sequence(response, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Succeeded, task.State);
            Assert.Equal("完成并已核对。", task.Result);
            Assert.Equal(2, handler.Bodies.Count);
            var messages = Messages(handler.Bodies[1]);
            Assert.Equal("finish_empty", messages[3].GetProperty("tool_call_id").GetString());
            Assert.Contains("非空", messages[3].GetProperty("content").GetString()!);
        }

        [Fact]
        public async Task FinishDoesNotExecuteSubsequentCalls() {
            const string response = """
                {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[
                  {"id":"finish","type":"function","function":{"name":"finish","arguments":"{\"summary\":\"已完成\"}"}},
                  {"id":"after_finish","type":"function","function":{"name":"edit_note","arguments":"{}"}}
                ]}}]}
                """;
            var handler = Sequence(response);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            int invoked = 0;
            var port = new DelegateToolPort(Array.Empty<AssistantToolSpec>(), (_, _) => {
                invoked++;
                return AssistantToolResult.Success("unexpected");
            });
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, port).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Succeeded, task.State);
            Assert.Equal("已完成", task.Result);
            Assert.Equal(2, task.ToolCalls);
            Assert.Equal(0, invoked);
            Assert.Single(handler.Bodies);
            Assert.Contains(task.Log, entry => entry.Message.Contains("未执行"));
        }

        [Theory]
        [InlineData("null")]
        [InlineData("\"\"")]
        [InlineData("\"   \"")]
        public async Task EmptyFinalTextIsFailure(string content) {
            string response = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":" + content + "}}]}";
            var handler = Sequence(response);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Failed, task.State);
            Assert.Contains("空内容", task.Result!);
            Assert.Single(handler.Bodies);
        }

        [Theory]
        [InlineData("{\"type\":\"function\",\"function\":{\"name\":\"list_agents\",\"arguments\":\"{}\"}}")]
        [InlineData("{\"id\":\"x\",\"type\":\"other\",\"function\":{\"name\":\"list_agents\",\"arguments\":\"{}\"}}")]
        [InlineData("{\"id\":\"x\",\"type\":\"function\",\"function\":{\"name\":\"\",\"arguments\":\"{}\"}}")]
        [InlineData("{\"id\":\"x\",\"type\":\"function\",\"function\":{\"name\":\"list_agents\",\"arguments\":{}}}")]
        [InlineData("{\"id\":\"x\",\"type\":\"function\",\"function\":{\"name\":\"list_agents\",\"arguments\":\"{}\"}},{\"id\":\"x\",\"type\":\"function\",\"function\":{\"name\":\"list_agents\",\"arguments\":\"{}\"}}")]
        public async Task MalformedCallsFailWithoutSendingOrphanResults(string calls) {
            string response = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[" + calls + "]}}]}";
            var handler = Sequence(response);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Failed, task.State);
            Assert.Contains("tool call", task.Result!);
            Assert.Equal(0, task.ToolCalls);
            Assert.Single(handler.Bodies);
        }

        [Fact]
        public async Task NonSuccessHttpIsReportedAsFailure() {
            const string echoedBody = "Authorization: Bearer dummy-not-a-real-key; private prompt; service unavailable";
            var handler = new MockHandler((_, _) =>
                Task.FromResult(Response(echoedBody, HttpStatusCode.ServiceUnavailable)));
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Failed, task.State);
            Assert.Contains("HTTP 503", task.Result!);
            Assert.DoesNotContain("dummy-not-a-real-key", task.Result!);
            Assert.DoesNotContain("Authorization", task.Result!);
            Assert.DoesNotContain("private prompt", task.Result!);
            foreach (var entry in task.Log) {
                Assert.DoesNotContain("dummy-not-a-real-key", entry.Message);
                Assert.DoesNotContain("Authorization", entry.Message);
                Assert.DoesNotContain("private prompt", entry.Message);
            }
            Assert.Single(handler.Bodies);
        }

        [Fact]
        public async Task ModelTimeoutIsFailureNotUserCancellation() {
            var handler = new MockHandler((_, _) => throw new TaskCanceledException("timeout"));
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Failed, task.State);
            Assert.Contains("超时", task.Result!);
            Assert.Single(handler.Bodies);
        }

        [Fact]
        public async Task CancellationDuringToolBatchPreventsFurtherCallsAndRequests() {
            var handler = Sequence(MultipleCalls, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            using var cancellation = new CancellationTokenSource();
            int invoked = 0;
            var port = new DelegateToolPort(Array.Empty<AssistantToolSpec>(), (_, _) => {
                invoked++;
                cancellation.Cancel();
                return AssistantToolResult.Success("first complete");
            });
            var task = await Executor(model, port).RunAsync(
                NewTask(), AssistantContext.Empty, gate, cancellation.Token);

            Assert.Equal(SubAgentState.Cancelled, task.State);
            Assert.Equal(1, invoked);
            Assert.Equal(1, task.ToolCalls);
            Assert.Single(handler.Bodies);
        }

        [Fact]
        public async Task CancellationDuringHttpCancelsTaskWithoutAnotherRequest() {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new MockHandler(async (_, token) => {
                started.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Cancellation was not propagated");
            });
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            using var cancellation = new CancellationTokenSource();
            Task<SubAgentTask> run = Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, cancellation.Token);
            await started.Task;
            cancellation.Cancel();
            var task = await run;

            Assert.Equal(SubAgentState.Cancelled, task.State);
            Assert.Equal("任务已取消。", task.Result);
            Assert.Single(handler.Bodies);
        }
    }
}
