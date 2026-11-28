using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Assistant.Tools;
using Serilog;

namespace OpenUtau.Core.Assistant {
    /// <summary>
    /// 侧边栏与子代理共用的软件操作工具注册表。
    /// 工具名全部小写 + 下划线；调用一律走 <see cref="DocManager"/>，
    /// 因此 <see cref="Invoke"/> 必须在 UI 线程被调用（每次调用构成一个 undo 组）。
    /// </summary>
    public static class AssistantToolRegistry {
        static readonly Dictionary<string, IAssistantTool> tools;
        static readonly IReadOnlyList<AssistantToolSpec> specs;

        static AssistantToolRegistry() {
            var list = new List<IAssistantTool> {
                // Edit：音符增删移改
                new AddNotesTool(),
                new DeleteNotesTool(),
                new MoveNotesTool(),
                new ResizeNotesTool(),
                new TransposeNotesTool(),
                new SetLyricsTool(),
                new DuplicateNotesTool(),
                // Tuning：颤音、表情、音高曲线、音素时间
                new SetVibratoTool(),
                new ClearVibratoTool(),
                new SetNoteExpressionTool(),
                new SetPhraseExpressionTool(),
                new SetPitchCurveTool(),
                new ResetPitchTool(),
                new SetPhonemeTimingTool(),
                new ClearPhonemeTimingTool(),
                // Mix：音量、声像、静音、独奏、混音 FX
                new SetTrackVolumeTool(),
                new SetTrackPanTool(),
                new SetTrackMuteTool(),
                new SetTrackSoloTool(),
                new SetMixFxTool(),
                new ApplyMixPresetTool(),
                // Track：轨道管理
                new AddTrackTool(),
                new RemoveTrackTool(),
                new RenameTrackTool(),
                new SetTrackSingerTool(),
                new SetTrackColorTool(),
                new SetTrackPhonemizerTool(),
                // Project：工程参数与概况
                new SetBpmTool(),
                new SetTimeSignatureTool(),
                new GetProjectInfoTool(),
            };

            tools = new Dictionary<string, IAssistantTool>(StringComparer.Ordinal);
            foreach (var tool in list) {
                string key = tool.Spec.Name.ToLowerInvariant();
                if (tools.ContainsKey(key)) {
                    Log.Error("Assistant tool name duplicated: {Name}", tool.Spec.Name);
                    continue;
                }
                tools.Add(key, tool);
            }
            specs = tools.Values
                .Select(tool => tool.Spec)
                .OrderBy(spec => spec.Category)
                .ThenBy(spec => spec.Name, StringComparer.Ordinal)
                .ToArray();
            Log.Information("Assistant tool registry ready: {Count} tools", specs.Count);
        }

        /// <summary>全部工具规格，按（类别、名称）稳定排序。</summary>
        public static IReadOnlyList<AssistantToolSpec> Specs => specs;

        /// <summary>
        /// 当前编辑上下文。UI 侧可以在每一轮对话前写入当前选中的片段/音符；
        /// 为 null 时工具会按「选中的音符 → 第一个声乐片段」自动推断。
        /// </summary>
        public static AssistantContext? Context { get; set; }

        /// <summary>按名字调用工具。未知工具返回中文失败，不抛异常。</summary>
        public static AssistantToolResult Invoke(string name, JsonElement arguments) {
            if (string.IsNullOrWhiteSpace(name)) {
                return AssistantToolResult.Failure("未知工具: (空)");
            }
            string key = name.Trim().ToLowerInvariant();
            if (!tools.TryGetValue(key, out var tool)) {
                return AssistantToolResult.Failure($"未知工具: {name}");
            }
            return tool.Invoke(arguments);
        }

        /// <summary>按名字 + JSON 字符串调用工具。JSON 非法时返回中文失败。</summary>
        public static AssistantToolResult InvokeJson(string name, string json) {
            JsonElement arguments;
            try {
                arguments = AssistantJson.Parse(json);
            } catch (JsonException e) {
                return AssistantToolResult.Failure($"参数不是合法的 JSON：{e.Message}");
            }
            return Invoke(name, arguments);
        }

        /// <summary>按名字取工具，供需要直接调用的调用方使用。</summary>
        public static bool TryGet(string name, out IAssistantTool tool) {
            if (!string.IsNullOrWhiteSpace(name)
                && tools.TryGetValue(name.Trim().ToLowerInvariant(), out var found)) {
                tool = found;
                return true;
            }
            tool = null!;
            return false;
        }
    }
}
