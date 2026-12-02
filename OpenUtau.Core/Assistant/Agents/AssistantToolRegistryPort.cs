using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 把工具层（<c>AssistantToolRegistry</c>，静态类）适配成子代理引擎的端口。
    /// 整个子代理目录里只有这个文件依赖工具层的具体成员名；工具层改名只改这里。
    /// </summary>
    public sealed class AssistantToolRegistryPort : IAgentToolPort {
        public static readonly AssistantToolRegistryPort Shared = new AssistantToolRegistryPort();

        /// <summary>供 SubAgentManager 默认构造使用；工具层是静态类，永远可用。</summary>
        public static IAgentToolPort? TryCreate() => Shared;

        public IReadOnlyList<AssistantToolSpec> Specs => AssistantToolRegistry.Specs;

        public Func<CancellationToken, AssistantToolResult>? PrepareBackground(string name, JsonElement arguments, AssistantContext context) =>
            name == Tools.CompareAudioTool.Name ? Tools.CompareAudioTool.Prepare(context, arguments) : null;

        public AssistantContext Context => AssistantToolRegistry.Context ?? AssistantContext.Empty;

        public AssistantToolResult Invoke(string toolName, JsonElement arguments) {
            if (string.IsNullOrWhiteSpace(toolName)) {
                return AssistantToolResult.Failure("工具名为空。");
            }
            try {
                return AssistantToolRegistry.Invoke(toolName, arguments);
            } catch (AssistantToolException e) {
                return AssistantToolResult.Failure(e.Message);
            } catch (Exception e) {
                return AssistantToolResult.Failure($"工具 {toolName} 执行失败：{e.Message}");
            }
        }

        public string InvokeJson(string toolName, string argumentsJson) {
            AssistantToolResult result;
            try {
                result = AssistantToolRegistry.InvokeJson(toolName, argumentsJson ?? "{}");
            } catch (AssistantToolException e) {
                return "错误：" + e.Message;
            } catch (Exception e) {
                return $"错误：工具 {toolName} 执行失败：{e.Message}";
            }
            return result.Ok ? result.Summary : "错误：" + result.Summary;
        }

        /// <summary>
        /// 把本次子代理的上下文写进注册表，执行段结束后恢复。
        /// 调用方（AgentExecutor）保证同一时刻只有一个执行段，所以这里不需要锁；
        /// UI 若同时写 Context，最坏情况是被恢复成上一个值，下一次刷新会重新写入。
        /// </summary>
        public IDisposable? PushContext(AssistantContext context) {
            if (context == null) {
                return null;
            }
            var previous = AssistantToolRegistry.Context;
            AssistantToolRegistry.Context = context;
            return new ContextScope(previous);
        }

        sealed class ContextScope : IDisposable {
            readonly AssistantContext? previous;
            int disposed;

            public ContextScope(AssistantContext? previous) {
                this.previous = previous;
            }

            public void Dispose() {
                if (Interlocked.Exchange(ref disposed, 1) != 0) {
                    return;
                }
                AssistantToolRegistry.Context = previous;
            }
        }
    }
}
