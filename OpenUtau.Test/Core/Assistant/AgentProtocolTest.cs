using System;
using System.Collections.Generic;
using System.Linq;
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
            public string Path { get; set; } = "/chat/completions";

            public MockHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) {
                this.respond = respond;
            }

            protected override async Task<HttpResponseMessage> SendAsync(
                    HttpRequestMessage request, CancellationToken cancellationToken) {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("https://unit.invalid/v1" + Path, request.RequestUri!.ToString());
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

        const string QuestionBatch = """
            {"choices":[{"message":{"role":"assistant","tool_calls":[
              {"id":"ask-1","type":"function","function":{"name":"ask_user","arguments":"{\"questions\":[{\"header\":\"目标\",\"question\":\"调整哪段？\",\"multiple\":true,\"options\":[{\"label\":\"副歌\"},{\"label\":\"主歌\"}]},{\"header\":\"风格\",\"question\":\"有什么风格要求？\"}]}"}},
              {"id":"dependent","type":"function","function":{"name":"edit_note","arguments":"{}"}}
            ]}}]}
            """;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AskUserWaitsForAnswerAndResumesInTheSameTurn(bool skip) {
            var handler = Sequence(QuestionBatch, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var opened = new TaskCompletionSource<AgentQuestionPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
            AgentQuestionPrompt? closed = null;
            var engine = new AgentConversationEngine {
                IsMain = true, InteractiveQuestions = true,
                Emit = e => { if (e.Kind == AgentLoopEventKind.Question) opened.TrySetResult(e.Question!);
                    if (e.Kind == AgentLoopEventKind.QuestionClosed) closed = e.Question; },
            };
            var history = new AgentContextHistory();
            var port = new DelegateToolPort(DelegateToolPort.Names("edit_note").Specs,
                (_, _) => throw new InvalidOperationException("A tool in the same batch must not use stale assumptions"));
            var run = engine.RunAsync("调整唱法", history, new AgentTaskPlan(), model, TestConfiguration, port,
                AgentExecutionMode.Agent, null, gate, timeout.Token);
            var prompt = await opened.Task.WaitAsync(timeout.Token);
            Assert.False(run.IsCompleted);
            Assert.Single(handler.Bodies);
            Assert.Equal(2, prompt.Questions.Count);
            Assert.True(prompt.Questions[0].Multiple);
            Assert.False(prompt.TryAnswer(new[] { new AgentQuestionAnswer(new[] { 99 }, ""), new AgentQuestionAnswer(Array.Empty<int>(), "") }));
            if (skip) Assert.True(prompt.Skip());
            else Assert.True(prompt.TryAnswer(new[] { new AgentQuestionAnswer(new[] { 1, 0 }, ""), new AgentQuestionAnswer(Array.Empty<int>(), "自然一点") }));
            Assert.False(prompt.Skip());
            Assert.True((await run).Success);
            Assert.Same(prompt, closed);
            Assert.Equal(2, handler.Bodies.Count);
            var toolResults = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(Messages(handler.Bodies[1]).EnumerateArray(),
                item => item.GetProperty("role").GetString() == "tool"));
            Assert.Equal(2, toolResults.Length);
            string answer = toolResults[0].GetProperty("content").GetString()!;
            Assert.Contains(skip ? "skipped" : "自然一点", answer);
            if (!skip) { Assert.Contains("副歌", answer); Assert.Contains("主歌", answer); }
            Assert.Contains("同批工具", toolResults[1].GetProperty("content").GetString());
        }

        [Fact]
        public async Task CancellingAnOpenQuestionClosesItWithoutSendingAnotherRequest() {
            var handler = Sequence(QuestionBatch);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var opened = new TaskCompletionSource<AgentQuestionPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
            AgentQuestionPrompt? closed = null;
            var engine = new AgentConversationEngine {
                IsMain = true, InteractiveQuestions = true,
                Emit = e => { if (e.Kind == AgentLoopEventKind.Question) opened.TrySetResult(e.Question!);
                    if (e.Kind == AgentLoopEventKind.QuestionClosed) closed = e.Question; },
            };
            var run = engine.RunAsync("执行任务", new AgentContextHistory(), new AgentTaskPlan(), model, TestConfiguration,
                DelegateToolPort.Names(), AgentExecutionMode.Agent, null, gate, stop.Token);
            var prompt = await opened.Task.WaitAsync(stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run);
            Assert.Same(prompt, closed);
            Assert.False(prompt.Skip());
            Assert.Single(handler.Bodies);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AgentContinuesPastSixteenRoundsWhenMakingProgress(bool main) {
            const int count = 27;
            var handler = new MockHandler((index, _) => {
                if (index == count + 1) return Task.FromResult(Response(FinalAnswer));
                if (index > count + 1) throw new InvalidOperationException("Unexpected request");
                var reply = JsonSerializer.Serialize(new { choices = new[] { new { message = new {
                    role = "assistant", tool_calls = new[] { new { id = "step-" + index, type = "function", function = new {
                        name = "inspect_round", arguments = JsonSerializer.Serialize(new { index }) } } },
                } } } });
                return Task.FromResult(Response(reply));
            });
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var seen = new List<int>();
            var port = new DelegateToolPort(DelegateToolPort.Names("inspect_round").Specs, (_, args) => {
                int number = args.GetProperty("index").GetInt32();
                seen.Add(number);
                return AssistantToolResult.Success("处理了 " + number);
            });
            var dir = System.IO.Directory.CreateTempSubdirectory("agent-long-turn-");
            try {
                var engine = new AgentConversationEngine { IsMain = main, McpStore = new Extensions.AgentMcpStore(System.IO.Path.Combine(dir.FullName, "mcp.json")) };
                var result = await engine.RunAsync("处理所有项目", new AgentContextHistory(), new AgentTaskPlan(), model,
                    TestConfiguration, port, AgentExecutionMode.Agent, null, gate, CancellationToken.None);
                Assert.True(result.Success);
                Assert.Equal(count, seen.Count);
                Assert.Equal(count + 1, handler.Bodies.Count);
            } finally { dir.Delete(true); }
        }

        [Theory]
        [InlineData(AgentExecutionMode.Agent, true)]
        [InlineData(AgentExecutionMode.Plan, false)]
        public async Task DirectCurveEditingIsAdvertisedOnlyInWritableModes(AgentExecutionMode mode, bool advertised) {
            var spec = Assert.Single(AssistantToolRegistry.Specs, spec => spec.Name == "set_expression_curve");
            var port = new DelegateToolPort(AssistantToolRegistry.Specs.Where(s =>
                s.Name is "set_expression_curve" or "draw_pitch_curve" or "apply_pitch_formula" or "generate_smart_pitch"
                    or "inspect_pitch_curve").ToArray(), (_, _) => throw new InvalidOperationException("No edit requested"));
            var handler = Sequence(FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var dir = System.IO.Directory.CreateTempSubdirectory("agent-curve-tool-");
            try {
                var engine = new AgentConversationEngine { McpStore = new Extensions.AgentMcpStore(System.IO.Path.Combine(dir.FullName, "mcp.json")) };
                var result = await engine.RunAsync("如何修改 BREC 曲线？", new AgentContextHistory(), new AgentTaskPlan(), model,
                    TestConfiguration, port, mode, null, gate, CancellationToken.None);
                Assert.True(result.Success);
                using var request = JsonDocument.Parse(Assert.Single(handler.Bodies));
                string body = request.RootElement.GetRawText();
                Assert.Equal(advertised, body.Contains("set_expression_curve", StringComparison.Ordinal));
                var tools = request.RootElement.GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("function")).ToDictionary(t => t.GetProperty("name").GetString()!);
                Assert.Contains("inspect_pitch_curve", tools.Keys);
                foreach (string pitch in new[] { "draw_pitch_curve", "apply_pitch_formula", "generate_smart_pitch" }) {
                    Assert.Equal(advertised, tools.ContainsKey(pitch));
                    if (!advertised) continue;
                    var parameters = tools[pitch].GetProperty("parameters").GetProperty("properties");
                    foreach (string key in new[] { "part", "track", "all", "note_indices", "dry_run" })
                        Assert.True(parameters.TryGetProperty(key, out _), key);
                }
                if (advertised) {
                    using var schema = JsonDocument.Parse(spec.ParametersSchemaJson);
                    var props = schema.RootElement.GetProperty("properties");
                    foreach (string name in new[] { "part", "track", "all", "note_indices", "start_tick", "end_tick", "abbr", "value" })
                        Assert.True(props.TryGetProperty(name, out _), name);
                }
            } finally { dir.Delete(true); }
        }

        [Fact]
        public async Task AgentCanReadBuiltInSkillThenUseItsTool() {
            const string read = """
                {"choices":[{"message":{"role":"assistant","tool_calls":[
                  {"id":"skill","type":"function","function":{"name":"read_skill","arguments":"{\"name\":\"whisper-tuning\"}"}}
                ]}}]}
                """;
            const string apply = """
                {"choices":[{"message":{"role":"assistant","tool_calls":[
                  {"id":"edit","type":"function","function":{"name":"apply_whisper_tuning","arguments":"{}"}}
                ]}}]}
                """;
            var handler = Sequence(read, apply, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var folder = System.IO.Directory.CreateTempSubdirectory("whisper-agent-test-");
            try {
                int calls = 0;
                var skills = new AgentSkillRegistry(folder.FullName);
                var port = new DelegateToolPort(new[] { new Tools.ApplyWhisperTuningTool().Spec }, (name, args) => {
                    Assert.Equal("apply_whisper_tuning", name);
                    Assert.False(args.TryGetProperty("vol_boost", out _));
                    calls++;
                    return AssistantToolResult.Success("Whisper applied");
                });
                var engine = new AgentConversationEngine { Skills = skills, McpStore = new Extensions.AgentMcpStore(System.IO.Path.Combine(folder.FullName, "mcp.json")) };
                var result = await engine.RunAsync("请对选中的音符做耳语调音，不增加音量", new AgentContextHistory(), new AgentTaskPlan(),
                    model, TestConfiguration, port, AgentExecutionMode.Agent, null, gate, CancellationToken.None);
                Assert.True(result.Success);
                Assert.Equal(1, calls);
                var skillResponse = Assert.Single(System.Linq.Enumerable.Where(Messages(handler.Bodies[1]).EnumerateArray(), m => m.GetProperty("role").GetString() == "tool"));
                Assert.Contains("VOIC 75、NORM 69、TENC -20、BREC 20", skillResponse.GetProperty("content").GetString());
            } finally { folder.Delete(true); }
        }

        [Fact]
        public async Task PlanCanReadPhonemeDiagnostics() {
            const string inspect = """
                {"choices":[{"message":{"role":"assistant","tool_calls":[
                  {"id":"phonemes","type":"function","function":{"name":"inspect_phoneme_errors","arguments":"{}"}}
                ]}}]}
                """;
            var handler = Sequence(inspect, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var spec = Assert.Single(AssistantToolRegistry.Specs, tool => tool.Name == "inspect_phoneme_errors");
            var port = new DelegateToolPort(new[] { spec }, (name, _) => {
                Assert.Equal(spec.Name, name);
                return AssistantToolResult.Success("1 error", """{"errors":[{"message":"OTO missing for alias A"}]}""");
            });
            var result = await new AgentConversationEngine().RunAsync("检查错误音素", new AgentContextHistory(), new AgentTaskPlan(),
                model, TestConfiguration, port, AgentExecutionMode.Plan, null, gate, CancellationToken.None);
            Assert.True(result.Success);
            using var request = JsonDocument.Parse(handler.Bodies[0]);
            Assert.Contains(request.RootElement.GetProperty("tools").EnumerateArray(),
                tool => tool.GetProperty("function").GetProperty("name").GetString() == spec.Name);
            Assert.Contains("OTO missing for alias A", Messages(handler.Bodies[1]).ToString());
        }

        [Fact]
        public async Task PlanCanRunAudioAnalysisOutsideTheEditorGate() {
            const string compare = """
                {"choices":[{"message":{"role":"assistant","tool_calls":[
                  {"id":"audio","type":"function","function":{"name":"compare_audio_timing","arguments":"{\"accompaniment_part\":0,\"vocal_part\":1}"}}
                ]}}]}
                """;
            var handler = Sequence(compare, FinalAnswer);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var port = new BackgroundReadPort(gate);
            var engine = new AgentConversationEngine();
            var result = await engine.RunAsync("对比伴奏与人声", new AgentContextHistory(), new AgentTaskPlan(),
                model, TestConfiguration, port, AgentExecutionMode.Plan, dispatch: null,
                projectGate: gate, token: CancellationToken.None);
            Assert.True(result.Success);
            Assert.True(port.PreparedUnderGate);
            Assert.True(port.RanOutsideGate);
            Assert.Contains("measured_entry_difference_ms", Messages(handler.Bodies[1]).ToString());
        }

        sealed class BackgroundReadPort(SemaphoreSlim gate) : IAgentToolPort {
            public bool PreparedUnderGate { get; private set; }
            public bool RanOutsideGate { get; private set; }
            public IReadOnlyList<AssistantToolSpec> Specs => new[] { Tools.CompareAudioTool.Spec };
            public AssistantToolResult Invoke(string toolName, JsonElement arguments) => throw new InvalidOperationException("Wrong execution path");
            public string InvokeJson(string toolName, string arguments) => throw new InvalidOperationException("Wrong execution path");
            public Func<CancellationToken, AssistantToolResult>? PrepareBackground(string name, JsonElement args, AssistantContext context) {
                PreparedUnderGate = gate.CurrentCount == 0;
                return _ => {
                    RanOutsideGate = gate.CurrentCount == 1;
                    return AssistantToolResult.Success("Audio", """{"measured_entry_difference_ms":50}""");
                };
            }
        }

        [Fact]
        public async Task AnonymousChannelUsesSharedEndpointWithoutSendingAnAuthorizationHeader() {
            var channel = new AgentModelChannel("local", "Local", TestConfiguration.Endpoint, AllowAnonymous: true);
            var entry = new AgentModelConfiguration("", "unit-model", "", true);
            var configuration = channel.Resolve(entry);
            Assert.True(configuration.IsValid);
            Assert.False((channel with { Enabled = false }).Resolve(entry).IsValid);
            Assert.Equal("Local", configuration.Provider);
            using var handler = new AnonymousChannelHandler();
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(configuration, http);
            await model.CompleteAsync(new[] { AgentMessage.User("test") }, Array.Empty<AssistantToolSpec>(), CancellationToken.None);
        }

        sealed class AnonymousChannelHandler : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
                Assert.False(request.Headers.Contains("Authorization"));
                Assert.Equal("https://unit.invalid/v1/chat/completions", request.RequestUri?.ToString());
                return Task.FromResult(Response(FinalAnswer));
            }
        }

        [Fact]
        public void ChannelSettingsNeverSerializeRawWindowsKey() {
            if (!OperatingSystem.IsWindows()) return;
            string secret = Guid.NewGuid().ToString();
            var channel = new AgentModelChannel("key-test", "Test", TestConfiguration.Endpoint).WithNewKey(secret);
            string json = JsonSerializer.Serialize(channel);
            Assert.DoesNotContain(secret, json);
            var restored = JsonSerializer.Deserialize<AgentModelChannel>(json)!;
            Assert.Equal(secret, restored.ResolveKey());
            var resolved = restored.Resolve(new AgentModelConfiguration("", "test", "", true));
            var storedModel = AgentModelCatalog.ForStorage(resolved);
            Assert.DoesNotContain(secret, JsonSerializer.Serialize(storedModel));
            Assert.Equal(channel.Id, storedModel.ChannelId);
            Assert.Equal("", storedModel.Endpoint);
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
                if (body == agentHandler.Bodies[0]) Assert.False(document.RootElement.TryGetProperty("tool_choice", out _));
                else Assert.Equal("auto", document.RootElement.GetProperty("tool_choice").GetString());
            }
        }

        [Theory]
        [InlineData("gateway/DeepSeek-V4.1-Flash", "DeepSeek V4.1 Flash", 1000000, 128000, "low", "max_tokens")]
        [InlineData("openai/gpt-5.4-2026-03-05", "GPT-5.4", 1050000, 128000, "medium", "max_output_tokens")]
        [InlineData("gpt-4o", "GPT-4o", 128000, 16384, null, "max_output_tokens")]
        public async Task ModelProfilesFillDraftAndBothTransports(string id, string name, int context,
                int output, string? effort, string parameter) {
            var channel = new AgentModelChannel("profiles", "Profiles", TestConfiguration.Endpoint);
            var draft = channel.CreateModelDraft(id);
            Assert.Equal(name, draft.DisplayName);
            Assert.Equal(context, draft.ContextWindow);
            Assert.Equal(output, draft.MaxOutputTokens);
            Assert.Equal(effort, draft.ReasoningEffort);
            var roundTrip = JsonSerializer.Deserialize<AgentModelConfiguration>(JsonSerializer.Serialize(draft))!;
            var config = channel.Resolve(roundTrip) with { ApiKey = "unit-test" };
            var answer = parameter == "max_output_tokens" ? ResponsesAnswer : FinalAnswer;
            var handler = Sequence(answer, answer);
            if (parameter == "max_output_tokens") handler.Path = "/responses";
            using var http = new HttpClient(handler);
            using var agent = new AgentModelClient(config, http);
            await agent.CompleteAsync([AgentMessage.User("test")], [], CancellationToken.None);
            await HttpChatPlanner.FromConfiguration(config, http: http).PlanAsync("test", AssistantContext.Empty, CancellationToken.None);
            Assert.Equal(2, handler.Bodies.Count);
            foreach (var body in handler.Bodies) {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                Assert.Equal(id, root.GetProperty("model").GetString());
                Assert.Equal(output, root.GetProperty(parameter).GetInt32());
                if (parameter == "max_output_tokens") {
                    Assert.True(root.TryGetProperty("input", out _));
                    Assert.False(root.TryGetProperty("messages", out _));
                    Assert.False(root.TryGetProperty("reasoning_effort", out _));
                    Assert.Equal(effort, root.TryGetProperty("reasoning", out var obj) ? obj.GetProperty("effort").GetString() : null);
                } else Assert.Equal(effort, root.TryGetProperty("reasoning_effort", out var sent) ? sent.GetString() : null);
            }
        }

        const string ResponsesAnswer = """
            {"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"OK"}]}],"usage":{"input_tokens":21,"output_tokens":4,"total_tokens":25}}
            """;

        [Theory]
        [InlineData("chatgpt-4o-latest", true)]
        [InlineData("openai/GPT-6.3-astra", true)]
        [InlineData("gpt-5.3-codex", true)]
        [InlineData("o3-mini", true)]
        [InlineData("gpt-oss-20b", false)]
        [InlineData("gpt-image-1", false)]
        [InlineData("deepseek-v4.1-flash", false)]
        [InlineData("alias-gpt-4o", false)]
        public void ResponsesRoutingUsesApiIdOnly(string id, bool expected) {
            Assert.Equal(expected, (TestConfiguration with { Model = id, DisplayName = "ChatGPT" }).UsesResponses);
            Assert.Equal(TestConfiguration.Endpoint, AgentModelConfiguration.BaseEndpoint("https://unit.invalid/v1/responses/"));
        }

        [Fact]
        public async Task ResponsesStreamsAndReplaysCallsWithoutDuplicateDeltas() {
            const string events = """
                event: response.output_text.delta
                data: {"type":"response.output_text.delta","delta":"好"}

                data: {"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque-test"}}

                data: {"type":"response.output_item.done","output_index":1,"item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"好"}]}}

                data: {"type":"response.output_item.done","output_index":2,"item":{"type":"function_call","name":"edit_note","call_id":"call_a","arguments":"{\"value\":2}"}}

                data: {"type":"response.completed","response":{"status":"completed","output":[]}}

                """;
            var handler = new MockHandler((index, _) => Task.FromResult(index == 1
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(events + "\n", Encoding.UTF8, "text/event-stream") }
                : Response(ResponsesAnswer))) { Path = "/responses" };
            using var http = new HttpClient(handler);
            using var agent = new AgentModelClient(TestConfiguration with {
                Model = "chatgpt-4o-latest", Endpoint = TestConfiguration.Endpoint + "/chat/completions",
                ExtraBodyJson = """{"max_tokens":1200,"stream_options":{},"input":"override","store":true}""",
            }, http);
            var deltas = new List<AgentStreamDelta>();
            var tools = DelegateToolPort.Names("edit_note").Specs;
            var first = await agent.StreamAsync([AgentMessage.User("test")], tools, deltas.Add, CancellationToken.None);
            Assert.Equal("好", first.Text);
            Assert.Equal(2, deltas.Count);
            Assert.Equal(AgentStreamKind.Finished, deltas.Last().Kind);
            Assert.Equal("call_a", Assert.Single(first.ToolCalls).Id);
            var previous = AgentMessage.Assistant(first);
            Assert.DoesNotContain("opaque-test", JsonSerializer.Serialize(previous));
            var last = await agent.CompleteAsync([AgentMessage.User("test"), previous, AgentMessage.Tool("call_a", "edit_note", "ok")], tools, CancellationToken.None);
            Assert.Equal(new AgentTokenUsage(21, 4, 25), last.Usage);
            Assert.Equal("OK", last.Text);
            using var body = JsonDocument.Parse(handler.Bodies[1]);
            var root = body.RootElement;
            Assert.False(root.GetProperty("store").GetBoolean());
            Assert.Equal(1200, root.GetProperty("max_output_tokens").GetInt32());
            Assert.False(root.TryGetProperty("max_tokens", out _));
            Assert.False(root.TryGetProperty("stream_options", out _));
            Assert.Equal("edit_note", root.GetProperty("tools")[0].GetProperty("name").GetString());
            var input = root.GetProperty("input");
            Assert.Equal("opaque-test", input[1].GetProperty("encrypted_content").GetString());
            Assert.Equal("function_call", input[3].GetProperty("type").GetString());
            Assert.Equal("function_call_output", input[4].GetProperty("type").GetString());
            Assert.Equal("call_a", input[4].GetProperty("call_id").GetString());
            Assert.Equal("ok", input[4].GetProperty("output").GetString());
        }

        [Fact]
        public async Task ResponsesGatewayCanFinishWithArgumentEvents() {
            const string events = """
                data: {"type":"response.output_item.added","output_index":0,"item":{"type":"function_call","call_id":"call_1","name":"inspect_selection","arguments":""}}

                data: {"type":"response.function_call_arguments.delta","output_index":0,"delta":"{"}

                data: {"type":"response.function_call_arguments.done","output_index":0,"arguments":"{}"}

                data: {"type":"response.completed","response":{"status":"completed","output":[]}}

                """;
            var handler = new MockHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(events + "\n", Encoding.UTF8, "text/event-stream"),
            })) { Path = "/responses" };
            using var http = new HttpClient(handler);
            using var agent = new AgentModelClient(TestConfiguration with { Model = "gpt-5.4" }, http);
            var turn = await agent.StreamAsync([AgentMessage.User("test")], DelegateToolPort.Names("inspect_selection").Specs,
                _ => {}, CancellationToken.None);
            Assert.Equal("{}", Assert.Single(turn.ToolCalls).ArgumentsJson);
        }

        [Fact]
        public async Task ResponsesStreamNeverExecutesIncompleteToolsOrRetriesAsChat() {
            const string partial = "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"name\":\"edit_note\",\"call_id\":\"c\",\"arguments\":\"{}\"}}\n\ndata: [DONE]\n\n";
            var handler = new MockHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(partial, Encoding.UTF8, "text/event-stream"),
            })) { Path = "/responses" };
            using var http = new HttpClient(handler);
            using var agent = new AgentModelClient(TestConfiguration with { Model = "gpt-5" }, http);
            await Assert.ThrowsAsync<AgentModelException>(() => agent.StreamAsync([AgentMessage.User("test")], [], _ => {}, CancellationToken.None));
            Assert.Single(handler.Bodies);
        }

        [Fact]
        public void ProfilesRespectUserOverridesAndAvoidSubstringMatches() {
            Assert.Null(AgentModelProfile.Find("unknown-gpt-5.4-image"));
            Assert.Null(AgentModelProfile.Find("gpt-5.4-not-a-real-model"));
            var custom = TestConfiguration with {
                Model = "glm-5.3", DisplayName = "My GLM", ExtraBodyJson = "{\"max_tokens\":5678}",
                ReasoningEfforts = ["high"], ReasoningEffort = "high", ContextWindow = 12000,
            };
            Assert.Equal(custom, AgentModelProfile.Fill(custom));
            var preset = new AgentModelChannel("profiles", "Profiles", TestConfiguration.Endpoint);
            var legacy = new AgentModelConfiguration("", "glm-5.3", "", true);
            Assert.Equal(131072, preset.Resolve(legacy).MaxOutputTokens);
            Assert.Equal(0, preset.Resolve(legacy with { ProfileConfigured = true }).MaxOutputTokens);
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
        public async Task InterleavedPitchCallsPreserveFormulaFragmentsAndRepeatedProviderLabels() {
            const string stream = """
                data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"a","type":"function","function":{"name":"apply_pitch_formula","arguments":"{\"formula\":\"p*1."}},{"index":1,"id":"b","type":"function","function":{"name":"inspect_pitch_","arguments":"{\"part\":"}}]}}]}

                data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"function":{"name":"curve","arguments":"0}"}},{"index":0,"id":"a","function":{"name":"apply_pitch_formula","arguments":"4\",\"dry_run\":true}"}}]},"finish_reason":"tool_calls"}]}

                data: [DONE]

                """;
            var handler = new MockHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
            }));
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            var turn = await model.StreamAsync(new[] { AgentMessage.User("检查音高") },
                AssistantToolRegistry.Specs, _ => { }, CancellationToken.None);
            Assert.Equal(2, turn.ToolCalls.Count);
            Assert.Equal("a", turn.ToolCalls[0].Id);
            Assert.Equal("apply_pitch_formula", turn.ToolCalls[0].Name);
            Assert.Equal("""{"formula":"p*1.4","dry_run":true}""", turn.ToolCalls[0].ArgumentsJson);
            Assert.Equal("b", turn.ToolCalls[1].Id);
            Assert.Equal("inspect_pitch_curve", turn.ToolCalls[1].Name);
            Assert.Equal("""{"part":0}""", turn.ToolCalls[1].ArgumentsJson);
        }

        [Fact]
        public void PreviewPointsAreLocalAndSurviveTranscriptSerialization() {
            var plot = new OpenUtau.Core.Editing.SmartPitchPreview(1, 35, false,
                [new(480, 0), new(610, -35), new(959, 0)], true, 42);
            var result = AssistantToolResult.Success("预览") with { PitchPreview = plot };
            Assert.DoesNotContain("PitchPreview", JsonSerializer.Serialize(result));
            var entry = AgentTranscriptItem.Create("tool_result", "预览") with { PitchPreview = plot };
            var saved = JsonSerializer.Deserialize<AgentTranscriptItem>(JsonSerializer.Serialize(entry))!;
            Assert.True(saved.PitchPreview!.DryRun);
            Assert.Equal(42, saved.PitchPreview.Seed);
            Assert.Equal(plot.Points.ToArray(), saved.PitchPreview.Points.ToArray());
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
            Assert.True(firstRoot.GetProperty("stream").GetBoolean());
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
            var handler = Sequence(response, response);
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(
                NewTask(), AssistantContext.Empty, gate, CancellationToken.None);

            Assert.Equal(SubAgentState.Failed, task.State);
            Assert.Contains("空内容", task.Result!);
            Assert.Equal(2, handler.Bodies.Count);
            Assert.Contains("finish_reason", task.Diagnostic);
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
            Assert.Contains("service unavailable", task.Diagnostic);
            Assert.DoesNotContain(TestConfiguration.ApiKey, task.Diagnostic);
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

        [Theory]
        [InlineData("text/plain", 429, "quota exceeded", false)]
        [InlineData("application/json", 200, "{broken:", false)]
        [InlineData("application/json", 200, "{\"error\":{\"message\":\"bad model\"}}", false)]
        [InlineData("text/event-stream", 200, "{\"error\":{\"code\":\"upstream_failure\"}}", true)]
        [InlineData("text/event-stream", 200, "{broken:", true)]
        public async Task ReportsFullFailingPayloadWithoutReplayingSecrets(string media, int status, string error, bool stream) {
            string marker = new string('x', 6000) + "-end";
            // Whitespace is allowed after JSON; insert markers inside valid provider error objects.
            string data = error.EndsWith("}}") ? error[..^2] + ",\"detail\":\"" + marker + TestConfiguration.ApiKey + "\"}}"
                : error + marker + TestConfiguration.ApiKey;
            string body = stream ? "data: " + data.Replace("{\"error\":", "{\n" + "data: \"error\":") + "\n\ndata: [DONE]\n\n" : data;
            var handler = new MockHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) {
                Content = new StringContent(body, Encoding.UTF8, media),
            }));
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            var ex = await Assert.ThrowsAsync<AgentModelException>(() => model.StreamAsync(
                new[] { AgentMessage.User("test") }, Array.Empty<AssistantToolSpec>(), _ => {}, CancellationToken.None));
            Assert.Contains(marker, ex.DisplayDiagnostic);
            Assert.Contains($"HTTP {status}", ex.DisplayDiagnostic);
            Assert.DoesNotContain(TestConfiguration.ApiKey, ex.DisplayDiagnostic);
            Assert.DoesNotContain(marker, ex.Message);
        }

        [Fact]
        public async Task OverflowWithoutCompactableHistoryPreservesProviderError() {
            var handler = new MockHandler((_, _) => Task.FromResult(Response("context_length_exceeded: detail-A", HttpStatusCode.BadRequest)));
            using var http = new HttpClient(handler);
            using var model = new AgentModelClient(TestConfiguration, http);
            using var gate = new SemaphoreSlim(1, 1);
            var task = await Executor(model, DelegateToolPort.Names()).RunAsync(NewTask(), AssistantContext.Empty, gate, CancellationToken.None);
            Assert.Equal(SubAgentState.Failed, task.State);
            Assert.Contains("detail-A", task.Diagnostic);
            Assert.Contains("压缩失败", task.Diagnostic);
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
            var port = new DelegateToolPort(DelegateToolPort.Names("edit_note").Specs, (_, _) => {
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
