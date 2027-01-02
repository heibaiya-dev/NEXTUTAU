using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.DiffSinger;

namespace OpenUtau.Core.Render {
    /// <summary>播放、预渲染、导出共用的弹性队列。只为实际待执行的音素发放槽位。</summary>
    internal static class AdaptiveRenderQueue {
        sealed class Batch(int count, CancellationToken token, Action<int> action, bool[]? external, bool editor) {
            internal readonly bool Editor = editor;
            internal readonly int Count = count;
            internal readonly CancellationToken Token = token;
            internal readonly Action<int> Execute = action;
            internal bool IsExternal(int index) => external?[index] == true;
            internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Next, Running;
            internal Exception? Failure;
            internal bool Finished => Next >= Count || Failure != null || Token.IsCancellationRequested;

            internal void FinishIfDrained() {
                if (!Finished || Running != 0) return;
                if (Failure != null) Done.TrySetException(Failure);
                else if (Token.IsCancellationRequested) Done.TrySetCanceled(Token);
                else Done.TrySetResult();
            }
        }

        static readonly Queue<Batch> waiting = new();
        static readonly RenderBudget budget = new();
        static readonly Timer pulse = new(_ => { lock (waiting) Dispatch(); });
        static bool ticking;
        static int builtInBusy, externalBusy;
        static int Busy => builtInBusy + externalBusy;

        internal static int PhraseCapacity {
            get {
                lock (waiting) {
                    budget.Refresh(Busy);
                    return budget.PhraseCapacity;
                }
            }
        }

        internal static void For(int count, CancellationToken token, Action<int> action, bool[]? external, bool editor) {
            if (count <= 0) return;
            var batch = new Batch(count, token, action, external, editor);
            lock (waiting) {
                waiting.Enqueue(batch);
                Dispatch();
            }
            // 调用方随后会回收临时文件。取消/失败也必须等所有已启动的工作真正结束。
            batch.Done.Task.GetAwaiter().GetResult();
        }

        static void Dispatch() {
            bool boost = PerformanceProfile.Level == 4;
            budget.Refresh(Busy);
            int workers = RenderWork.Workers;
            int editorLimit = RenderActivity.Current switch {
                RenderIntensity.Yield => 1,
                RenderIntensity.Interactive => Math.Max(1, budget.BuiltIn / 3),
                RenderIntensity.Fast => budget.BuiltIn,
                _ => int.MaxValue,
            };
            // 普通档的用户线程上限和节能档上限在空闲时仍有效。
            if (!boost) editorLimit = Math.Min(editorLimit, workers);
            bool reserveExternal = false;
            int remaining = waiting.Count;
            while (remaining-- > 0) {
                var batch = waiting.Dequeue();
                if (batch.Finished) {
                    batch.FinishIfDrained();
                    continue;
                }
                bool external = batch.IsExternal(batch.Next);
                bool adaptive = batch.Editor || boost;
                bool available = adaptive
                    ? !reserveExternal && (!batch.Editor || Busy < editorLimit) && budget.CanStart(builtInBusy, externalBusy, external)
                    : Busy < workers;
                if (!available) {
                    // 一个子进程需要三个内存单位。轮到首个外部任务时，让小任务先腾出足够的余量。
                    if (adaptive && external && externalBusy == 0) reserveExternal = true;
                    waiting.Enqueue(batch);
                    continue;
                }
                int index = batch.Next++;
                batch.Running++;
                if (external) externalBusy++; else builtInBusy++;
                if (batch.Next < batch.Count) waiting.Enqueue(batch);
                ThreadPool.QueueUserWorkItem(static job => Run(job.batch, job.index), (batch, index), preferLocal: false);
                remaining = waiting.Count;
            }
            if (ticking != (waiting.Count != 0)) {
                ticking = !ticking;
                pulse.Change(ticking ? 350 : Timeout.Infinite, 350);
            }
        }

        static void Run(Batch batch, int index) {
            Exception? failure = null;
            try {
                batch.Token.ThrowIfCancellationRequested();
                batch.Execute(index);
            } catch (OperationCanceledException) when (batch.Token.IsCancellationRequested) {
            } catch (Exception error) {
                failure = error;
            } finally {
                lock (waiting) {
                    if (batch.Editor || PerformanceProfile.Level == 4) budget.Refresh(Busy);
                    if (batch.IsExternal(index)) externalBusy--; else builtInBusy--;
                    batch.Running--;
                    batch.Failure ??= failure;
                    batch.FinishIfDrained();
                    Dispatch();
                }
            }
        }
    }
}
