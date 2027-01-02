using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

        // 随异步渲染器传到内层音素队列；并行导出不继承编辑器的交互限速。
        static readonly AsyncLocal<bool> editorWork = new();

        static bool LowMemory() {
            var memory = GC.GetGCMemoryInfo();
            return memory.TotalAvailableMemoryBytes is > 0 and < 2_000_000_000 ||
                memory.HighMemoryLoadThresholdBytes > 0 && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes;
        }

        internal static int PhraseLimit(RenderIntensity intensity, bool playing, bool onlyDiffSinger,
                bool onlySine, int capacity, int modelSlots) {
            // DiffSinger 多留一个读写干声缓存的工位；真正的推理仍受模型槽位和设备锁保护。
            int peak = onlySine ? capacity : onlyDiffSinger ? modelSlots + 1 : 4;
            int limit = intensity switch {
                RenderIntensity.Yield => 1,
                RenderIntensity.Interactive => playing ? 2 : 1,
                RenderIntensity.Fast => onlyDiffSinger ? Math.Min(2, modelSlots) : onlySine ? (capacity + 1) / 2 : 3,
                _ => peak,
            };
            return Math.Clamp(limit, 1, capacity);
        }

        internal static Task ForEachPhraseAsync<T>(T[] items, bool playing, bool exporting,
                bool onlyDiffSinger, bool onlySine, CancellationToken token, Func<T, CancellationToken, ValueTask> body) {
            if (exporting) {
                int limit = onlySine ? Workers : LowMemory() ? 1 : Math.Min(Workers, onlyDiffSinger ? 3 : 4);
                return Parallel.ForEachAsync(items, new ParallelOptions {
                    MaxDegreeOfParallelism = Math.Min(limit, items.Length), CancellationToken = token,
                }, body);
            }
            int Limit(RenderIntensity intensity, int capacity) => PhraseLimit(intensity, playing, onlyDiffSinger,
                onlySine, capacity, DiffSingerRenderer.ModelConcurrency);
            int CurrentLimit() {
                RenderActivity.ProbeDispatcher();
                return LowMemory() ? 1 : Limit(RenderActivity.Current, Math.Min(Workers, AdaptiveRenderQueue.PhraseCapacity));
            }
            int ceiling = Limit(RenderIntensity.Idle, Environment.ProcessorCount);
            return DispatchAsync(items, Math.Min(ceiling, items.Length), CurrentLimit, token, body);
        }

        // 只让有配额的工位领取下一句。调档不重建队列、不打断已进入 ONNX 的推理，
        // 即使第一句很长，空闲工位也会在同一批次内自动接手后续乐句。
        internal static Task DispatchAsync<T>(T[] items, int ceiling, Func<int> limit,
                CancellationToken token, Func<T, CancellationToken, ValueTask> body) {
            int next = 0;
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return Parallel.ForEachAsync(Enumerable.Range(0, ceiling), new ParallelOptions {
                MaxDegreeOfParallelism = ceiling, CancellationToken = token, TaskScheduler = TaskScheduler.Default,
            }, async (worker, ct) => {
                editorWork.Value = true;
                while (Volatile.Read(ref next) < items.Length) {
                    ct.ThrowIfCancellationRequested();
                    if (worker >= limit()) {
                        await Task.WhenAny(drained.Task, Task.Delay(150, ct)).ConfigureAwait(false);
                        continue;
                    }
                    int index = Interlocked.Increment(ref next) - 1;
                    if (index >= items.Length) break;
                    if (index == items.Length - 1) drained.TrySetResult();
                    await body(items[index], ct).ConfigureAwait(false);
                }
            });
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
            AdaptiveRenderQueue.For(count, token, body, external, editorWork.Value);
        }
    }
}
