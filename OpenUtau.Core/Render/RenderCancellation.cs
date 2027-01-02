using System;
using System.Threading;

namespace OpenUtau.Core.Render {
    /// <summary>The render owns the source; callers may safely request cancellation even after it ends.</summary>
    sealed class RenderCancellation : IDisposable {
        readonly object gate = new();
        bool completed;
        bool cancelling;

        public CancellationTokenSource Source { get; } = new();
        public bool IsRunning {
            get { lock (gate) return !completed && !cancelling && !Source.IsCancellationRequested; }
        }

        public static RenderCancellation Replace(ref RenderCancellation? current) {
            var next = new RenderCancellation();
            try {
                Interlocked.Exchange(ref current, next)?.Cancel();
                return next;
            } catch {
                next.Dispose();
                throw;
            }
        }

        public void Cancel() {
            lock (gate) {
                if (completed || cancelling) return;
                cancelling = true;
            }
            try {
                // Callbacks run outside the gate and may finish the render themselves.
                Source.Cancel();
            } finally {
                lock (gate) {
                    cancelling = false;
                    if (completed) Source.Dispose();
                }
            }
        }

        public void Dispose() {
            lock (gate) {
                if (completed) return;
                completed = true;
                if (!cancelling) Source.Dispose();
            }
        }
    }
}
