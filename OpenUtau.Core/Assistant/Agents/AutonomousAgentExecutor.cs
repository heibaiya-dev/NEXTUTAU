using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 真正的子智能体：独立消息历史 → 模型推理 → 工具调用 → 观察结果 → 再推理。
    /// 与 DSH subagent/team 对应的能力：独立上下文、委派、收件箱、完成回报、
    /// 深度/轮数限制、取消；音乐工程写入通过 projectGate 串行。
    /// </summary>
    public sealed class AutonomousAgentExecutor {
        public const int DefaultMaxTurns = 16;
        readonly AgentModelClient model;
        readonly IAgentToolPort tools;
        readonly AgentTeamRuntime team;
        readonly Func<Action, Task>? dispatch;
        readonly Func<SubAgentTask, AgentTeamRuntime, int, Func<Action, Task>?, Task<SubAgentTask>> spawnChild;
        readonly Action<SubAgentTask>? notify;

        public AutonomousAgentExecutor(
                AgentModelClient model,
                IAgentToolPort tools,
                AgentTeamRuntime team,
                Func<Action, Task>? dispatch,
                Func<SubAgentTask, AgentTeamRuntime, int, Func<Action, Task>?, Task<SubAgentTask>> spawnChild,
                Action<SubAgentTask>? notify = null) {
            this.model = model;
            this.tools = tools;
            this.team = team;
            this.dispatch = dispatch;
            this.spawnChild = spawnChild;
            this.notify = notify;
        }

        public async Task<SubAgentTask> RunAsync(SubAgentTask task, AssistantContext context,
                SemaphoreSlim projectGate, CancellationToken cancellationToken) {
            var history = new List<AgentMessage> {
                AgentMessage.System(SystemPrompt(task)),
                AgentMessage.User(task.Instruction + "\n\n" + DescribeContext(context)),
            };
            team.Register(task.Id, task.Title, task.Role, task.Depth);
            task.State = SubAgentState.Running;
            task.Status = "智能体已启动，正在推理…";
            task.AppendLog($"[system] 独立上下文已创建 · 角色 {task.Role} · 深度 {task.Depth}");
            var toolset = new AgentTeamToolset(team, task.Id, task.Depth,
                (name, role, prompt, childDepth) => SpawnChild(task, name, role, prompt, childDepth));
            var modelTools = tools.Specs.Concat(AgentTeamToolset.Specs).ToArray();

            try {
                for (int turn = 1; turn <= DefaultMaxTurns; turn++) {
                    cancellationToken.ThrowIfCancellationRequested();
                    task.Turns = turn;
                    foreach (var message in team.Mailbox(task.Id).Drain()) {
                        history.Add(AgentMessage.User($"[团队消息 from {message.From}] {message.Message}"));
                        task.AppendLog($"[inbox] {message.From}: {message.Message}");
                    }
                    task.Status = $"第 {turn}/{DefaultMaxTurns} 轮推理…";
                    task.Progress = Math.Min(92, 5 + turn * 5);
                    AgentModelTurn response = await model.CompleteAsync(history, modelTools, cancellationToken)
                        .ConfigureAwait(false);
                    // Preserve the exact assistant message, even when content is null.
                    // Its complete call list must precede every corresponding tool result.
                    history.Add(AgentMessage.Assistant(response));
                    if (!string.IsNullOrWhiteSpace(response.Text)) {
                        task.AppendLog("[assistant] " + response.Text);
                    }
                    if (response.ToolCalls.Count == 0) {
                        if (string.IsNullOrWhiteSpace(response.Text)) {
                            throw new InvalidOperationException("模型返回空内容且没有工具调用，无法确认任务完成。");
                        }
                        task.Result = response.Text;
                        return Succeed(task);
                    }
                    string? finalResult = null;
                    foreach (var call in response.ToolCalls) {
                        cancellationToken.ThrowIfCancellationRequested();
                        task.ToolCalls++;
                        task.Status = $"工具：{call.Name}";
                        task.AppendLog($"[tool] {call.Name} {call.ArgumentsJson}");
                        string observation;
                        if (finalResult != null) {
                            // Do not perform side effects after finish, but still close every
                            // call from this assistant message with a matching response.
                            observation = "未执行：任务已由本轮 finish 完成。";
                        } else {
                            try {
                                if (string.IsNullOrWhiteSpace(call.ArgumentsJson)) {
                                    throw new InvalidOperationException("工具参数必须是有效的 JSON 对象。");
                                }
                                JsonElement arguments = AssistantJson.Parse(call.ArgumentsJson);
                                if (arguments.ValueKind != JsonValueKind.Object) {
                                    throw new InvalidOperationException("工具参数必须是 JSON 对象。");
                                }
                                if (call.Name == AgentTeamToolset.Wait) {
                                    string id = arguments.GetProperty("id").GetString() ?? string.Empty;
                                    int seconds = arguments.TryGetProperty("timeout_seconds", out var timeout)
                                        ? Math.Clamp(timeout.GetInt32(), 1, 120) : 30;
                                    observation = await team.WaitAsync(id, TimeSpan.FromSeconds(seconds), cancellationToken)
                                        .ConfigureAwait(false);
                                } else if (toolset.Contains(call.Name)) {
                                    if (call.Name == AgentTeamToolset.Finish
                                            && (!arguments.TryGetProperty("summary", out var summary)
                                                || summary.ValueKind != JsonValueKind.String
                                                || string.IsNullOrWhiteSpace(summary.GetString()))) {
                                        throw new InvalidOperationException("finish 需要非空的 summary。");
                                    }
                                    observation = toolset.Execute(call.Name, arguments);
                                    if (call.Name == AgentTeamToolset.Finish
                                            && observation.StartsWith("FINISH:", StringComparison.Ordinal)) {
                                        finalResult = observation[7..];
                                        observation = "已记录最终结果";
                                    }
                                } else {
                                    AssistantToolResult result = await InvokeEditorToolAsync(call, context, projectGate, cancellationToken)
                                        .ConfigureAwait(false);
                                    observation = (result.Ok ? "OK: " : "ERROR: ") + result.Summary
                                        + (string.IsNullOrWhiteSpace(result.Detail) ? "" : "\n" + result.Detail);
                                    task.AppendLog(result.Ok ? "✓ " + result.Summary : "✗ " + result.Summary, !result.Ok);
                                    if (!result.Ok) task.AppendLog("[system] 工具结果已返回模型，可修正参数后重试。");
                                }
                            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                                throw;
                            } catch (Exception e) {
                                observation = "ERROR: 工具执行失败：" + e.Message;
                            }
                        }
                        task.AppendLog("[observation] " + observation);
                        history.Add(AgentMessage.Tool(call.Id, call.Name, observation));
                    }
                    if (finalResult != null) {
                        task.Result = finalResult;
                        return Succeed(task);
                    }
                }
                task.Result = $"达到 {DefaultMaxTurns} 轮上限，已停止。请缩小任务范围或继续追问。";
                task.Status = "轮数上限";
                task.State = SubAgentState.Failed;
                return task;
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                task.State = SubAgentState.Cancelled;
                task.Status = "已取消";
                task.Result = "任务已取消。";
                return task;
            } catch (OperationCanceledException) {
                task.State = SubAgentState.Failed;
                task.Status = "智能体失败";
                task.Result = "模型请求超时或中断。";
                task.AppendLog("✗ " + task.Result, true);
                return task;
            } catch (Exception e) {
                task.State = SubAgentState.Failed;
                task.Status = "智能体失败";
                task.Result = e.Message;
                task.AppendLog("✗ " + e.Message, true);
                return task;
            } finally {
                team.SetStatus(task.Id, task.State.ToString().ToLowerInvariant());
            }
        }

        async Task<AssistantToolResult> InvokeEditorToolAsync(AgentModelToolCall call,
                AssistantContext context, SemaphoreSlim projectGate, CancellationToken cancellationToken) {
            await projectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            IDisposable? scope = null;
            try {
                AssistantToolResult? captured = null;
                void Body() {
                    cancellationToken.ThrowIfCancellationRequested();
                    scope = tools.PushContext(context);
                    captured = tools.Invoke(call.Name, AssistantJson.Parse(call.ArgumentsJson));
                }
                if (dispatch == null) Body(); else await dispatch(Body).ConfigureAwait(false);
                return captured ?? AssistantToolResult.Failure("工具未执行。");
            } finally {
                scope?.Dispose();
                projectGate.Release();
            }
        }

        string SpawnChild(SubAgentTask parent, string name, string role, string prompt, int depth) {
            if (string.IsNullOrWhiteSpace(prompt)) return "创建失败：prompt 为空。";
            var child = new SubAgentTask(Guid.NewGuid().ToString("N")[..12], name, prompt) {
                Role = role,
                ParentId = parent.Id,
                Depth = depth,
            };
            team.Register(child.Id, name, role, depth);
            var run = Task.Run(() => spawnChild(child, team, depth, dispatch));
            team.Track(child.Id, run);
            parent.AppendLog($"[spawn] {name} ({child.Id})：{prompt}");
            return $"已创建子智能体 {name}，ID={child.Id}。可用 wait_agent 等待结果。";
        }

        static SubAgentTask Succeed(SubAgentTask task) {
            task.State = SubAgentState.Succeeded;
            task.Status = "已完成";
            task.Progress = 100;
            task.AppendLog("✓ " + task.Result);
            if (!string.IsNullOrWhiteSpace(task.ParentId)) {
                // 结果同时进入父智能体收件箱，父代理无需轮询也能看到。
            }
            return task;
        }

        static string SystemPrompt(SubAgentTask task) =>
            "你是 NEXTUTAU 的自主音乐编辑智能体，身份 " + task.Title + "，角色 " + task.Role + "。" +
            "你有独立上下文，可进行多轮推理。先检查工程，再小步修改并观察工具结果；失败时分析原因并修正。" +
            "可以 spawn_agent 委派独立子任务，用 send_message 与 lead/队友沟通，用 wait_agent 获取结果。" +
            "不要重复修改同一批音符。完成后调用 finish，summary 说明真实执行结果。不要声称执行了未调用的工具。" +
            (string.IsNullOrWhiteSpace(task.ParentId) ? "你是 Team Lead，可向用户汇报。" : "你的父智能体 ID 是 " + task.ParentId + "，完成前向它 send_message 汇报。");

        static string DescribeContext(AssistantContext context) => context.Project == null
            ? "当前没有工程。"
            : $"工程 {context.Project.name}，{context.Project.tracks.Count} 轨，{context.Project.parts.Count} 片段；当前片段 {context.Part?.name ?? "无"}，选中 {context.SelectedNotes.Count} 音符。";
    }
}
