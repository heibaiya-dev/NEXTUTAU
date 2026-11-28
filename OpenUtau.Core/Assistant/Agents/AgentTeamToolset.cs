using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>模型可见的团队协调工具；不是编辑器命令，由智能体运行时执行。</summary>
    public sealed class AgentTeamToolset {
        public const string Spawn = "spawn_agent";
        public const string List = "list_agents";
        public const string Send = "send_message";
        public const string Wait = "wait_agent";
        public const string Finish = "finish";

        readonly AgentTeamRuntime team;
        readonly string selfId;
        readonly int depth;
        readonly Func<string, string, string, int, string> spawn;

        public AgentTeamToolset(AgentTeamRuntime team, string selfId, int depth,
                Func<string, string, string, int, string> spawn) {
            this.team = team;
            this.selfId = selfId;
            this.depth = depth;
            this.spawn = spawn;
        }

        public static IReadOnlyList<AssistantToolSpec> Specs { get; } = new[] {
            Spec(Spawn, "创建子智能体", "创建拥有独立上下文和工具循环的子智能体，返回可通信的 ID。", "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"role\":{\"type\":\"string\"},\"prompt\":{\"type\":\"string\"}},\"required\":[\"prompt\"]}"),
            Spec(List, "列出团队成员", "列出主智能体和所有子智能体的状态。", "{\"type\":\"object\"}"),
            Spec(Send, "发送团队消息", "向 lead 或其他子智能体发送消息，对方下一轮读取。", "{\"type\":\"object\",\"properties\":{\"target\":{\"type\":\"string\"},\"message\":{\"type\":\"string\"}},\"required\":[\"target\",\"message\"]}"),
            Spec(Wait, "等待子智能体", "等待指定子智能体完成或超时，返回其结果。", "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"timeout_seconds\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":120}},\"required\":[\"id\"]}"),
            Spec(Finish, "完成当前任务", "确认任务完成并给出最终结果。不要调用其他编辑器工具后再 finish。", "{\"type\":\"object\",\"properties\":{\"summary\":{\"type\":\"string\"}},\"required\":[\"summary\"]}"),
        };

        public static IReadOnlyList<AssistantToolSpec> SubAgentSpecs { get; } =
            Specs.Where(spec => spec.Name != Spawn).ToArray();

        static AssistantToolSpec Spec(string name, string title, string description, string schema) =>
            new(name, AssistantToolCategory.Project, title, description, schema);

        public bool Contains(string name) => Specs.Any(spec => spec.Name == name);

        public string Execute(string name, JsonElement args) {
            string String(string property, string fallback = "") =>
                args.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? fallback : fallback;
            switch (name) {
                case Spawn: {
                    if (selfId != "lead" || depth != 0) return "只有主智能体可以创建子智能体。";
                    return spawn(String("name", "agent"), String("role", "specialist"), String("prompt"), depth + 1);
                }
                case List:
                    return JsonSerializer.Serialize(team.ListAgents());
                case Send:
                    return team.SendMessage(selfId, String("target", "lead"), String("message"));
                case Finish:
                    return "FINISH:" + String("summary", "任务完成");
                default:
                    return "未知团队工具";
            }
        }
    }
}
