using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>
    /// 一次工具调用解析出的编辑范围：工程 + 轨道 + 声乐片段。
    /// </summary>
    internal sealed class ToolScope {
        public ToolScope(UProject project, UTrack? track, UVoicePart? part) {
            Project = project;
            Track = track;
            Part = part;
        }

        public UProject Project { get; }
        public UTrack? Track { get; }
        public UVoicePart? Part { get; }

        /// <summary>轨道索引（0 起算），找不到时为 -1。</summary>
        public int TrackIndex => Track == null ? -1 : Project.tracks.IndexOf(Track);
    }

    /// <summary>
    /// 一次工具调用构建出的执行计划：待提交的命令 + 成功后回给侧边栏的中文摘要。
    /// 构建阶段只读工程，任何校验失败都在命令提交前抛出。
    /// </summary>
    internal sealed class ToolBuild {
        public ToolBuild(string summary, List<UCommand> commands) {
            Summary = summary;
            Commands = commands;
        }

        public ToolBuild(string summary, params UCommand[] commands) {
            Summary = summary;
            Commands = new List<UCommand>(commands);
        }

        public string Summary { get; }
        public List<UCommand> Commands { get; }
    }

    /// <summary>
    /// 工具与编辑器之间的公共逻辑：上下文推断、轨道/片段定位、目标音符选取，
    /// 以及「一次工具调用 = 一个 undo 组」的统一执行入口。
    /// 全部成员都必须在 UI 线程使用。
    /// </summary>
    internal static class ToolContext {
        /// <summary>单次调用可写入的音符上限，避免一次请求撑爆工程。</summary>
        public const int MaxNotesPerCall = 256;

        /// <summary>与 UNote.Validate 一致的最短音符长度（tick）。</summary>
        public const int MinNoteDuration = 10;

        public const int MinTone = 0;
        public const int MaxTone = 127;

        /// <summary>
        /// 当前上下文。UI 侧每轮可以写 <see cref="AssistantToolRegistry.Context"/>；
        /// 没写时按「选中的音符 → 第一个声乐片段」自动推断，保证脱离 UI 也能工作。
        /// </summary>
        public static AssistantContext Current => AssistantToolRegistry.Context ?? Detect();

        public static AssistantContext Detect() {
            var project = DocManager.Inst.Project;
            if (project == null) {
                return AssistantContext.Empty;
            }
            var parts = project.parts.OfType<UVoicePart>().ToList();
            var part = parts.FirstOrDefault(candidate => candidate.notes.Any(note => note.Selected))
                ?? parts.FirstOrDefault();
            IReadOnlyList<UNote> selected = part == null
                ? Array.Empty<UNote>()
                : part.notes.Where(note => note.Selected).ToList();
            return new AssistantContext {
                Project = project,
                Part = part,
                SelectedNotes = selected,
            };
        }

        /// <summary>
        /// 解析工具参数里的 track（0 起算）与上下文，定位轨道与声乐片段。
        /// 无工程、轨道越界、需要片段却没有片段时抛中文异常。
        /// </summary>
        public static ToolScope Resolve(JsonElement arguments, bool requirePart) {
            var project = DocManager.Inst.Project;
            if (project == null) {
                throw new AssistantToolException("当前没有打开的工程");
            }
            if (project.tracks.Count == 0) {
                throw new AssistantToolException("当前工程里没有轨道，请先新建轨道");
            }
            var context = Current;
            var contextPart = context.Part;
            if (contextPart != null && !project.parts.Contains(contextPart)) {
                contextPart = null;
            }

            UTrack? track;
            UVoicePart? part;
            var requested = ToolArgs.GetIntOrNull(arguments, "track");
            if (requested != null) {
                int index = requested.Value;
                if (index < 0 || index >= project.tracks.Count) {
                    throw new AssistantToolException(
                        $"轨道索引 {index} 超出范围（共 {project.tracks.Count} 个轨道，索引从 0 开始）");
                }
                track = project.tracks[index];
                part = TrackIndexOf(project, contextPart) == index ? contextPart : null;
                part ??= project.parts.OfType<UVoicePart>()
                    .FirstOrDefault(candidate => TrackIndexOf(project, candidate) == index);
            } else {
                part = contextPart;
                track = TrackOf(project, part) ?? context.Track;
                if (track == null) {
                    track = project.tracks[0];
                }
                int index = project.tracks.IndexOf(track);
                part ??= project.parts.OfType<UVoicePart>()
                    .FirstOrDefault(candidate => TrackIndexOf(project, candidate) == index);
            }

            if (requirePart && part == null) {
                throw new AssistantToolException(
                    "当前没有可编辑的声乐片段（part），请先选择片段或新建一个");
            }
            return new ToolScope(project, track, part);
        }

        public static UTrack RequireTrack(ToolScope scope) {
            return scope.Track
                ?? throw new AssistantToolException("当前没有可用轨道，请先新建轨道");
        }

        public static UVoicePart RequirePart(ToolScope scope) {
            return scope.Part
                ?? throw new AssistantToolException(
                    "当前没有可编辑的声乐片段（part），请先选择片段或新建一个");
        }

        /// <summary>
        /// 取本次调用的目标音符：
        /// 有选中音符时用选中；否则 allByDefault 的工具作用于整个片段。
        /// 两者都不满足时给出中文失败原因，而不是静默改整个片段。
        /// </summary>
        public static List<UNote> Targets(ToolScope scope, JsonElement arguments, bool allByDefault) {
            var part = RequirePart(scope);
            bool all = ToolArgs.GetBool(arguments, "all", false);
            var selected = part.notes.Where(note => note.Selected).ToList();
            if (all || (selected.Count == 0 && allByDefault)) {
                var notes = part.notes.ToList();
                if (notes.Count == 0) {
                    throw new AssistantToolException("当前片段里没有音符");
                }
                return notes;
            }
            if (selected.Count > 0) {
                return selected;
            }
            throw new AssistantToolException(
                "当前没有选中的音符，请先选中音符，或传 all: true 对整段生效");
        }

        /// <summary>
        /// 执行一次工具调用：一个工具调用就是一个 undo 组。
        /// 先构建计划（构建期只读，失败则工程未变更），再开组执行；
        /// 执行中出错回滚，保证不会留下半成品编辑。
        /// </summary>
        public static AssistantToolResult Run(Func<ToolBuild> build, Action? after = null) {
            var manager = DocManager.Inst;
            if (manager.HasOpenUndoGroup) {
                return AssistantToolResult.Failure("另一个编辑正在进行，请稍后重试");
            }
            var plan = build();
            if (plan.Commands.Count == 0) {
                return AssistantToolResult.Failure("没有产生任何修改");
            }
            manager.StartUndoGroup(deferValidate: true);
            try {
                foreach (var command in plan.Commands) {
                    manager.ExecuteCmd(command);
                }
            } catch {
                manager.RollBackUndoGroup();
                throw;
            } finally {
                manager.EndUndoGroup();
            }
            after?.Invoke();
            return AssistantToolResult.Success(plan.Summary);
        }

        /// <summary>
        /// 重算每条轨道的有效静音状态（与 TrackHeaderViewModel.JudgeMuted 一致）：
        /// 独奏优先、其次自身静音、最后「存在独奏轨道则其余静音」。
        /// </summary>
        public static void RefreshMuted(UProject project) {
            bool anySolo = project.tracks.Any(track => track.Solo);
            foreach (var track in project.tracks) {
                track.Muted = !track.Solo && (track.Mute || anySolo);
            }
        }

        /// <summary>片段所在轨道在 <see cref="UProject.tracks"/> 里的索引，越界返回 -1。</summary>
        public static int TrackIndexOf(UProject project, UPart? part) {
            if (part == null || part.trackNo < 0 || part.trackNo >= project.tracks.Count) {
                return -1;
            }
            return part.trackNo;
        }

        static UTrack? TrackOf(UProject project, UPart? part) {
            int index = TrackIndexOf(project, part);
            return index < 0 ? null : project.tracks[index];
        }
    }
}
