using System;
using System.Threading;

namespace OpenUtau.Core.Render {
    internal enum RenderIntensity { Yield, Interactive, Fast, Idle }

    /// <summary>只记录实际输入。播放时钟、进度通知和自动滚屏都不延长交互期。</summary>
    public static class RenderActivity {
        static long lastInput = Environment.TickCount64;
        static long lastProbe, outstanding, yieldUntil;

        public static void ReportInput() => Volatile.Write(ref lastInput, Environment.TickCount64);

        internal static RenderIntensity Classify(long quietMs, bool stalled) =>
            stalled ? RenderIntensity.Yield : quietMs switch {
                < 1200 => RenderIntensity.Interactive,
                < 30_000 => RenderIntensity.Fast,
                _ => RenderIntensity.Idle,
            };

        internal static RenderIntensity Current {
            get {
                long now = Environment.TickCount64;
                long pending = Volatile.Read(ref outstanding);
                return Classify(now - Volatile.Read(ref lastInput),
                    pending != 0 && now - pending >= 100 || now < Volatile.Read(ref yieldUntil));
            }
        }

        // 只在有待分配的乐句时探测。UI 卡住时最多挂起一个回调，恢复后再留一秒余量。
        internal static void ProbeDispatcher() {
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref lastProbe) < 250 || Volatile.Read(ref outstanding) != 0) return;
            var doc = DocManager.Inst;
            if (doc.MainScheduler == null || doc.PostOnUIThread is not { } post ||
                    Interlocked.CompareExchange(ref outstanding, now, 0) != 0) return;
            Volatile.Write(ref lastProbe, now);
            post(() => {
                long arrived = Environment.TickCount64;
                if (arrived - now >= 100) Volatile.Write(ref yieldUntil, arrived + 1000);
                Volatile.Write(ref outstanding, 0);
            });
        }
    }
}
