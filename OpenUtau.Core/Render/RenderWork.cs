using System;
using System.Threading;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    /// <summary>播放、预渲染与导出使用同一个进程级音素预算。</summary>
    internal static class RenderWork {
        internal static int Workers {
            get {
                int cores = Environment.ProcessorCount;
                int configured = Math.Clamp(Preferences.Default.NumRenderThreads, 1, cores);
                return PerformanceProfile.Level switch {
                    0 => Math.Min(configured, 2),
                    4 => cores,
                    _ => configured,
                };
            }
        }

        /// <summary>重型乐句限制同时驻留的中间量；子进程和内置计算另按实时占用分配。</summary>
        internal static int PhraseLimit(bool onlyDiffSinger, bool onlySine) {
            int workers = Workers;
            if (workers == 1 || onlySine) return workers;
            var memory = GC.GetGCMemoryInfo();
            if (memory.TotalAvailableMemoryBytes is > 0 and < 2_000_000_000 ||
                    memory.HighMemoryLoadThresholdBytes > 0 && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes) return 1;
            return Math.Min(workers, onlyDiffSinger ? 3 : 4);
        }

        /// <summary>只在最内层独立工作单元使用，不能在 body 内再等待同一个调度器。</summary>
        internal static void For(int count, CancellationToken token, Action<int> body, Func<int, bool>? isExternal = null) {
            token.ThrowIfCancellationRequested();
            // 同一句可混用多个引擎。入队前冻结每项的类别，调度锁内不调用外部代码。
            bool[]? external = null;
            if (isExternal != null) {
                for (int i = 0; i < count; ++i) {
                    if (isExternal(i)) (external ??= new bool[count])[i] = true;
                }
            }
            AdaptiveRenderQueue.For(count, token, body, external);
        }
    }
}
